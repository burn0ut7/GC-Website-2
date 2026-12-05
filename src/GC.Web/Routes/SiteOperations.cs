using System.Diagnostics;
using System.Text.Json;
using GC.Infrastructure;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace GC.Web;

internal static class SiteOperations
{
    private const string Scheme = "github-operations";
    private const string Audience = "https://new.globalconflicts.net/api/operations";
    private const string Workflow = "burn0ut7/GC-Website-2/.github/workflows/site-operations.yml@refs/heads/main";

    internal static void Configure(WebApplicationBuilder builder)
    {
        builder.Services.AddAuthentication().AddJwtBearer(Scheme, options =>
        {
            options.Authority = "https://token.actions.githubusercontent.com";
            options.Audience = Audience;
            options.MapInboundClaims = false;
            options.TokenValidationParameters.ValidAlgorithms = [SecurityAlgorithms.RsaSha256];
            options.TokenValidationParameters.ClockSkew = TimeSpan.FromSeconds(30);
        });
        builder.Services.AddAuthorizationBuilder().AddPolicy(Scheme, policy => policy
            .AddAuthenticationSchemes(Scheme).RequireAuthenticatedUser()
            .RequireClaim("repository_id", "1442766150").RequireClaim("ref", "refs/heads/main")
            .RequireClaim("workflow_ref", Workflow).RequireClaim("event_name", "workflow_dispatch"));
    }

    internal static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/operations").RequireAuthorization(Scheme);
        group.MapGet("/diagnostics", Diagnostics.OperationReport);
        group.MapGet("/diagnostics/admin-audit", CheckAdminAudit);
        group.MapGet("/diagnostics/aar-replay", CheckAarReplay);
        group.MapGet("/diagnostics/playback/{server:guid}/{recording:guid}", CheckPlayback);
        group.MapGet("/diagnostics/playback/{server:guid}/{recording:guid}/voice", CheckPlaybackVoice);
        group.MapGet("/diagnostics/session/{server:guid}/{mission:guid}", CheckSession);
        group.MapGet("/admin-action-channel/{receipt:guid}", async (Guid receipt,NpgsqlDataSource db,CancellationToken ct) =>
        {
            await using var query=db.CreateCommand("""
                SELECT message_id,feed_visible,(SELECT max(occurred_at) FROM gc.admin_action_posts
                    WHERE origin='Game' AND feed_visible AND message_id IS NOT NULL)
                FROM gc.admin_action_posts WHERE id=$1
                """);
            query.Parameters.AddWithValue(receipt);
            await using var row=await query.ExecuteReaderAsync(ct);
            if (!await row.ReadAsync(ct)) return Results.NotFound();
            return Results.Ok(new {message=row.IsDBNull(0)?null:row.GetString(0),visible=row.GetBoolean(1),latestPostedGameAction=row.IsDBNull(2)?(DateTime?)null:row.GetDateTime(2)});
        });
        group.MapPost("/admin-action-channel", AdminActionFeed.Provision);
        group.MapPost("/update", (Delegate)((HttpContext http) => Signal(http,110)));
        group.MapPost("/restart", (Delegate)((HttpContext http) => Signal(http,111)));
        group.MapPost("/refresh-missions", async (HttpContext http, NpgsqlDataSource db, CancellationToken ct) =>
        {
            await using var notify = db.CreateCommand("NOTIFY gc_refresh_missions");
            await notify.ExecuteNonQueryAsync(ct);
            await AdminActionFeed.Record(http,"Requested catalog refresh","Mission catalog");
            return Results.Accepted();
        });
    }

    private static async Task<IResult> CheckAarReplay(NpgsqlDataSource db,IConfiguration config,CancellationToken ct)
    {
        if(AarReplayRenderer.EncoderBrowser(config)==null)return Results.Ok(new {error="Missing encoder browser"});
        await using var query=db.CreateCommand("""
            SELECT server_id,recording_id,revision FROM gc.telemetry_batches
            WHERE record_count>0 AND until_ms>from_ms ORDER BY revision,record_count LIMIT 1
            """);
        await using var row=await query.ExecuteReaderAsync(ct);
        if(!await row.ReadAsync(ct))return Results.Ok(new {error="No recording samples available"});
        var server=row.GetGuid(0);var recording=row.GetGuid(1);var revision=row.GetInt32(2);
        await row.CloseAsync();
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(85));
            var video=await AarReplayRenderer.Render(db,config,server,recording,timeout.Token,revision);
            return Results.Ok(new {sampledBatches=1,videoBytes=video.Length});
        }
        catch(Exception e) when(!ct.IsCancellationRequested)
        { return Results.Ok(new {error=e.GetType().Name,detail=e.Message}); }
    }

    private static async Task<IResult> CheckAdminAudit(NpgsqlDataSource db,CancellationToken ct)
    {
        // Operational counts only. Player names, identities, audit details and moderation reasons stay private.
        await using var query=db.CreateCommand("""
            SELECT now(),(SELECT last_seen_at FROM gc.worker_heartbeat WHERE name='scheduler'),
                (SELECT max(received_at) FROM gc.ingest_receipts WHERE stream='session'),
                (SELECT max(processed_at) FROM gc.ingest_receipts WHERE stream='session' AND status='projected'),
                (SELECT count(*) FROM gc.ingest_receipts WHERE stream='session' AND status IN ('failed','rejected')
                    AND received_at>now()-interval '1 day'),
                (SELECT count(*) FROM gc.delivery_failures WHERE stream='session'),
                (SELECT max(occurred_at) FROM gc.admin_action_posts WHERE origin='Game'),
                (SELECT max(occurred_at) FROM gc.admin_action_posts WHERE origin='Game' AND message_id IS NOT NULL);
            SELECT CASE WHEN action IN ('auto-admin','linked-auto-admin','admin-login','admin-tools','session-log','game-master',
                         'gm-take-control','heal','teleport','teleport-result','teleport-group','teleport-group-result',
                         'gear-spawn','vehicle-spawn','gm-spawn','gm-move','gm-repair','gm-resupply')
                        THEN action WHEN action LIKE 'gm-%' THEN 'gm-actions' ELSE 'other' END,
                count(*),count(*) FILTER(WHERE feed_visible),count(*) FILTER(WHERE message_id IS NOT NULL),
                max(occurred_at),count(*) FILTER(WHERE action IN ('auto-admin','linked-auto-admin') AND outcome='accepted')
            FROM gc.admin_action_posts WHERE origin='Game' AND occurred_at>now()-interval '1 day'
            GROUP BY 1 ORDER BY 1
            """);
        await using var rows=await query.ExecuteReaderAsync(ct);
        await rows.ReadAsync(ct);
        DateTime? Time(int index) => rows.IsDBNull(index)?null:rows.GetDateTime(index);
        var pipeline=new {checkedAt=Time(0),workerHeartbeat=Time(1),lastSessionReceived=Time(2),lastSessionProjected=Time(3),
            failedBatchesLastDay=rows.GetInt64(4),sessionDeliveryFailures=rows.GetInt64(5),
            lastGameAudit=Time(6),lastPostedGameAction=Time(7)};
        var actions=new List<object>();
        await rows.NextResultAsync(ct);
        while(await rows.ReadAsync(ct)) actions.Add(new {action=rows.GetString(0),recorded=rows.GetInt64(1),
            eligibleForDiscord=rows.GetInt64(2),posted=rows.GetInt64(3),lastSeen=Time(4),confirmedLegacyGrants=rows.GetInt64(5)});
        return Results.Ok(new {pipeline,actions});
    }

    private static async Task<IResult> CheckSession(Guid server, Guid mission, NpgsqlDataSource db, CancellationToken ct)
    {
        var summary = await Missions.Summary(db, server, mission, ct);
        if (summary is null) return Results.NotFound();
        var session = JsonSerializer.SerializeToElement(summary);
        await using var query = db.CreateCommand("""
            SELECT 'intake', status, coalesce(error_code,''), count(*) FROM gc.ingest_receipts
              WHERE server_id=$1 AND stream='telemetry' GROUP BY status,error_code
            UNION ALL
            SELECT 'outbox', 'failed', error_code, count(*) FROM gc.delivery_failures
              WHERE server_id=$1 AND stream='telemetry' GROUP BY error_code;
            """);
        query.Parameters.AddWithValue(server);
        await using var reader = await query.ExecuteReaderAsync(ct);
        var serverTelemetry = new List<object>();
        while (await reader.ReadAsync(ct))
            serverTelemetry.Add(new { stage=reader.GetString(0), status=reader.GetString(1), error=reader.GetString(2), batches=reader.GetInt64(3) });
        var recordingFailures = new List<object>();
        await reader.CloseAsync();
        await using var failures=db.CreateCommand("""
            SELECT t.recording_id, f.error_code, count(*), min(f.filename)
            FROM (SELECT DISTINCT recording_id FROM gc.telemetry_batches WHERE server_id=$1 AND mission_id=$2) t
            JOIN gc.delivery_failures f ON f.server_id=$1 AND f.stream='telemetry'
                AND f.filename ~ ('^'||t.recording_id::text||'-telemetry-[0-9]+[.](json|l2t)$')
            GROUP BY t.recording_id,f.error_code ORDER BY t.recording_id,f.error_code
            """);
        failures.Parameters.AddWithValue(server);
        failures.Parameters.AddWithValue(mission);
        await using var rows=await failures.ExecuteReaderAsync(ct);
        while(await rows.ReadAsync(ct))
            recordingFailures.Add(new {recording=rows.GetGuid(0),error=rows.GetString(1),
                batches=rows.GetInt64(2),example=rows.GetString(3)});
        var history = session.GetProperty("streams").GetProperty("history");
        var phases = new List<string>();
        if (history.TryGetProperty("metadata", out var metadata) && metadata.TryGetProperty("phases", out var entries) &&
            entries.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in entries.EnumerateArray())
                if (entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("phase", out var phase) &&
                    phase.ValueKind == JsonValueKind.String && phase.GetString() is { } name)
                    phases.Add(name);
        }
        return Results.Ok(new { server, mission, phases, recordings=session.GetProperty("recordingIds"),
            sessionReceipts=session.GetProperty("receipts"), recordingFailures, serverTelemetry });
    }

    private static async Task<IResult> CheckPlayback(Guid server, Guid recording, NpgsqlDataSource db,
        IConfiguration configuration, IWebHostEnvironment environment, AccountRoles roles, CancellationToken ct)
    {
        var summary = await Recordings.Summary(db, server, recording, ct);
        if (summary is null) return Results.NotFound();
        var info = JsonSerializer.SerializeToElement(summary);
        var archive = configuration["Ingest:ArchivePath"];
        if (string.IsNullOrWhiteSpace(archive) || !Path.IsPathFullyQualified(archive))
            return Results.Problem("Recording archive is unconfigured.", statusCode: 503);
        PrivatePath.EnsureOutsideWebRoot(archive, environment.WebRootPath);
        var sampledRecords = 0;
        if (info.GetProperty("fromMs").ValueKind == JsonValueKind.Number)
        {
            var start = info.GetProperty("fromMs").GetDouble();
            var end = Math.Min(start + 10000, info.GetProperty("untilMs").GetDouble());
            var cursor = 0;
            for (var page = 0; page < 2; page++)
            {
                var sample = await Recordings.Range(db, archive, server, recording, start, end, cursor, 500, ct);
                var window = JsonSerializer.SerializeToElement(sample);
                sampledRecords += window.GetProperty("records").GetArrayLength();
                if (window.GetProperty("nextAfterSequence").ValueKind == JsonValueKind.Null) break;
                cursor = window.GetProperty("nextAfterSequence").GetInt32();
            }
        }
        return Results.Ok(new { status = info.GetProperty("status"), closed = info.GetProperty("closed"),
            recordCount = info.GetProperty("recordCount"), durationMs = info.GetProperty("durationMs"), sampledRecords,
            memberRole = await roles.CheckMemberRole(ct) });
    }

    private static async Task<IResult> CheckPlaybackVoice(Guid server, Guid recording, NpgsqlDataSource db,
        IConfiguration configuration, IWebHostEnvironment environment, CancellationToken ct)
    {
        var archive = configuration["Ingest:ArchivePath"];
        if (string.IsNullOrWhiteSpace(archive) || !Path.IsPathFullyQualified(archive))
            return Results.Problem("Recording archive is unconfigured.", statusCode: 503);
        PrivatePath.EnsureOutsideWebRoot(archive, environment.WebRootPath);
        var report = await RecordingVoiceActivity.Read(db, archive, server, recording, ct);
        return report is null ? Results.NotFound() : Results.Ok(report);
    }

    private static async Task<IResult> Signal(HttpContext http,int eventId)
    {
        var source = Environment.GetEnvironmentVariable("GC_IIS_UPDATE_EVENT");
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(source)
            || Environment.GetEnvironmentVariable("GC_MANUAL_UPDATE_EVENT") != "110"
            || (eventId == 111 && Environment.GetEnvironmentVariable("GC_RESTART_EVENT") != "111"))
            return Results.StatusCode(503);
        EventLog.WriteEntry(source, "GitHub operator requested website maintenance", EventLogEntryType.Information, eventId);
        await AdminActionFeed.Record(http,eventId==110 ? "Requested website update" : "Requested website restart","Website");
        return Results.Accepted();
    }
}
