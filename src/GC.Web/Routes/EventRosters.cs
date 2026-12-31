using System.Security.Claims;
using GC.Infrastructure;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace GC.Web;

internal static class EventRosters
{
    internal sealed record Settings(Guid? MissionId, string Gate, DateTimeOffset? UnlockAt, string? MissionName = null);
    internal static Settings ReadSettings(NpgsqlDataReader row, int i) =>
        new(row.IsDBNull(i) ? null : row.GetGuid(i), row.GetString(i+2),
            row.IsDBNull(i+3) ? null : row.GetDateTime(i+3), row.GetString(i+1));

    private const string CatalogSlots = "m.metadata #> '{data,generated,playerSlots}'";
    private const string Eligible = "(lower(m.repository) <> 'global-conflicts-arma/gc-reforger-missions' OR " + MissionCatalog.VerifiedRuntimeSql + ") AND m.listed AND m.available AND m.repository NOT LIKE 'local/%' AND jsonb_typeof(" + CatalogSlots + ")='array' AND " + CatalogSlots + " <> '[]'::jsonb";
    private const string GateOpen = "ends_at > clock_timestamp() AND (slot_gate='open' OR (slot_gate='scheduled' AND unlock_at <= clock_timestamp()))";

    internal static async Task<IResult?> Configure(NpgsqlConnection conn, NpgsqlTransaction tx, Guid id, Settings settings, CancellationToken ct)
    {
        if (settings.Gate is not ("locked" or "open" or "scheduled") || (settings.Gate=="scheduled" && settings.UnlockAt is null))
            return Results.BadRequest(new {error="Choose a status and an unlock time for scheduled reservations."});
        // The event save already holds the event row lock. Claims acquire the same lock first.
        await using var state = new NpgsqlCommand("""
            SELECT roster_mission, EXISTS(SELECT FROM gc.event_reservations WHERE event_id=$1)
            FROM gc.community_events WHERE id=$1
            """,conn,tx);
        state.Parameters.AddWithValue(id);
        await using var reader=await state.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        Guid? current=reader.IsDBNull(0) ? null : reader.GetGuid(0);
        var claimed=reader.GetBoolean(1);
        await reader.CloseAsync();
        if(current!=settings.MissionId)
        {
            if(claimed) return Results.Conflict(new {error="Members still hold slots in this mission. Release those reservations before changing missions."});
            if(settings.MissionId is {} mission)
            {
                await using var fetch=new NpgsqlCommand($$"""
                    SELECT m.name,coalesce(m.world_guid,''),({{CatalogSlots}})::text,coalesce(m.metadata #> '{data,factionNames}','{}')::text,coalesce(m.metadata #> '{data,factionColors}','{}')::text
                    FROM gc.catalog_missions m WHERE m.id=$1 AND {{Eligible}}
                    """,conn,tx);
                fetch.Parameters.AddWithValue(mission);
                await using var catalog=await fetch.ExecuteReaderAsync(ct);
                if (!await catalog.ReadAsync(ct)) return Results.BadRequest(new {error="This mission has no published roster or is no longer in the catalogue."});
                var title=catalog.GetString(0);
                var slots=RosterMetadata.Resolve(catalog.GetString(2),catalog.GetString(1),catalog.GetString(3),catalog.GetString(4));
                await catalog.CloseAsync();
                await using var copy=new NpgsqlCommand("""
                    UPDATE gc.community_events SET roster_groups='[]',briefings='{}',roster_mission=$2,roster_title=$3,roster=$4,reserved_slots=ARRAY[]::text[] WHERE id=$1
                    """,conn,tx);
                copy.Parameters.AddWithValue(id);
                copy.Parameters.AddWithValue(mission);
                copy.Parameters.AddWithValue(title);
                copy.Parameters.AddWithValue(NpgsqlDbType.Jsonb,slots.ToJsonString());
                await copy.ExecuteNonQueryAsync(ct);
            }
            else
            {
                await using var clear=new NpgsqlCommand("UPDATE gc.community_events SET roster_groups='[]',briefings='{}',roster_mission=null,roster_title='',roster='[]',reserved_slots='{}' WHERE id=$1",conn,tx);
                clear.Parameters.AddWithValue(id);
                await clear.ExecuteNonQueryAsync(ct);
            }
        }
        await using var gate=new NpgsqlCommand("UPDATE gc.community_events SET slot_gate=$2,unlock_at=$3 WHERE id=$1",conn,tx);
        gate.Parameters.AddWithValue(id);
        gate.Parameters.AddWithValue(settings.MissionId is null ? "locked" : settings.Gate);
        gate.Parameters.AddWithValue(NpgsqlDbType.TimestampTz,settings.Gate=="scheduled" && settings.MissionId.HasValue ? (object)settings.UnlockAt!.Value.UtcDateTime : DBNull.Value);
        await gate.ExecuteNonQueryAsync(ct);
        return null;
    }

    public static void Map(WebApplication app)
    {
        EventRosterGroups.Map(app);
        app.MapGet("/api/events/roster-missions", async ([FromServices] NpgsqlDataSource db,CancellationToken ct) =>
        {
            await using var cmd=db.CreateCommand($$"""
                SELECT m.id,m.name,jsonb_array_length({{CatalogSlots}}),coalesce(m.metadata #>> '{repositoryFacts,terrain,name}','')
                FROM gc.catalog_missions m WHERE {{Eligible}} ORDER BY lower(m.name),m.id
                """);
            var missions=new List<object>();
            await using var rows=await cmd.ExecuteReaderAsync(ct);
            while(await rows.ReadAsync(ct)) missions.Add(new {id=rows.GetGuid(0),name=rows.GetString(1),slots=rows.GetInt32(2),terrain=rows.GetString(3)});
            return Results.Ok(missions);
        }).RequireAuthorization(EventManagementRequirement.Policy);
        app.MapGet("/api/events/{id:guid}/roster", Read);
        app.MapGet("/api/events/{id:guid}/roster/changes", (Guid id, CancellationToken ct) =>
            Results.ServerSentEvents(EventRosterChanges.Subscribe(id,ct)));
        app.MapPut("/api/events/{id:guid}/roster/{slot:int}/lock", SetLock)
            .RequireAuthorization(EventManagementRequirement.Policy);
        app.MapPost("/api/events/{id:guid}/roster/{slot:int}", (HttpContext http, Guid id, int slot, int revision,Guid? replace,
            [FromServices] NpgsqlDataSource db, IAuthorizationService auth, IAntiforgery csrf) => Change(http,id,slot,revision,false,db,auth,csrf,replace)).RequireAuthorization();
        app.MapDelete("/api/events/{id:guid}/roster/{slot:int}", (HttpContext http, Guid id, int slot, int revision,Guid? remove,
            [FromServices] NpgsqlDataSource db, IAuthorizationService auth, IAntiforgery csrf) => Change(http,id,slot,revision,true,db,auth,csrf,remove)).RequireAuthorization();
    }

    private static async Task<bool> MayJoin(HttpContext http, IAuthorizationService auth) =>
        http.User.Identity?.IsAuthenticated == true &&
        ((await auth.AuthorizeAsync(http.User,http,SessionReadRequirement.Policy)).Succeeded ||
         (await auth.AuthorizeAsync(http.User,http,EventManagementRequirement.Policy)).Succeeded);

    private static async Task<IResult> Read(HttpContext http, Guid id,[FromServices] NpgsqlDataSource db,IAuthorizationService auth,CancellationToken ct)
    {
        http.Response.Headers.CacheControl="private, no-store";
        var canManage=(await auth.AuthorizeAsync(http.User,http,EventManagementRequirement.Policy)).Succeeded;
        var mayJoin=http.User.Identity?.IsAuthenticated == true &&
            (canManage || (await auth.AuthorizeAsync(http.User,http,SessionReadRequirement.Policy)).Succeeded);
        Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier),out var user);
        await using var cmd=db.CreateCommand($$"""
            SELECT roster_mission,roster_title,roster::text,slot_gate,unlock_at,e.revision,{{GateOpen}},ends_at<=clock_timestamp(),
                   (SELECT coalesce(jsonb_object_agg(r.slot_no,jsonb_build_object('name',coalesce(p.display_name,gc.member_name(r.user_id)),'mine',r.user_id=$2,'claimId',r.claim_id,
                        'linked',EXISTS(SELECT FROM gc.external_identities s WHERE s.user_id=r.user_id AND s.provider='steam'))),jsonb_build_object())::text
                    FROM gc.event_reservations r LEFT JOIN gc.account_preferences p ON p.user_id=r.user_id WHERE r.event_id=e.id),
                   coalesce(m.world_guid,''),coalesce(m.metadata #> '{data,factionNames}', '{}')::text,coalesce(m.metadata #> '{data,factionColors}','{}')::text,({{CatalogSlots}})::text,
                   (SELECT coalesce(jsonb_object_agg(key,jsonb_build_object('commander',value->'commander','grants',value->'grants','invitations',value->'invitations')),'{}')::text
                    FROM jsonb_each(e.briefings) WHERE $3 OR EXISTS(SELECT FROM gc.event_reservations mine WHERE mine.event_id=e.id AND mine.user_id=$2)),e.roster_groups::text
            FROM gc.community_events e LEFT JOIN gc.catalog_missions m ON m.id=e.roster_mission WHERE e.id=$1
            """);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(user);
        cmd.Parameters.AddWithValue(mayJoin);
        await using var rows=await cmd.ExecuteReaderAsync(ct);
        if(!await rows.ReadAsync(ct)) return Results.NotFound();
        if(rows.IsDBNull(0)) return Results.NoContent();
        var roster=RosterMetadata.Resolve(rows.GetString(2), rows.GetString(9), rows.GetString(10),rows.GetString(11), rows.IsDBNull(12) ? null : rows.GetString(12));
        var holders=JsonSerializer.Deserialize<Dictionary<int,EventBriefings.Holder>>(rows.GetString(8),JsonSerializerOptions.Web)!;
        using var claims=JsonDocument.Parse(rows.GetString(8));
        var mine=claims.RootElement.EnumerateObject().Where(p=>p.Value.GetProperty("mine").GetBoolean()).Select(p=>int.Parse(p.Name)).FirstOrDefault(-1);
        var (briefingFactions,editBriefingFaction,briefingGrants)=EventBriefings.Access(roster,rows.GetString(13),mine,canManage,holders);
        return Results.Ok(new {formations=EventRosterGroups.Read(rows.GetString(14),roster),briefingFactions,editBriefingFaction,briefingGrants,missionId=rows.GetGuid(0),mission=rows.GetString(1),slots=roster,
            gate=rows.GetString(3), unlockAt=rows.IsDBNull(4)?(DateTime?)null:rows.GetDateTime(4), revision=rows.GetInt32(5),
            open=rows.GetBoolean(6),ended=rows.GetBoolean(7),claims=holders.ToDictionary(p=>p.Key,p=>new {p.Value.Name,mine=p.Key==mine,
                claimId=canManage || p.Key==mine ? (Guid?)p.Value.ClaimId : null,
                linked=canManage || p.Key==mine ? (bool?)p.Value.Linked : null}),mayJoin,canManage,signedIn=user!=Guid.Empty});
    }

    private static async Task<IResult> SetLock(HttpContext http, Guid id, int slot, string scope, bool locked, int revision,
        [FromServices] NpgsqlDataSource db, IAntiforgery csrf)
    {
        try { await csrf.ValidateRequestAsync(http); }
        catch (AntiforgeryValidationException) { return Results.BadRequest(new { error="Refresh the page and try again." }); }
        if (scope is not ("slot" or "squad")) return Results.BadRequest();
        var ct=http.RequestAborted;
        await using var conn=await db.OpenConnectionAsync(ct);
        await using var tx=await conn.BeginTransactionAsync(ct);
        await using var command=new NpgsqlCommand("SELECT revision,roster::text FROM gc.community_events WHERE id=$1 FOR UPDATE",conn,tx);
        command.Parameters.AddWithValue(id);
        await using var reader=await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return Results.NotFound();
        if (reader.GetInt32(0)!=revision) return Results.Conflict(new {error="The event changed. Review the updated roster."});
        var roster=JsonNode.Parse(reader.GetString(1))!.AsArray();
        await reader.CloseAsync();
        if (slot<0 || slot>=roster.Count) return Results.NotFound();
        var selected=roster[slot]!;
        if (scope=="slot") selected["slotLocked"]=locked;
        else
        {
            var squad=RosterMetadata.SquadKey(selected);
            foreach (var member in roster.OfType<JsonObject>())
                if (RosterMetadata.SquadKey(member)==squad) member["squadLocked"]=locked;
        }
        await using var update=new NpgsqlCommand("UPDATE gc.community_events SET roster=$2 WHERE id=$1",conn,tx);
        update.Parameters.AddWithValue(id);
        update.Parameters.AddWithValue(NpgsqlDbType.Jsonb,roster.ToJsonString());
        await update.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        EventRosterChanges.Publish(id);
        return Results.NoContent();
    }

    private static async Task<IResult> Change(HttpContext http, Guid id,int slot,int revision,bool leave,NpgsqlDataSource db,IAuthorizationService auth,IAntiforgery csrf,Guid? expected)
    {
        try { await csrf.ValidateRequestAsync(http); }
        catch(AntiforgeryValidationException) { return Results.BadRequest(new {error="Refresh the page and try again."}); }
        if(!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier),out var user)) return Results.Unauthorized();
        if(!leave && !await MayJoin(http,auth)) return Results.Forbid();
        if(leave && expected.HasValue && !(await auth.AuthorizeAsync(http.User,http,EventManagementRequirement.Policy)).Succeeded)
            return Results.Forbid();
        var ct=http.RequestAborted;
        await using var conn=await db.OpenConnectionAsync(ct);
        await using var tx=await conn.BeginTransactionAsync(ct);
        await using var guard=new NpgsqlCommand($"SELECT revision,jsonb_array_length(roster),{GateOpen}, coalesce((roster->$2->>'slotLocked')::boolean,false) OR coalesce((roster->$2->>'squadLocked')::boolean,false) FROM gc.community_events WHERE id=$1 FOR UPDATE",conn,tx);
        guard.Parameters.AddWithValue(id);
        guard.Parameters.AddWithValue(slot);
        await using var row=await guard.ExecuteReaderAsync(ct);
        if(!await row.ReadAsync(ct)) return Results.NotFound();
        if(row.GetInt32(0)!=revision) return Results.Conflict(new {error="The event changed. Review the updated roster."});
        if(slot<0 || slot>=row.GetInt32(1)) return Results.NotFound();
        if(!leave && !row.GetBoolean(2)) return Results.Conflict(new {error="Reservations are closed."});
        if(!leave && row.GetBoolean(3)) return Results.Conflict(new {error="This slot is locked."});
        await row.CloseAsync();
        // A failed swap rolls back the release as well. The opaque claim ID prevents
        // a stale admin tab from clearing a different player or a newer reservation.
        if(!leave && expected.HasValue)
        {
            await using var swap=new NpgsqlCommand("DELETE FROM gc.event_reservations WHERE event_id=$1 AND claim_id=$2 AND user_id=$3 AND slot_no<>$4",conn,tx);
            swap.Parameters.AddWithValue(id);
            swap.Parameters.AddWithValue(expected.Value);
            swap.Parameters.AddWithValue(user);
            swap.Parameters.AddWithValue(slot);
            if(await swap.ExecuteNonQueryAsync(ct)!=1) return Results.Conflict(new {error="Your reservation changed."});
        }
        await using var change=new NpgsqlCommand(leave
            ? expected.HasValue ? "DELETE FROM gc.event_reservations WHERE event_id=$1 AND slot_no=$2 AND claim_id=$3"
                                : "DELETE FROM gc.event_reservations WHERE event_id=$1 AND slot_no=$2 AND user_id=$3"
            : "INSERT INTO gc.event_reservations(event_id,slot_no,user_id) VALUES ($1,$2,$3) ON CONFLICT DO NOTHING",conn,tx);
        change.Parameters.AddWithValue(id);
        change.Parameters.AddWithValue(slot);
        change.Parameters.AddWithValue(leave ? expected??user : user);
        if(await change.ExecuteNonQueryAsync(ct)==0 && (!leave || expected.HasValue))
            return Results.Conflict(new {error=leave?"That reservation changed.":"That slot is taken or you already hold a slot in this event."});
        await tx.CommitAsync(ct);
        EventRosterChanges.Publish(id);
        return Results.NoContent();
    }
}
