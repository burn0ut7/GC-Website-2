using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace GC.Web;

internal static class EventBriefings
{
    internal sealed record Slot(int Index, string Faction, string Name, string Callsign);
    internal sealed record MarkerEdit(string Key,string Label,double Rotation,double[] Position,long? Color=null,double? Size=null,bool? WorldScale=null,string? IconName=null,string? IconResource=null,bool Deleted=false);
    internal sealed record Board(int Revision, int? Commander, int[] Grants, Mark[] Markers, Stroke[] Shapes, MarkerEdit[]? MarkerEdits=null)
    {
        internal static readonly Board Empty = new(0,null,[],[],[]);
    }
    internal sealed record Mark(string IconResource,string IconName,string Label,double[] Position,double Rotation,
        double Size,double MinSize,bool WorldScale,long Color);
    internal sealed record Stroke(string Source,double[] Points,double Width,bool WorldWidth,bool Closed,bool Inverted,long LineColor,long FillColor);
    internal sealed record Edit(Guid MissionId,int EventRevision,int Revision,string Faction,Mark[] Markers,Stroke[] Shapes,MarkerEdit[]? MarkerEdits=null);
    internal sealed record SlotGrant(int Slot,int EventRevision,bool Granted);
    internal sealed record Assignment(Guid MissionId,int EventRevision,int Revision,string Faction,int Slot);

    internal sealed record Context(Guid MissionId,string Title,int Revision,string World,string Terrain,List<Slot> Slots,
        int Mine,bool Staff,JsonObject Boards,JsonArray? Initial,JsonArray? Roster=null)
    {
        internal IEnumerable<string> Factions => Slots.Select(s=>s.Faction).Where(f=>f.Length>0).Distinct();
        internal IEnumerable<JsonObject> Seed(string faction) =>
            Initial?.OfType<JsonObject>().Where(x=>x["factions"] is JsonArray keys &&
                (keys.Count==0 || keys.Any(k=>(string?)k==faction))) ?? [];

        internal Dictionary<string,JsonObject> SeedMarkers(string faction)
        {
            var result=new Dictionary<string,JsonObject>();
            foreach(var entry in Seed(faction).Where(x=>(string?)x["kind"]=="marker"))
            {
                if(entry["item"] is not JsonObject item) continue;
                var hash=Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(item.ToJsonString())));
                var key=hash;
                for(var duplicate=1;result.ContainsKey(key);duplicate++) key=hash+"-"+duplicate;
                var marker=item.DeepClone().AsObject();
                marker["sourceName"]=(string?)entry["sourceName"] ?? "";
                marker["textColor"]=(long?)entry["textColor"] ?? 0xff000000L;
                marker["alignText"]=(bool?)entry["alignText"] ?? false;
                var yaw=(double?)marker["rotation"] ?? 0;
                marker["rotation"]=((yaw-90)%360+360)%360;
                result.Add(key,marker);
            }
            return result;
        }
        internal Board Get(string faction) => Boards[faction]?.Deserialize<Board>(JsonSerializerOptions.Web) ?? Board.Empty;
        internal int? Commander(string faction) => CatalogCommander(faction) ?? Get(faction).Commander;
        internal int? CatalogCommander(string faction)
        {
            foreach(var names in new[] { new[]{"CO","Commanding Officer","Force Commander","Company Commander"},
                new[]{"Platoon Commander","Platoon Leader","Naval Infantry Platoon Leader"} })
            {
                var matches=Slots.Where(s=>s.Faction==faction && names.Contains(s.Name,StringComparer.OrdinalIgnoreCase)).ToArray();
                if(matches.Length>0) return matches.Length==1 ? matches[0].Index : null;
            }
            return null;
        }
        internal bool CanEdit(string faction) => Mine>=0 && Commander(faction)==Mine;
        internal bool CanRead(string faction) => Staff || CanEdit(faction) || (Mine>=0 &&
            Slots[Mine].Faction==faction && Get(faction).Grants.Contains(Mine));
    }

    internal static async Task<Context?> Load(HttpContext http,Guid id,NpgsqlConnection conn,NpgsqlTransaction? tx,bool staff)
    {
        if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier),out var user)) return null;
        await using var query=new NpgsqlCommand("""
            SELECT e.roster_mission,e.roster_title,e.revision,e.roster::text,e.briefings::text,
                m.metadata #>> '{data,world}',m.metadata #>> '{repositoryFacts,terrain,name}',
                m.metadata #>> '{snapshot,briefingLayers}',coalesce(r.slot_no,-1),coalesce(m.world_guid,''),(m.metadata #> '{data,generated,playerSlots}')::text
            FROM gc.community_events e JOIN gc.catalog_missions m ON m.id=e.roster_mission
            LEFT JOIN gc.event_reservations r ON r.event_id=e.id AND r.user_id=$2 WHERE e.id=$1
            """+(tx is null ? "" : " FOR UPDATE OF e"),conn,tx);
        query.Parameters.AddWithValue(id);
        query.Parameters.AddWithValue(user);
        await using var row=await query.ExecuteReaderAsync(http.RequestAborted);
        if(!await row.ReadAsync(http.RequestAborted)) return null;
        var roster=RosterMetadata.Resolve(row.GetString(3),row.GetString(9),"{}","{}",row.IsDBNull(10)?null:row.GetString(10));
        var slots=ReadSlots(roster);
        return new(row.GetGuid(0),row.GetString(1),row.GetInt32(2),row.IsDBNull(5)?"":row.GetString(5),
            row.IsDBNull(6)?"":row.GetString(6),slots,row.GetInt32(8),staff,JsonNode.Parse(row.GetString(4))!.AsObject(),
            row.IsDBNull(7)?null:JsonNode.Parse(row.GetString(7)) as JsonArray,roster);
    }

    internal static (string[] Visible,string? Editable,int[] Grants) Access(JsonArray roster,string boards,int mine,bool staff)
    {
        if(!staff && mine<0) return ([],null,[]);
        var slots=ReadSlots(roster);
        var c=new Context(Guid.Empty,"",0,"","",slots,mine,staff,JsonNode.Parse(boards)!.AsObject(),null);
        var editable=c.Factions.FirstOrDefault(c.CanEdit);
        return (c.Factions.Where(c.CanRead).ToArray(),editable,editable==null?[]:c.Get(editable).Grants);
    }

    private static List<Slot> ReadSlots(JsonArray roster) => roster.Select((s,i)=>
        new Slot(i,RosterMetadata.SquadKey(s!).Faction,(string?)s!["name"]??"", (string?)s["callsign"]??"")).ToList();

    internal static async Task<bool> HasAccess(HttpContext http, Guid id,NpgsqlDataSource db,bool staff)
    {
        if(http.User.Identity?.IsAuthenticated!=true) return false;
        await using var conn=await db.OpenConnectionAsync(http.RequestAborted);
        var state=await Load(http,id,conn,null,staff);
        return state!=null && state.Factions.Any(state.CanRead);
    }

    internal static void Map(WebApplication app)
    {
        app.MapGet("/events/{id:guid}/briefing",async (Guid id,HttpContext http,[FromServices] NpgsqlDataSource db,IAuthorizationService auth)=>{
            http.Response.Headers.CacheControl="private, no-store";
            var staff=(await auth.AuthorizeAsync(http.User,http,EventManagementRequirement.Policy)).Succeeded;
            if(!await HasAccess(http,id,db,staff)) return Results.Forbid();
            var folder=Path.Combine(AppContext.BaseDirectory,"Pages");
            var page=await File.ReadAllTextAsync(Path.Combine(folder,"playback.html"));
            var tools=await File.ReadAllTextAsync(Path.Combine(folder,"briefing-tools.html"));
            page=page.Replace("<title>Playback","<title>Faction briefing").Replace("</head>","<link rel=\"stylesheet\" href=\"/event-briefing.css\"></head>")
                .Replace("field playback-page","field playback-page briefing-page").Replace(">Playback</h1>",">Faction briefing</h1>"+tools);
            return Results.Content(page,"text/html");
        }).RequireAuthorization();
        app.MapGet("/api/events/{id:guid}/briefing",async (Guid id,string? faction,HttpContext http,[FromServices] NpgsqlDataSource db,IAuthorizationService auth)=>{
            http.Response.Headers.CacheControl="private, no-store";
            var staff=(await auth.AuthorizeAsync(http.User,http,EventManagementRequirement.Policy)).Succeeded;
            await using var conn=await db.OpenConnectionAsync(http.RequestAborted);
            var context=await Load(http,id,conn,null,staff);
            if(context==null) return Results.NotFound();
            var factions=context.Factions.Where(context.CanRead).ToArray();
            faction??=factions.FirstOrDefault(context.CanEdit) ?? factions.FirstOrDefault();
            if(faction==null || !factions.Contains(faction)) return Results.Forbid();
            var board=context.Get(faction);
            var markers=context.SeedMarkers(faction);
            foreach(var (key,marker) in markers) marker["sourceKey"]=key;
            var edits=(board.MarkerEdits??[]).Where(e=>markers.ContainsKey(e.Key)).ToArray();
            foreach(var edit in edits)
            {
                if(edit.Deleted) markers.Remove(edit.Key);
                else ApplyMarkerEdit(markers[edit.Key],edit);
            }
            return Results.Ok(new {context.MissionId,context.Title,eventRevision=context.Revision,context.World,context.Terrain,
                faction,factionName=(string?)context.Roster?[context.Slots.First(s=>s.Faction==faction).Index]?["factionName"] ?? faction,factions,canEdit=context.CanEdit(faction),canAssign=staff && context.CatalogCommander(faction)==null,commander=context.Commander(faction),
                slots=context.Slots.Where(s=>s.Faction==faction), board.Revision,board.Markers,board.Shapes,
                initialAvailable=context.Initial!=null,
                initialMarkers=markers.Values,markerEdits=context.CanEdit(faction)?edits:[],
                initialShapes=context.Seed(faction).Where(x=>(string?)x["kind"]=="shape").Select(x=>x["item"])});
        }).RequireAuthorization();
        app.MapPut("/api/events/{id:guid}/briefing", (Guid id,Edit edit,HttpContext http,[FromServices] NpgsqlDataSource db,
            IAuthorizationService auth,IAntiforgery csrf)=>Save(http,id,db,auth,csrf,edit,null)).RequireAuthorization()
            .WithMetadata(new RequestSizeLimitAttribute(512*1024));
        app.MapPut("/api/events/{id:guid}/roster/{slot:int}/briefing-access",(Guid id,int slot,int revision,bool granted,HttpContext http,
            [FromServices] NpgsqlDataSource db,IAuthorizationService auth,IAntiforgery csrf)=>
            Save(http,id,db,auth,csrf,null,null,new SlotGrant(slot,revision,granted))).RequireAuthorization();
        app.MapPut("/api/events/{id:guid}/briefing/commander",(Guid id,Assignment assignment,HttpContext http,[FromServices] NpgsqlDataSource db,
            IAuthorizationService auth,IAntiforgery csrf)=>Save(http,id,db,auth,csrf,null,assignment)).RequireAuthorization(EventManagementRequirement.Policy);
    }

    private static void ApplyMarkerEdit(JsonObject marker,MarkerEdit edit)
    {
        marker["label"]=edit.Label;
        marker["rotation"]=edit.Rotation;
        marker["position"]=JsonSerializer.SerializeToNode(edit.Position);
        if(edit.Color.HasValue) marker["color"]=edit.Color.Value;
        if(edit.Size.HasValue) marker["size"]=edit.Size.Value;
        if(edit.WorldScale.HasValue) marker["worldScale"]=edit.WorldScale.Value;
        marker["textColor"]=marker["color"]?.DeepClone();
        marker["alignText"]=false;
        if(edit.IconResource!=null) {marker["iconName"]=edit.IconName;marker["iconResource"]=edit.IconResource;}
    }

    internal static async Task<string> LaunchSnapshot(HttpContext http,Guid eventId,Guid missionId,Guid launchId,NpgsqlConnection conn,NpgsqlTransaction tx)
    {
        var context=await Load(http,eventId,conn,tx,false);
        if(context==null || context.MissionId!=missionId) throw new ArgumentException("The event no longer uses this mission.");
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
            var seeds=context.SeedMarkers(faction);
            var edits=new JsonArray();
            foreach(var edit in board.MarkerEdits ?? [])
            {
                if(!seeds.TryGetValue(edit.Key,out var m)) continue;
                var original=m["position"]!.DeepClone();
                var sourceName=(string?)m["sourceName"] ?? "";
                // The v1 game reader replaces the original symbol. An empty transparent replacement suppresses it.
                if(edit.Deleted) {m["label"]="";m["color"]=0L;}
                else ApplyMarkerEdit(m,edit);
                edits.Add(new JsonObject {["sourceName"]=sourceName,["originalPosition"]=original,["marker"]=WireMarker(m)});
            }
            var markers=new JsonArray();
            foreach(var m in board.Markers) markers.Add(WireMarker(JsonSerializer.SerializeToNode(m,JsonSerializerOptions.Web)!.AsObject()));
            factions.Add(JsonSerializer.SerializeToNode(new {faction,markers,markerEdits=edits,
                shapes=board.Shapes.Select(s=>s with {LineColor=unchecked((int)s.LineColor),FillColor=unchecked((int)s.FillColor)})},JsonSerializerOptions.Web));
        }
        var snapshot=JsonSerializer.Serialize(new {schemaVersion=1,launchId,eventId,missionId,factions});
        if(factions.Count>32 || System.Text.Encoding.UTF8.GetByteCount(snapshot)>4*1024*1024)
            throw new ArgumentException("This event briefing exceeds the game limit of 32 factions or 4 MiB.");
        return snapshot;
    }

    private static bool ValidSymbol(string? resource,string? name) => name is {Length:>0 and <=80} && name.All(ch=>char.IsAsciiLetterOrDigit(ch)||ch is '-' or '_')
            && resource is "UI/Textures/Icons/icons_mapMarkersUI.imageset" or "imagesets/Soviet_Tactical_Graphics.imageset"
                or "UI/Textures/GroupManagement/FlagIcons/GroupFlagsBlufor.imageset"
                or "UI/Textures/GroupManagement/FlagIcons/GroupFlagsCivilian.imageset"
                or "UI/Textures/GroupManagement/FlagIcons/GroupFlagsIndfor.imageset"
                or "UI/Textures/GroupManagement/FlagIcons/GroupFlagsOpfor.imageset"
                or "UI/Textures/GroupManagement/FlagIcons/GroupFlagsShared.imageset";

    private static bool Valid(Edit e)
    {
        bool Coordinate(double v)=>double.IsFinite(v) && Math.Abs(v)<=1_000_000;
        bool Color(long v)=>v>=int.MinValue && v<=uint.MaxValue;
        return e.Markers is {Length:<=512} && e.Markers.All(m=>m!=null && m.Position is {Length:3} && m.Position.All(Coordinate)
            && m.Label is {Length:<=160} && ValidSymbol(m.IconResource,m.IconName)
            && m.Size is >=1 and <=2048 && m.MinSize is >=0 and <=512 && m.Rotation is >=-360 and <=360 && Color(m.Color))
            && e.Shapes is {Length:<=384} && e.Shapes.All(s=>s!=null && s.Source=="tilw" && s.Points is {Length:>=4 and <=8192}
            && s.Points.Length%2==0 && (!s.Closed || s.Points.Length>=6) && s.Points.All(Coordinate) && s.Width is >=0 and <=112.5 && Color(s.LineColor) && Color(s.FillColor));
    }

    private static async Task<IResult> Save(HttpContext http,Guid id,NpgsqlDataSource db,IAuthorizationService auth,IAntiforgery csrf,Edit? edit,Assignment? assignment,SlotGrant? grant=null)
    {
        try { await csrf.ValidateRequestAsync(http); }
        catch(AntiforgeryValidationException) { return Results.BadRequest(); }
        var staff=(await auth.AuthorizeAsync(http.User,http,EventManagementRequirement.Policy)).Succeeded;
        await using var conn=await db.OpenConnectionAsync(http.RequestAborted);
        await using var tx=await conn.BeginTransactionAsync(http.RequestAborted);
        await using var guard=new NpgsqlCommand("SELECT id FROM gc.community_events WHERE id=$1 FOR UPDATE",conn,tx);
        guard.Parameters.AddWithValue(id);
        await guard.ExecuteScalarAsync(http.RequestAborted);
        var c=await Load(http,id,conn,tx,staff);
        if(c==null) return Results.NotFound();
        if(grant!=null && (grant.Slot<0 || grant.Slot>=c.Slots.Count)) return Results.BadRequest();
        var faction=grant!=null ? c.Slots[grant.Slot].Faction : edit?.Faction ?? assignment?.Faction;
        if(faction==null || !c.Factions.Contains(faction) || (assignment!=null ? !staff : !c.CanEdit(faction))) return Results.Forbid();
        var board=c.Get(faction);
        if((edit?.EventRevision ?? assignment?.EventRevision ?? grant!.EventRevision)!=c.Revision ||
            (grant==null && ((edit?.MissionId??assignment!.MissionId)!=c.MissionId || (edit?.Revision??assignment!.Revision)!=board.Revision))) return Results.Conflict(new {error="The briefing or roster changed. Reload to review the current version."});
        if(edit!=null)
        {
            if(!Valid(edit)) return Results.BadRequest(new {error="Invalid briefing."});
            if(edit.MarkerEdits is {} edits)
            {
                var validKeys=c.SeedMarkers(faction).Keys.ToHashSet();
                if(edits.Length>512 || edits.Any(m=>m==null || !validKeys.Remove(m.Key) ||
                    m.Size is <1 or >2048 || m.Color is <int.MinValue or >uint.MaxValue ||
                    ((m.IconName!=null || m.IconResource!=null) && !ValidSymbol(m.IconResource,m.IconName)) ||
                    m.Label is not {Length:<=160} || m.Rotation is < -360 or > 360 ||
                    m.Position is not {Length:3} || m.Position.Any(v=>!double.IsFinite(v)||Math.Abs(v)>1_000_000)))
                    return Results.BadRequest(new {error="Mission marker changed or is invalid. Reload and try again."});
                board=board with {MarkerEdits=edits};
            }
            board=board with {Markers=edit.Markers,Shapes=edit.Shapes};
        }
        else if(grant!=null)
        {
            if(grant.Slot==c.Commander(faction)) return Results.BadRequest(new {error="The CO already has briefing access."});
            board=board with {Grants=grant.Granted ? board.Grants.Append(grant.Slot).Distinct().ToArray() : board.Grants.Where(i=>i!=grant.Slot).ToArray()};
        }
        else
        {
            if(c.CatalogCommander(faction)!=null) return Results.Forbid();
            if(!c.Slots.Any(s=>s.Index==assignment!.Slot && s.Faction==faction)) return Results.BadRequest();
            board=board with {Commander=assignment!.Slot};
        }
        if(grant==null) board=board with {Revision=board.Revision+1};
        c.Boards[faction]=JsonSerializer.SerializeToNode(board,JsonSerializerOptions.Web);
        await using var update=new NpgsqlCommand("UPDATE gc.community_events SET briefings=$2 WHERE id=$1",conn,tx);
        update.Parameters.AddWithValue(id);
        update.Parameters.AddWithValue(NpgsqlDbType.Jsonb,c.Boards.ToJsonString());
        await update.ExecuteNonQueryAsync(http.RequestAborted);
        await tx.CommitAsync(http.RequestAborted);
        if(grant!=null || assignment!=null) EventRosterChanges.Publish(id);
        return Results.Ok(new {board.Revision});
    }
}
