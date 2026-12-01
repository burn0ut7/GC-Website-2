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
            $"*[System[Provider[@Name='{source}'] and EventID >= 100 and EventID <= 110]]") { ReverseDirection = true };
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
            101 when value == "Website readiness check failed. Restored the previous IIS path." => "Release failed readiness; previous version restored",
            101 => "Update failed",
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
        return Results.Redirect("/diagnostics");
    }
}
