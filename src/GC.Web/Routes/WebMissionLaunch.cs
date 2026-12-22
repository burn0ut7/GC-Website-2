using System.Security.Claims;
using GC.Infrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Npgsql;

namespace GC.Web;

public static class WebMissionLaunch
{
    public sealed record Submission(Guid RequestId, bool PostToDiscord=false,Guid? EventId=null, LaunchMods? ModSelection=null);

    internal static Guid Server(IConfiguration config)
    {
        var intakeEnabled=config.GetValue<bool>("Ingest:Enabled");
        Guid.TryParse(config["Ingest:ServerId"],out var intakeServer);
        var key=config["MissionLaunch:WorkerKey"];
        var target=config["MissionLaunch:ServerId"];
        if(string.IsNullOrEmpty(key) && string.IsNullOrEmpty(target)) return intakeEnabled ? intakeServer : Guid.Empty;
        if(string.IsNullOrWhiteSpace(key) || key.Length<32 || !Guid.TryParse(target,out var server) || server==Guid.Empty)
            throw new InvalidOperationException("Mission launches require MissionLaunch:ServerId and a private WorkerKey of at least 32 characters.");
        if(intakeEnabled && server!=intakeServer)
            throw new InvalidOperationException("MissionLaunch:ServerId must match the enabled Ingest:ServerId for this server.");
        return server;
    }

    public static void Map(WebApplication app)
    {
        var server=Server(app.Configuration);
        if(server==Guid.Empty && OperatingSystem.IsWindows())server=MissionLaunchQueue.LocalLobby;
        var local=server==MissionLaunchQueue.LocalLobby;
        var managedLauncher=local || !string.IsNullOrEmpty(app.Configuration["MissionLaunch:WorkerKey"]);
        var group = app.MapGroup("/api/mission-launch");
        group.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "private, no-store";
            return await next(context);
        });
        group.MapGet("/access", async (HttpContext http, IAuthorizationService auth) =>
            Results.Ok(new { configured = server!=Guid.Empty, local, allowed = (await auth.AuthorizeAsync(http.User, http, "mission-launch")).Succeeded,
                records = (await auth.AuthorizeAsync(http.User, http, SessionReadRequirement.Policy)).Succeeded }));
        group.MapGet("/{id:guid}/mods", async (Guid id, MissionMods mods, HttpContext http, CancellationToken ct) =>
        {
            if (!managedLauncher || http.RequestServices.GetService<NpgsqlDataSource>() is not {} db) return Results.StatusCode(503);
            return await mods.LaunchOptions(db,id,ct);
        }).RequireAuthorization("mission-launch");
        group.MapGet("/workshop-modes/{id}", (string id,MissionMods mods,CancellationToken ct) =>
            mods.LookupMode(id,ct)).RequireAuthorization("manual-mission").RequireRateLimiting("intake");
        group.MapGet("/workshop-modes", async (HttpContext http,CancellationToken ct) =>
        {
            if(http.RequestServices.GetService<NpgsqlDataSource>() is not {} db) return Results.StatusCode(503);
            await using var query=db.CreateCommand("""
                SELECT jsonb_build_object('modes',coalesce(workshop_scenarios,'[]'::jsonb),
                    'installed',coalesce(installed_mods,'{}'::jsonb))::text FROM gc.game_host_status
                WHERE checked_at>now()-interval '2 minutes'
                """);
            return Results.Text(await query.ExecuteScalarAsync(ct) as string ?? "{}","application/json");
        }).RequireAuthorization("manual-mission");
        group.MapGet("/packs", async (HttpContext http,CancellationToken ct) =>
        {
            if(http.RequestServices.GetService<NpgsqlDataSource>() is not {} db) return Results.StatusCode(503);
            await using var conn=await db.OpenConnectionAsync(ct);
            return Results.Ok(await LaunchMods.AllPacks(conn,null,ct));
        }).RequireAuthorization("manual-mission");
        group.MapPost("/packs", async (LaunchMods.NewPack input,HttpContext http,IAntiforgery csrf,CancellationToken ct) =>
        {
            try { await csrf.ValidateRequestAsync(http); }
            catch (AntiforgeryValidationException) { return Results.BadRequest(new {error="Refresh the page and try again."}); }
            if(!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier),out var creator)) return Results.Unauthorized();
            if(http.RequestServices.GetService<NpgsqlDataSource>() is not {} db) return Results.StatusCode(503);
            try { return Results.Ok(new {id=await LaunchMods.SavePack(db,input,creator,ct)}); }
            catch(ArgumentException e) { return Results.BadRequest(new {error=e.Message}); }
        }).RequireAuthorization("manual-mission").RequireRateLimiting("intake");
        group.MapGet("/manual", () => Results.NoContent()).RequireAuthorization("manual-mission");
        group.MapPost("/manual", async (ManualMissions.Input input, HttpContext http, IAntiforgery csrf, CancellationToken ct) =>
        {
            try { await csrf.ValidateRequestAsync(http); }
            catch (AntiforgeryValidationException) { return Results.BadRequest(new { error = "Refresh the page and try again." }); }
            if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var creator)) return Results.Unauthorized();
            if (http.RequestServices.GetService<NpgsqlDataSource>() is not {} db) return Results.StatusCode(503);
            try { return Results.Ok(new { id = await ManualMissions.Create(db, input, creator, ct) }); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        }).RequireAuthorization("manual-mission").RequireRateLimiting("intake");
        group.MapPost("/{id:guid}", async (Guid id, Submission input, HttpContext http, IAntiforgery csrf, CancellationToken ct) =>
        {
            try { await csrf.ValidateRequestAsync(http); }
            catch (AntiforgeryValidationException) { return Results.BadRequest(new { error = "Refresh the page and try again." }); }
            var account = http.User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!Guid.TryParse(account, out var user)) return Results.Unauthorized();
            if (server==Guid.Empty || http.RequestServices.GetService<NpgsqlDataSource>() is not {} db)
                return Results.StatusCode(503);
            try
            {
                if(input.ModSelection!=null && !managedLauncher) return Results.BadRequest(new {error="This host does not support mod selection."});
                var request = new MissionSelection.Launch(input.RequestId, id, "website:" + user);
                return Results.Ok(new { status = await MissionSelection.QueueStatus(db, server, request, ct, managedLauncher, postToDiscord:input.PostToDiscord,eventId:input.EventId,
                    modSelection:input.ModSelection,eventSnapshot:input.EventId is {} eventId ? (conn,tx)=>EventBriefings.LaunchSnapshot(http,eventId,id,input.RequestId,conn,tx):null) });
            }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
            catch (InvalidOperationException) { return Results.Conflict(); }
        }).RequireAuthorization("mission-launch").RequireRateLimiting("intake");
        group.MapGet("/{id:guid}/{requestId:guid}", async (Guid id, Guid requestId, HttpContext http, CancellationToken ct) =>
        {
            if (server==Guid.Empty || http.RequestServices.GetService<NpgsqlDataSource>() is not {} db)
                return Results.StatusCode(503);
            await using var query = db.CreateCommand("""
                SELECT status,requested_at,claimed_at,finished_at,outcome->>'processId',
                       outcome->'progress'->>'planReady',outcome->'progress'->>'startupRequested',outcome->>'summary',
                       outcome->'progress'->'activity',aar_status,aar_thread,outcome->'progress'->'serverUpdate',outcome->'progress'->'startup'
                FROM gc.mission_launch_requests
                WHERE request_id=$1 AND catalog_id=$2 AND server_id=$3 AND requester_identity=$4
                """);
            query.Parameters.AddWithValue(requestId);
            query.Parameters.AddWithValue(id);
            query.Parameters.AddWithValue(server);
            query.Parameters.AddWithValue("website:" + http.User.FindFirstValue(ClaimTypes.NameIdentifier));
            await using var row=await query.ExecuteReaderAsync(ct);
            if(!await row.ReadAsync(ct))return Results.NotFound();
            return Results.Ok(new { status=row.GetString(0), queuedAt=row.GetDateTime(1), discord=row.IsDBNull(9)?null:row.GetString(9),
                aarThreadUrl=row.IsDBNull(10)?null:$"https://discord.com/channels/{app.Configuration["Discord:GuildId"]}/{row.GetString(10)}",
                claimedAt=row.IsDBNull(2)?(DateTime?)null:row.GetDateTime(2),
                finishedAt=row.IsDBNull(3)?(DateTime?)null:row.GetDateTime(3),
                processId=row.IsDBNull(4)?null:row.GetString(4),planReadyAt=row.IsDBNull(5)?null:row.GetString(5),
                startupRequestedAt=row.IsDBNull(6)?null:row.GetString(6),
                activity=row.IsDBNull(8)?Array.Empty<string>():System.Text.Json.JsonSerializer.Deserialize<string[]>(row.GetString(8)),
                serverUpdate=row.IsDBNull(11)?(System.Text.Json.JsonElement?)null:System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(row.GetString(11)),
                startup=row.IsDBNull(12)?(System.Text.Json.JsonElement?)null:System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(row.GetString(12)),
                detail=local && row.GetString(0) is ("failed" or "completed") && !row.IsDBNull(7)?row.GetString(7):null });
        }).RequireAuthorization("mission-launch");
    }
}
