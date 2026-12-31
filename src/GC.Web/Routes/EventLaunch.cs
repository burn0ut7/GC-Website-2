using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GC.Infrastructure;
using Npgsql;

namespace GC.Web;

// The launch stores mission anchors and opaque reservation IDs. Resolve current account
// links only for the authenticated game server. No game IDs enter the public roster.
internal static class EventLaunch
{
    private const int Limit=4*1024*1024;

    internal static async Task<string> Snapshot(HttpContext http,Guid eventId,Guid missionId,Guid launchId,NpgsqlConnection conn,NpgsqlTransaction tx)
    {
        var context=await EventBriefings.Load(http,eventId,conn,tx,false);
        if(context==null || context.MissionId!=missionId) throw new ArgumentException("The event no longer uses this mission.");
        return Build(eventId,launchId,context);
    }

    private static string Build(Guid eventId,Guid launchId,EventBriefings.Context context)
    {
        var factions=new JsonArray();
        static JsonObject WireMarker(JsonObject m)
        {
            m["color"]=unchecked((int)(long)m["color"]!);
            if(m["iconResource"] is {} resource)
            {
                var path=(string)resource!;
                var guid=path switch {
                    "UI/Textures/Icons/icons_mapMarkersUI.imageset"=>"E23427CAC80DA8B7",
                    "imagesets/Soviet_Tactical_Graphics.imageset"=>"83B695FF662AC163",
                    "UI/Textures/GroupManagement/FlagIcons/GroupFlagsBlufor.imageset"=>"1228936E5DB30403",
                    "UI/Textures/GroupManagement/FlagIcons/GroupFlagsOpfor.imageset"=>"7CD99D22C7AE8195",
                    "UI/Textures/GroupManagement/FlagIcons/GroupFlagsCivilian.imageset"=>"D7E06968B5F9FC92",
                    "UI/Textures/GroupManagement/FlagIcons/GroupFlagsIndfor.imageset"=>"301FC1A2A46D3E0D",
                    "UI/Textures/GroupManagement/FlagIcons/GroupFlagsShared.imageset"=>"F1C5FFB823624D44",
                    _=>null};
                if(guid!=null) m["iconResource"]="{"+guid+"}"+path;
            }
            m.Remove("sourceName");m.Remove("textColor");m.Remove("alignText");
            return m;
        }
        foreach(var faction in context.Factions)
        {
            var board=context.Get(faction);
            var markers=new JsonArray();
            foreach(var m in board.Markers) markers.Add(WireMarker(JsonSerializer.SerializeToNode(m,JsonSerializerOptions.Web)!.AsObject()));
            factions.Add(JsonSerializer.SerializeToNode(new {faction,markers,markerEdits=Array.Empty<object>(),pages=board.Pages??[],
                shapes=board.Shapes.Select(s=>s with {LineColor=unchecked((int)s.LineColor),FillColor=unchecked((int)s.FillColor)})},JsonSerializerOptions.Web));
        }
        var reservations=new JsonArray();
        foreach(var (index,holder) in context.Holders.OrderBy(entry=>entry.Key))
        {
            if(context.Roster==null || index<0 || index>=context.Roster.Count || context.Roster[index] is not JsonObject seat)
                throw new ArgumentException("The event has a missing slot.");
            var axes=seat["callsignIndices"];
            reservations.Add(JsonSerializer.SerializeToNode(new {
                claimId=holder.ClaimId, faction=context.Slots[index].Faction, group=(string?)seat["group"]??"",
                unitIndex=(int?)seat["index"]??-1, prefab=(string?)seat["prefab"]??"", callsign=context.Slots[index].Callsign,
                company=(int?)axes?["company"]??-1,platoon=(int?)axes?["platoon"]??-1,squad=(int?)axes?["squad"]??-1
            }));
        }
        var snapshot=JsonSerializer.Serialize(new {schemaVersion=1,launchId,eventId,eventTitle=DisplayText(context.EventTitle,"Event"),missionId=context.MissionId,
            scenario=context.Scenario.ToUpperInvariant(),factions,reservations});
        if(factions.Count>32 || reservations.Count>512 || Encoding.UTF8.GetByteCount(snapshot)+reservations.Count*256>Limit)
            throw new ArgumentException("This event exceeds the game limit of 32 factions, 512 reservations or 4 MiB.");
        return snapshot;
    }

    internal static void Map(WebApplication app,Func<HttpContext,IResult?> authorize,Guid server)
    {
        app.MapGet("/api/game/launch/{launchId:guid}/briefing",async (Guid launchId,HttpContext http,CancellationToken ct)=>{
            http.Response.Headers.CacheControl="private, no-store";
            if(authorize(http) is {} denial) return denial;
            if(http.RequestServices.GetService<NpgsqlDataSource>() is not {} db) return Results.StatusCode(503);
            await using var conn=await db.OpenConnectionAsync(ct);
            await using var cmd=new NpgsqlCommand("SELECT briefing_snapshot::text FROM gc.mission_launch_requests WHERE request_id=$1 AND server_id=$2 AND status IN ('running','completed')",conn);
            cmd.Parameters.AddWithValue(launchId);
            cmd.Parameters.AddWithValue(server);
            if(await cmd.ExecuteScalarAsync(ct) is not string json) return Results.NoContent();
            return await Deliver(json,conn,null,ct);
        });

        // Explicit in-game reloads pick up the latest CO edits and reservations. With no
        // ID, only a single active or imminent event for this exact scenario is eligible.
        app.MapGet("/api/game/events/{scenario}/briefing",async (string scenario,Guid? eventId,HttpContext http,CancellationToken ct)=>{
            http.Response.Headers.CacheControl="private, no-store";
            if(authorize(http) is {} denial) return denial;
            if(scenario.Length!=16 || !scenario.All(char.IsAsciiHexDigit)) return Results.BadRequest();
            if(http.RequestServices.GetService<NpgsqlDataSource>() is not {} db) return Results.StatusCode(503);
            await using var conn=await db.OpenConnectionAsync(ct);
            await using var tx=await conn.BeginTransactionAsync(ct);
            await using var cmd=new NpgsqlCommand("""
                SELECT e.id FROM gc.community_events e JOIN gc.catalog_missions m ON m.id=e.roster_mission
                WHERE upper(m.scenario_guid)=$1 AND e.ends_at>now() AND
                    (($2::uuid IS NOT NULL AND e.id=$2) OR ($2 IS NULL AND e.starts_at<=now()+interval '1 hour'))
                ORDER BY e.id LIMIT 2 FOR UPDATE OF e
                """,conn,tx);
            cmd.Parameters.AddWithValue(scenario.ToUpperInvariant());
            cmd.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Uuid,(object?)eventId??DBNull.Value);
            await using var reader=await cmd.ExecuteReaderAsync(ct);
            if(!await reader.ReadAsync(ct)) return Results.NotFound();
            var selected=reader.GetGuid(0);
            if(await reader.ReadAsync(ct)) return Results.Conflict();
            await reader.CloseAsync();
            var context=await EventBriefings.Load(http,selected,conn,tx,false,server:true);
            if(context==null || !context.Scenario.Equals(scenario,StringComparison.OrdinalIgnoreCase)) return Results.Conflict();
            try
            {
                var response=await Deliver(Build(selected,selected,context),conn,tx,ct);
                await tx.CommitAsync(ct);
                return response;
            }
            catch(ArgumentException ex) { return Results.BadRequest(new {error=ex.Message}); }
        }).RequireRateLimiting("intake");
    }

    private static async Task<IResult> Deliver(string json,NpgsqlConnection conn,NpgsqlTransaction? tx,CancellationToken ct)
    {
        var snapshot=JsonNode.Parse(json)!.AsObject();
        // Previously queued launches may still contain overrides for mission-owned markers.
        if(snapshot["factions"] is JsonArray factions)
            foreach(var faction in factions.OfType<JsonObject>())
                if(faction["markerEdits"] is JsonArray edits) edits.Clear();

        if(snapshot["reservations"] is JsonArray {Count:>0} seats)
        {
            var byId=seats.OfType<JsonObject>().ToDictionary(s=>(Guid)s["claimId"]!);
            var linked=new JsonArray();
            await using var cmd=new NpgsqlCommand("""
                SELECT r.claim_id,coalesce(p.display_name,gc.member_name(r.user_id)),s.subject,
                    CASE WHEN EXISTS(SELECT FROM gc.game_identity_observations o
                        WHERE o.identity=g.identity AND o.steam_id=g.steam_id AND o.from_game_server) THEN g.identity END
                FROM gc.event_reservations r
                JOIN gc.external_identities s ON s.user_id=r.user_id AND s.provider='steam'
                JOIN gc.external_identities d ON d.user_id=r.user_id AND d.provider='discord'
                LEFT JOIN gc.account_preferences p ON p.user_id=r.user_id
                LEFT JOIN gc.verified_game_identities g ON g.steam_id=s.subject
                WHERE r.event_id=$1 AND r.claim_id=ANY($2)
                ORDER BY r.slot_no
                """,conn,tx);
            cmd.Parameters.AddWithValue((Guid)snapshot["eventId"]!);
            cmd.Parameters.AddWithValue(byId.Keys.ToArray());
            await using var rows=await cmd.ExecuteReaderAsync(ct);
            while(await rows.ReadAsync(ct))
            {
                var steam=rows.GetString(2);
                if(!SteamAccounts.ValidId(steam)) continue;
                var reservation=byId[rows.GetGuid(0)].DeepClone().AsObject();
                reservation.Remove("claimId");
                reservation["playerName"]=DisplayText(rows.GetString(1),"Reserved");
                reservation["steamId"]=steam;
                reservation["armaUid"]=rows.IsDBNull(3)?"":rows.GetGuid(3).ToString();
                linked.Add(reservation);
            }
            snapshot["unlinked"]=seats.Count-linked.Count;
            snapshot["reservations"]=linked;
        }
        var wire=snapshot.ToJsonString();
        if(Encoding.UTF8.GetByteCount(wire)>Limit) return Results.StatusCode(413);
        return Results.Text(wire,"application/json");
    }

    private static string DisplayText(string name,string fallback)
    {
        var clean=new StringBuilder();
        int bytes=0;
        foreach(var rune in name.EnumerateRunes())
        {
            if(Rune.IsControl(rune) || rune.Value is '<' or '>') continue;
            if((bytes+=rune.Utf8SequenceLength)>128) break;
            clean.Append(rune);
        }
        return clean.ToString().Trim() is {Length:>0} value?value:fallback;
    }
}
