using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using GC.Infrastructure;
using Npgsql;
using Microsoft.AspNetCore.Http.Features;

namespace GC.Web;

public static class Integrations
{
    public sealed record FirstVisitRequest(Guid VisitId, Guid? MissionId);
    internal static Guid GameServer(IConfiguration config)
    {
        var server = WebMissionLaunch.Server(config);
        return server == Guid.Empty && OperatingSystem.IsWindows() ? MissionLaunchQueue.LocalLobby : server;
    }

    public static void Map(WebApplication app)
    {
        var key = app.Configuration["Ingest:ApiKey"];
        var archive = app.Configuration["Ingest:ArchivePath"];
        var enabled = app.Configuration.GetValue<bool>("Ingest:Enabled");
        var server = Guid.Empty;
        if (enabled)
        {
            if (key?.Length < 32 || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(archive) ||
                !Path.IsPathFullyQualified(archive) || !Guid.TryParse(app.Configuration["Ingest:ServerId"], out server) || server == Guid.Empty)
                throw new InvalidOperationException("Intake requires a 32+ character API key, server UUID and absolute private archive path.");
            PrivatePath.EnsureOutsideWebRoot(archive, app.Environment.WebRootPath);
        }
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(key ?? ""));
        var gameKey = app.Configuration["GameControl:ApiKey"];
        if (!string.IsNullOrEmpty(gameKey) && (gameKey.Length < 32 || string.IsNullOrWhiteSpace(gameKey)))
            throw new InvalidOperationException("Game control requires a private API key of at least 32 characters.");
        var gameDigest = string.IsNullOrEmpty(gameKey) ? null : SHA256.HashData(Encoding.UTF8.GetBytes(gameKey));
        IResult? AuthorizeServer(HttpContext context)
        {
            if (!enabled) return Results.Json(new { error = "intake_not_configured" }, statusCode: 503);
            return AuthorizeKey(context, expected);
        }
        IResult? AuthorizeGameControl(HttpContext context)
        {
            if (gameDigest is not null) return AuthorizeKey(context, gameDigest);
            if (enabled) return AuthorizeServer(context);
            return Results.Json(new { error = "game_control_not_configured" }, statusCode: 503);
        }
        IResult? AuthorizeKey(HttpContext context, byte[] digest)
        {
            var header = context.Request.Headers.Authorization.ToString();
            if (!header.StartsWith("Bearer ", StringComparison.Ordinal) ||
                !CryptographicOperations.FixedTimeEquals(digest, SHA256.HashData(Encoding.UTF8.GetBytes(header[7..]))))
                return Results.Unauthorized();
            if (!context.Request.IsHttps && !app.Environment.IsDevelopment())
                return Results.BadRequest(new { error = "https_required" });
            return null;
        }
        app.MapPost("/api/v1/ingest/{stream}/{recording:guid}/{revision:int}", async (HttpContext context, string stream, Guid recording, int revision) =>
        {
            if (AuthorizeServer(context) is { } denial) return denial;
            if (!Intake.ValidStream(stream) || revision < 0 || recording == Guid.Empty) return Results.BadRequest();
            var database = context.RequestServices.GetService<NpgsqlDataSource>();
            if (database is null) return Results.StatusCode(503);
            var maximum = LobbyBatch.MaximumBytes(stream);
            var sizeLimit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
            // This authenticated route enforces its stream-specific bound below, including chunked bodies.
            // Avoid Kestrel aborting a known oversized body while draining our explicit 413 response.
            if (sizeLimit is { IsReadOnly: false }) sizeLimit.MaxRequestBodySize = null;
            if (context.Request.ContentLength > maximum) return Results.StatusCode(413);
            using var memory = new MemoryStream();
            var buffer = new byte[16384];
            int length;
            while ((length = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) > 0)
            {
                if (memory.Length + length > maximum) return Results.StatusCode(413);
                await memory.WriteAsync(buffer.AsMemory(0, length), context.RequestAborted);
            }
            if (memory.Length == 0) return Results.BadRequest();
            var accepted = await Intake.Receive(database, archive!, server, stream, recording, revision, memory.ToArray(), context.RequestAborted,fromGameServer:true);
            return accepted ? Results.Json(new { status = "accepted" }, statusCode: 202) : Results.Conflict(new { error = "revision_conflict" });
        }).RequireRateLimiting("intake");
        app.MapGet("/api/v1/players/{identity:guid}/account", async (HttpContext context, Guid identity) =>
        {
            if (AuthorizeServer(context) is {} denial) return denial;
            var database=context.RequestServices.GetService<NpgsqlDataSource>();
            if(database is null)return Results.StatusCode(503);
            context.Response.Headers.CacheControl="no-store";
            var account=await SteamAccounts.Resolve(database,identity,context.RequestAborted);
            return account is null?Results.NotFound(new {error="identity_not_linked"}):Results.Ok(account);
        }).RequireRateLimiting("intake");
        GameAdminAccess.Map(app, AuthorizeGameControl);
        MissionReviewRoutes.MapGame(app, AuthorizeGameControl);
        app.MapPost("/api/v1/players/{identity:guid}/first-visit", async (HttpContext http, Guid identity,
            FirstVisitRequest request, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (AuthorizeGameControl(http) is {} denial) return denial;
            if (identity==Guid.Empty || request.VisitId==Guid.Empty || request.MissionId==Guid.Empty)
                return Results.BadRequest();
            if (http.RequestServices.GetService<NpgsqlDataSource>() is not {} db ||
                await PlayerFirstVisits.ResolveServer(db,app.Configuration["Ingest:ServerId"],ct) is not Guid historyServer)
            {
                http.Response.Headers.RetryAfter = "2";
                return Results.StatusCode(503);
            }
            var firstVisit = await PlayerFirstVisits.ShouldOffer(db,historyServer,identity,ct);
            return Results.Ok(new { firstVisit, request.VisitId });
        });
        var missions=app.MapGroup("/api/v1/missions").RequireRateLimiting("intake");
        missions.AddEndpointFilter((context,next)=>AuthorizeServer(context.HttpContext) is {} denial
            ? ValueTask.FromResult<object?>(denial):next(context));
        MissionRoutes.Map(missions,_=>server);
        var catalog=app.MapGroup("/api/v1/catalog").RequireRateLimiting("intake");
        catalog.AddEndpointFilter((context,next)=>AuthorizeServer(context.HttpContext) is {} denial
            ? ValueTask.FromResult<object?>(denial):next(context));
        CatalogRoutes.MapRead(catalog);
        CatalogRoutes.MapSessions(catalog,_=>server);
        var launchServer=WebMissionLaunch.Server(app.Configuration);
        var workerKey=app.Configuration["MissionLaunch:WorkerKey"];
        var gameServer = GameServer(app.Configuration);
        app.MapGet("/api/game/launch/{launchId:guid}/briefing",async (Guid launchId,HttpContext http,CancellationToken ct)=>{
            http.Response.Headers.CacheControl="private, no-store";
            if(AuthorizeGameControl(http) is {} denial) return denial;
            if(http.RequestServices.GetService<NpgsqlDataSource>() is not {} db) return Results.StatusCode(503);
            await using var cmd=db.CreateCommand("SELECT briefing_snapshot::text FROM gc.mission_launch_requests WHERE request_id=$1 AND server_id=$2 AND status IN ('running','completed')");
            cmd.Parameters.AddWithValue(launchId);cmd.Parameters.AddWithValue(gameServer);
            if(await cmd.ExecuteScalarAsync(ct) is not string json) return Results.NoContent();
            var snapshot=JsonNode.Parse(json)!;
            // Previously queued launches may still contain overrides for mission-owned markers.
            if(snapshot["factions"] is JsonArray factions)
                foreach(var faction in factions.OfType<JsonObject>())
                    if(faction["markerEdits"] is JsonArray edits) edits.Clear();
            return Results.Text(snapshot.ToJsonString(),"application/json");
        });
        app.MapPost("/api/game/chat", async (HttpContext http,GameChat chat,DiscordRoleGateway gateway)=>{
            if(AuthorizeGameControl(http) is {} denial) return denial;
            return await chat.Handle(http,gateway);
        });
        var localGame = gameServer == MissionLaunchQueue.LocalLobby;
        var managedGameLauncher = localGame || !string.IsNullOrEmpty(workerKey);
        var voting = app.MapGroup("/api/v1/catalog/voting").RequireRateLimiting("intake");
        voting.AddEndpointFilter((context, next) => AuthorizeGameControl(context.HttpContext) is {} denial
            ? ValueTask.FromResult<object?>(denial) : next(context));
        voting.MapGet("", async (HttpContext context, int? offset, CancellationToken ct) =>
        {
            if (gameServer == Guid.Empty) return Results.Json(new { error = "mission_launch_not_configured" }, statusCode: 503);
            if (offset is < 0 or > 100000) return Results.BadRequest();
            var snapshot = await context.RequestServices.GetRequiredService<GameMissionCatalog>()
                .Get(context.RequestServices.GetRequiredService<NpgsqlDataSource>(), null, ct);
            return Results.Ok(snapshot!.Candidates(offset ?? 0));
        });
        voting.MapPost("/launch", async (HttpContext context, MissionSelection.VoteWinner winner, CancellationToken ct) =>
        {
            if (gameServer == Guid.Empty) return Results.Json(new { error = "mission_launch_not_configured" }, statusCode: 503);
            try
            {
                var status = await MissionSelection.QueueVoteWinner(context.RequestServices.GetRequiredService<NpgsqlDataSource>(),
                    gameServer, winner, ct, managedLauncher: managedGameLauncher);
                return Results.Ok(new { version = 1, status, requestId = winner.RequestId });
            }
            catch (ArgumentException) { return Results.BadRequest(new { error = "invalid_vote_winner" }); }
            catch (InvalidOperationException) { return Results.Conflict(new { error = "launch_conflict" }); }
        });
        voting.MapGet("/launch/{requestId:guid}", async (HttpContext context, Guid requestId, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (gameServer == Guid.Empty) return Results.Json(new { error = "mission_launch_not_configured" }, statusCode: 503);
            var status = await MissionSelection.VoteStatus(context.RequestServices.GetRequiredService<NpgsqlDataSource>(), gameServer, requestId, ct);
            return status is null ? Results.NotFound() : Results.Ok(new { version = 1, status, requestId });
        });
        var selection = app.MapGroup("/api/v1/catalog/selection").RequireRateLimiting("intake");
        selection.AddEndpointFilter((context, next) => AuthorizeGameControl(context.HttpContext) is {} denial
            ? ValueTask.FromResult<object?>(denial) : next(context));
        selection.MapGet("/snapshot", async (HttpContext context, int? offset, string? revision, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            if (offset is < 0 || (offset > 0 && revision is null) ||
                (revision != null && !Guid.TryParseExact(revision, "N", out _))) return Results.BadRequest();
            var snapshot = await context.RequestServices.GetRequiredService<GameMissionCatalog>()
                .Get(context.RequestServices.GetRequiredService<NpgsqlDataSource>(), revision, ct);
            if (snapshot is null) return Results.Conflict(new { error = "snapshot_expired" });
            return snapshot.Pages.TryGetValue(offset ?? 0, out var page)
                ? Results.Bytes(page, "application/json") : Results.BadRequest();
        });
        selection.MapPost("/query", async (HttpContext context, MissionSelection.Query query, CancellationToken ct) =>
            Results.Ok(await MissionSelection.Browse(context.RequestServices.GetRequiredService<NpgsqlDataSource>(), query, ct)));
        selection.MapGet("/{id:guid}", async (HttpContext context, Guid id, CancellationToken ct) =>
            await MissionSelection.Detail(context.RequestServices.GetRequiredService<NpgsqlDataSource>(), id, ct) is { } detail
                ? Results.Ok(detail) : Results.NotFound());
        selection.MapPost("/launch", async (HttpContext context, MissionSelection.Launch request, CancellationToken ct) =>
        {
            if (gameServer == Guid.Empty) return Results.Json(new { error = "mission_launch_not_configured" }, statusCode: 503);
            try
            {
                return Results.Ok(await MissionSelection.Queue(context.RequestServices.GetRequiredService<NpgsqlDataSource>(),
                    gameServer, request, ct, managedLauncher: managedGameLauncher));
            }
            catch (ArgumentException) { return Results.BadRequest(new { error = "invalid_mission_launch" }); }
            catch (InvalidOperationException) { return Results.Conflict(new { error = "request_conflict" }); }
        });
        var workerDigest=string.IsNullOrEmpty(workerKey) ? expected : SHA256.HashData(Encoding.UTF8.GetBytes(workerKey));
        var worker=app.MapGroup("/api/v1/catalog/launch-worker").RequireRateLimiting("intake");
        worker.AddEndpointFilter((context,next)=>{
            if(launchServer==Guid.Empty || launchServer==MissionLaunchQueue.LocalLobby) return ValueTask.FromResult<object?>(Results.Json(new { error="launch_worker_not_configured" },statusCode:503));
            return AuthorizeKey(context.HttpContext,workerDigest) is {} denial ? ValueTask.FromResult<object?>(denial) : next(context);
        });
        worker.MapPost("/claim", async (HttpContext context, MissionLaunchQueue.Claim request, CancellationToken ct) =>
        {
            try
            {
                var assignment = await MissionLaunchQueue.Take(context.RequestServices.GetRequiredService<NpgsqlDataSource>(), launchServer, request, ct);
                return assignment is null ? Results.NoContent() : Results.Ok(assignment);
            }
            catch (InvalidOperationException) { return Results.Conflict(new { error = "launch_already_claimed" }); }
            catch (ArgumentException) { return Results.BadRequest(new { error = "invalid_claim" }); }
        });
        worker.MapPost("/{id:guid}/progress", async (HttpContext context, Guid id, MissionLaunchQueue.Progress progress, CancellationToken ct) =>
        {
            try
            {
                return await MissionLaunchQueue.Report(context.RequestServices.GetRequiredService<NpgsqlDataSource>(),launchServer,id,progress,ct)
                    ? Results.NoContent() : Results.Conflict();
            }
            catch(ArgumentException) { return Results.BadRequest(); }
        });
        worker.MapPost("/{id:guid}/result", async (HttpContext context, Guid id, MissionLaunchQueue.Completion result, CancellationToken ct) =>
        {
            try
            {
                return await MissionLaunchQueue.Finish(context.RequestServices.GetRequiredService<NpgsqlDataSource>(), launchServer, id, result, ct)
                    ? Results.Ok(new { status = result.Status }) : Results.Conflict(new { error = "claim_or_outcome_conflict" });
            }
            catch (ArgumentException) { return Results.BadRequest(new { error = "invalid_outcome" }); }
        });
        // Proof APIs use the same server-scoped machine credential, not blanket member access.
        app.MapGet("/api/v1/recordings/{recording:guid}", async (HttpContext context, Guid recording) =>
        {
            if (AuthorizeServer(context) is { } denial) return denial;
            var database = context.RequestServices.GetService<NpgsqlDataSource>();
            if (database is null) return Results.StatusCode(503);
            context.Response.Headers.CacheControl = "no-store";
            var summary = await Recordings.Summary(database, server, recording, context.RequestAborted);
            return summary is null ? Results.NotFound() : Results.Ok(summary);
        }).RequireRateLimiting("intake");
        app.MapGet("/api/v1/recordings/{recording:guid}/records", async (HttpContext context, Guid recording,
            double fromMs, double untilMs, int? afterSequence, int? limit) =>
        {
            if (AuthorizeServer(context) is { } denial) return denial;
            var database = context.RequestServices.GetService<NpgsqlDataSource>();
            if (database is null) return Results.StatusCode(503);
            context.Response.Headers.CacheControl = "no-store";
            try
            {
                return Results.Ok(await Recordings.Range(database, archive!, server, recording, fromMs, untilMs,
                    afterSequence ?? 0, limit ?? 250, context.RequestAborted));
            }
            catch (ArgumentException) { return Results.BadRequest(new { error = "invalid_range" }); }
            catch (InvalidDataException) { return Results.Json(new { error = "archive_integrity" }, statusCode: 503); }
            catch (IOException) { return Results.Json(new { error = "archive_unavailable" }, statusCode: 503); }
            catch (UnauthorizedAccessException) { return Results.Json(new { error = "archive_unavailable" }, statusCode: 503); }
        }).RequireRateLimiting("intake");
    }
}
