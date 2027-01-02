using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Reflection;
using System.Security;
using System.Security.Claims;
using System.Text.Encodings.Web;
using GC.Infrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Npgsql;

namespace GC.Web;

internal static class Diagnostics
{
    internal const string View = "diagnostics-view";
    internal const string Operate = "diagnostics-operate";
    private static readonly object RequestLock = new();
    private static DateTimeOffset nextRequest;
    private const string OperatorPrefix = "Operator requested release check: ";

    internal static void Map(WebApplication app)
    {
        app.MapGet("/diagnostics", Page).WithMetadata(new Identity.ProtectedPage()).RequireAuthorization(View);
        app.MapPost("/diagnostics/check-release", CheckRelease).RequireAuthorization(Operate);
    }

    private static string Encode(string? value) => HtmlEncoder.Default.Encode(value ?? "");

    private static async Task<IResult> Page(HttpContext http, IAuthorizationService authorization, IAntiforgery csrf)
    {
        var database = http.RequestServices.GetService<NpgsqlDataSource>();
        var readiness = "Unavailable";
        var heartbeat = "Unavailable";
        if (database is not null)
        {
            try
            {
                readiness = await Database.IsReady(database, http.RequestAborted) ? "Ready" : "Schema mismatch";
                await using var query = database.CreateCommand("SELECT last_seen_at FROM gc.worker_heartbeat WHERE name = 'scheduler'");
                heartbeat = await query.ExecuteScalarAsync(http.RequestAborted) is DateTime seen
                    ? seen.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture)
                    : "No heartbeat recorded";
            }
            catch (Exception error) when (error is NpgsqlException or TimeoutException) { }
        }
        var version = typeof(Diagnostics).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "Unknown";
        var source = Environment.GetEnvironmentVariable("GC_IIS_UPDATE_EVENT");
        var action = "";
        if (OperatingSystem.IsWindows() && !string.IsNullOrEmpty(source) &&
            (await authorization.AuthorizeAsync(http.User, null, Operate)).Succeeded)
        {
            var tokens = csrf.GetAndStoreTokens(http);
            action = $"""
                <form method="post" action="/diagnostics/check-release">
                  <input type="hidden" name="{Encode(tokens.FormFieldName)}" value="{Encode(tokens.RequestToken)}">
                  <button class="btn" type="submit">Refresh from GitHub</button>
                </form>
                """;
        }
        return Results.Content($"""
            <!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Diagnostics · Global Conflicts</title><link rel="stylesheet" href="/styles.css"><link rel="stylesheet" href="/site.css"><link rel="stylesheet" href="/navigation.css"><link rel="stylesheet" href="/diagnostics.css">
            <body class="field"><header class="quiet-header"></header><script src="/navigation.js"></script>
            <main class="site-page diagnostics"><h1>Diagnostics</h1>
            <dl><div><dt>Website version</dt><dd>{Encode(version)}</dd></div><div><dt>Database</dt><dd>{readiness}</dd></div>
            <div><dt>Last worker heartbeat</dt><dd>{heartbeat}</dd></div></dl>
            <section><header><h2>Recent activity</h2>{action}</header>{History(source)}</section></main></body></html>
            """, "text/html; charset=utf-8");
    }

    internal static async Task<IResult> OperationReport(HttpContext http, IConfiguration config, PatreonCampaignTotals totals, AccountRoles roles)
    {
        http.Response.Headers.CacheControl = "no-store";
        var ct = http.RequestAborted;
        var db = http.RequestServices.GetService<NpgsqlDataSource>();
        var database = "not_configured";
        DateTime? workerLastSeen = null;
        System.Text.Json.JsonElement? workshopPublisher = null;
        bool? workshopBusy = null;
        var roleStorageReady = false;
        var firstVisitHistoryReady = false;
        if (db is not null)
        {
            try
            {
                database = await Database.IsReady(db, ct) ? "ready" : "schema_mismatch";
                await using var beat = db.CreateCommand("SELECT last_seen_at FROM gc.worker_heartbeat WHERE name='scheduler'");
                workerLastSeen = await beat.ExecuteScalarAsync(ct) as DateTime?;
                await using var busy = db.CreateCommand("""
                    SELECT EXISTS(SELECT singleton FROM gc.workshop_dispatch)
                        OR EXISTS(SELECT FROM gc.workshop_runs WHERE state IN ('requested','running'))
                        OR EXISTS(SELECT FROM gc.workshop_releases WHERE state IN ('queued','packing','uploading'))
                    """);
                workshopBusy = (bool?)await busy.ExecuteScalarAsync(ct);
                // Only publisher steps, never account details, command lines or raw process output.
                await using var publisher = db.CreateCommand("""
                    SELECT json_build_object(
                      'server_stopped',(SELECT process_started_at IS NULL FROM gc.game_host_status
                         WHERE checked_at>now()-interval '90 seconds'),
                      'legacyStorageRemoved',to_regclass('gc.manual_packages') IS NULL AND
                         to_regclass('gc.manual_channel') IS NULL AND to_regclass('gc.manual_chunks') IS NULL AND
                         to_regclass('gc.server_addon_state') IS NULL,
                      'run',(SELECT row_to_json(r) FROM (
                          SELECT state,detail,created_at,updated_at,publish,test_packages FROM gc.workshop_runs
                          ORDER BY created_at DESC LIMIT 1) r),
                      'recentUploads',(SELECT json_agg(a ORDER BY a.updated_at DESC) FROM (
                          SELECT mod,state,updated_at,upload_attempt,target_version,stop_requested,upload_evidence,processing_until,recovery_mode,
                            replace(build_directory::text,'-','') AS build_directory
                          FROM gc.workshop_releases
                          WHERE upload_attempt>0 AND updated_at>now()-interval '48 hours'
                            AND state IN ('verify','failed','published')
                          ORDER BY updated_at DESC LIMIT 15
                        ) a),
                      'mods',(SELECT json_agg(j) FROM (
                          SELECT DISTINCT ON (mod) mod,state,detail,updated_at,version,upload_attempt,upload_phase,upload_evidence,retry_at,
                             stop_requested,target_version,processing_until,recovery_mode,attempt_deadline,
                             replace(build_directory::text,'-','') AS build_directory FROM gc.workshop_releases ORDER BY mod,created_at DESC
                        ) j))::text
                    """);
                if(await publisher.ExecuteScalarAsync(ct) is string snapshot)
                    workshopPublisher = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(snapshot);
                await using var grants = db.CreateCommand("""
                    SELECT has_table_privilege('gc.external_identities','SELECT')
                       AND has_table_privilege('gc.account_preferences','SELECT')
                       AND has_column_privilege('gc.account_preferences','discord_nickname','UPDATE')
                       AND has_column_privilege('gc.account_preferences','discord_account_name','UPDATE')
                       AND has_table_privilege('gc.discord_member_roles','SELECT')
                       AND has_table_privilege('gc.discord_member_roles','INSERT')
                       AND has_table_privilege('gc.discord_member_roles','UPDATE')
                    """);
                roleStorageReady = await grants.ExecuteScalarAsync(ct) is true;
                if (await PlayerFirstVisits.ResolveServer(db,config["Ingest:ServerId"],ct) is Guid historyServer)
                {
                    // Exercise the same read with a non-player ID, without exposing any history.
                    await PlayerFirstVisits.ShouldOffer(db,historyServer,Guid.Empty,ct);
                    firstVisitHistoryReady = true;
                }
            }
            catch (PostgresException e) { database = "postgres_" + e.SqlState; }
            catch (Exception e) when (e is NpgsqlException or TimeoutException)
            {
                database = e.GetBaseException() is System.Net.Sockets.SocketException socket
                    ? socket.SocketErrorCode.ToString() : e.GetBaseException().GetType().Name;
            }
        }
        var source = Environment.GetEnvironmentVariable("GC_IIS_UPDATE_EVENT");
        List<Activity> events = [];
        var eventLog = "not_configured";
        if (OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(source) && !source.Contains('\''))
        {
            try { events = RecentEvents(source); eventLog = "ok"; }
            catch (Exception e) when (e is EventLogException or UnauthorizedAccessException or SecurityException) { eventLog = e.GetType().Name; }
        }
        var campaignId = config["Patreon:CampaignId"];
        var campaign = await totals.Read(campaignId, ct);
        var gateway = http.RequestServices.GetRequiredService<DiscordRoleGateway>();
        return Results.Ok(new {
            version = typeof(Diagnostics).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            database, workerLastSeen, workshopBusy, workshopPublisher,
            addonReadback=http.RequestServices.GetService<ServerModCatalog>() is {} catalog ? WorkshopMod.All.ToDictionary(m=>m.Key,m=>catalog.InspectAddon(m.Id)) : null,
            standardAddonFolder=http.RequestServices.GetService<ServerModCatalog>()?.UsesStandardAddonFolder, eventLog,
            fullCheckoutUpdates = Environment.GetEnvironmentVariable("GC_FULL_CHECKOUT_UPDATES") == "1",
            memberRole = await roles.CheckMemberRole(ct), roleStorageReady, firstVisitHistoryReady,
            gamePresence = new { status=gateway.PublishedPresence?.Status.ToString(), activity=gateway.PublishedPresence?.Text },
            linkedRoleEvents = new { gateway.Connected, gateway.Changes.WaitingPlayers },
            newGuyColor = (await roles.Lobby(ct)).NewGuyColor?.ToString("X6"),
            playtimeRoles = http.RequestServices.GetRequiredService<PlaytimeRoles>().Latest,
            events = events.Select(e => new { e.TimeUtc, e.Id, description = e.Description.Split(" by GC account ")[0] }),
            patreon = new { campaignId = PatreonClient.ValidId(campaignId) ? campaignId : null, lookup = campaign.Lookup,
                campaign.CheckedAt, campaign.EarningsCents, campaign.PaidMembers }
        });
    }

    private static string History(string? source)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(source)) return "<p>IIS deployment history is unavailable on this host.</p>";
        if (source.Contains('\'')) return "<p>Deployment event source unavailable.</p>";
        try
        {
            var events = RecentEvents(source);
            if (events.Count == 0) return "<p>No deployment events recorded.</p>";
            var rows = events.Select(e => $"<tr><td>{Encode(e.TimeUtc)}</td><td>{Encode(e.Description)}</td></tr>");
            return "<table><thead><tr><th>Time (UTC)</th><th>Event</th></tr></thead><tbody>" + string.Concat(rows) + "</tbody></table>";
        }
        catch (Exception error) when (error is EventLogException or UnauthorizedAccessException or SecurityException)
        { return "<p>Deployment history could not be read.</p>"; }
    }

    internal sealed record Activity(string? TimeUtc, int Id, string Description);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static List<Activity> RecentEvents(string source)
    {
        var rows = new List<Activity>();
        var query = new EventLogQuery("Application", PathType.LogName,
            $"*[System[Provider[@Name='{source}'] and EventID >= 100 and EventID <= 114]]") { ReverseDirection = true };
        using var reader = new EventLogReader(query);
        while (rows.Count < 30)
        {
            using var record = reader.ReadEvent();
            if (record is null) break;
            var value = record.Properties.FirstOrDefault()?.Value as string ?? "";
            rows.Add(new(record.TimeCreated?.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                record.Id, Describe(record.Id, value)));
        }
        return rows;
    }

    internal static string Describe(int id, string value)
    {
        var revision = value.Length == 40 && value.All(char.IsAsciiHexDigit) ? $" · {value[..8]}" : "";
        return id switch
        {
            100 when value == "Website started" => "Website started",
            100 when value == "GitHub published a website release" => "GitHub notified the website",
            100 or 110 when value.StartsWith(OperatorPrefix, StringComparison.Ordinal) &&
                Guid.TryParseExact(value[OperatorPrefix.Length..], "D", out var actor) => $"Update check requested by GC account {actor:D}",
            101 when value == "Package checksum mismatch." => "Release checksum verification failed",
            101 when value == "Managed PostgreSQL recovery failed before switching the website." ||
                     value == "Managed PostgreSQL recovery timed out before switching the website." => value,
            101 when value == "Website readiness check failed. Restored the previous IIS path." => "Release failed readiness; previous version restored",
            101 => "Update failed",
            110 => "Website update requested",
            111 => "Website restart requested",
            113 when System.Text.RegularExpressions.Regex.IsMatch(value, @"^Capture snapshot verified\. Reconciled \d+ backed-up profile payloads\.$") => value,
            113 => "Capture snapshot verified",
            114 => "Capture backup or profile reconciliation failed",
            112 => "Full checkout launch completed" + revision,
            102 => "Updater started",
            103 => "Switching website release" + revision,
            104 => "Release passed readiness" + revision,
            105 => "Readiness failed; previous release restored" + revision,
            106 => "Website already current" + revision,
            107 when value == "Database request failed" => "Website request failed during database access",
            107 when value == "Request timed out" => "Website request timed out",
            107 => "Website request failed",
            108 => "Skipped previously rejected release" + revision,
            109 => "Waiting for the published package" + revision,
            _ => "Deployment notification"
        };
    }

    internal static void RecordFailure(Exception exception)
    {
        var source = Environment.GetEnvironmentVariable("GC_IIS_UPDATE_EVENT");
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(source)) return;
        var category = exception switch
        {
            NpgsqlException => "Database request failed",
            TimeoutException => "Request timed out",
            _ => "Request failed"
        };
        try { EventLog.WriteEntry(source, category, EventLogEntryType.Warning, 107); }
        catch (Exception error) when (error is SecurityException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private static async Task<IResult> CheckRelease(HttpContext http, IAntiforgery csrf)
    {
        try { await csrf.ValidateRequestAsync(http); }
        catch (AntiforgeryValidationException) { return Results.BadRequest(); }
        if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var actor)) return Results.Forbid();
        var source = Environment.GetEnvironmentVariable("GC_IIS_UPDATE_EVENT");
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(source)) return Results.StatusCode(503);
        lock (RequestLock)
        {
            if (DateTimeOffset.UtcNow < nextRequest) return Results.Text("An update check was requested recently. Try again in a minute.", statusCode: 429);
            // Existing IIS installations listen for event 100 until their installer is updated.
            var eventId = Environment.GetEnvironmentVariable("GC_MANUAL_UPDATE_EVENT") == "110" ? 110 : 100;
            EventLog.WriteEntry(source, OperatorPrefix + actor.ToString("D"), EventLogEntryType.Information, eventId);
            nextRequest = DateTimeOffset.UtcNow.AddMinutes(1);
        }
        await AdminActionFeed.Record(http,"Requested release check","Website");
        return Results.Redirect("/diagnostics");
    }
}
