using System.Net;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace GC.Web;

internal static class CommunityEvents
{
    internal sealed record Entry(string Title, string Kind, DateTimeOffset StartsAt, DateTimeOffset EndsAt, int Revision);

    public static void Map(WebApplication app)
    {
        string Page(string name) => Path.Combine(AppContext.BaseDirectory, "Pages", name);
        app.MapGet("/events", () => Results.File(Page("events.html"), "text/html"));
        app.MapGet("/events/{id:guid}", async (Guid id, HttpContext http, [FromServices] NpgsqlDataSource db, IAuthorizationService auth, CancellationToken ct) =>
        {
            await using var cmd = db.CreateCommand("SELECT title, kind, starts_at, ends_at FROM gc.community_events WHERE id=$1");
            cmd.Parameters.AddWithValue(id);
            await using var rows = await cmd.ExecuteReaderAsync(ct);
            if (!await rows.ReadAsync(ct)) return Results.NotFound();
            var title = WebUtility.HtmlEncode(rows.GetString(0));
            var kind = WebUtility.HtmlEncode(rows.GetString(1));
            var start = rows.GetDateTime(2);
            var end = rows.GetDateTime(3);
            await rows.CloseAsync();
            var canManage = (await auth.AuthorizeAsync(http.User, http, EventManagementRequirement.Policy)).Succeeded;
            http.Response.Headers.CacheControl = "private, no-store";
            var endFormat = start.Date == end.Date ? "HH:mm" : "ddd, dd MMM yyyy HH:mm";
            var schedule = $"{start:ddd, dd MMM yyyy HH:mm} – {end.ToString(endFormat)} UTC";
            var edit = canManage ? $"<a class=\"btn\" href=\"/events?edit={id}\">Edit event</a>" : "";
            var template = await File.ReadAllTextAsync(Page("event.html"), ct);
            var html = System.Text.RegularExpressions.Regex.Replace(template, @"\{\{(title|kind|schedule|edit)\}\}", match =>
                match.Groups[1].Value switch { "title" => title, "kind" => kind, "schedule" => schedule, _ => edit });
            return Results.Content(html, "text/html");
        });
        app.MapGet("/api/events", async (HttpContext http, [FromServices] NpgsqlDataSource db, IAuthorizationService auth, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var canManage = (await auth.AuthorizeAsync(http.User, http, EventManagementRequirement.Policy)).Succeeded;
            await using var cmd = db.CreateCommand("""
                SELECT id,title,kind,starts_at,ends_at,revision FROM gc.community_events
                ORDER BY starts_at,id
                """);
            var events = new List<object>();
            await using var rows = await cmd.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct))
                events.Add(new { id = rows.GetGuid(0), title = rows.GetString(1), kind = rows.GetString(2),
                    startsAt = rows.GetDateTime(3), endsAt = rows.GetDateTime(4), revision = rows.GetInt32(5) });
            return Results.Ok(new { events, canManage });
        });

        var manage = app.MapGroup("/api/events").RequireAuthorization(EventManagementRequirement.Policy);
        manage.AddEndpointFilter(async (context, next) =>
        {
            var csrf = context.HttpContext.RequestServices.GetRequiredService<IAntiforgery>();
            try { await csrf.ValidateRequestAsync(context.HttpContext); }
            catch (AntiforgeryValidationException) { return Results.BadRequest(new { error = "Refresh the page and try again." }); }
            return await next(context);
        });
        manage.MapPost("", (Entry entry, [FromServices] NpgsqlDataSource db, CancellationToken ct) => Save(null, entry, db, ct));
        manage.MapPut("/{id:guid}", (Guid id, Entry entry, [FromServices] NpgsqlDataSource db, CancellationToken ct) => Save(id, entry, db, ct));
        manage.MapDelete("/{id:guid}", async (Guid id, int revision, [FromServices] NpgsqlDataSource db, CancellationToken ct) =>
        {
            await using var cmd = db.CreateCommand("DELETE FROM gc.community_events WHERE id=$1 AND revision=$2");
            cmd.Parameters.AddWithValue(id);
            cmd.Parameters.AddWithValue(revision);
            return await cmd.ExecuteNonQueryAsync(ct) == 1 ? Results.NoContent() : Conflict();
        });
    }

    private static IResult Conflict() => Results.Conflict(new { error = "This event changed. Refresh the schedule before editing again." });

    private static async Task<IResult> Save(Guid? id, Entry entry, NpgsqlDataSource db, CancellationToken ct)
    {
        var title = entry.Title?.Trim();
        var kind = entry.Kind?.Trim();
        if (title is not { Length: > 0 and <= 120 } || kind is not { Length: > 0 and <= 48 } ||
            entry.StartsAt == default || entry.EndsAt <= entry.StartsAt)
            return Results.BadRequest(new { error = "Enter a title, type and an end time after the start." });
        await using var cmd = db.CreateCommand(id.HasValue ? """
            UPDATE gc.community_events SET title=$2,kind=$3,starts_at=$4,ends_at=$5,revision=revision+1
            WHERE id=$1 AND revision=$6
            """ : "INSERT INTO gc.community_events (id,title,kind,starts_at,ends_at) VALUES ($1,$2,$3,$4,$5)");
        cmd.Parameters.AddWithValue(id ?? Guid.NewGuid());
        cmd.Parameters.AddWithValue(title);
        cmd.Parameters.AddWithValue(kind);
        cmd.Parameters.AddWithValue(entry.StartsAt.UtcDateTime);
        cmd.Parameters.AddWithValue(entry.EndsAt.UtcDateTime);
        if (id.HasValue) cmd.Parameters.AddWithValue(entry.Revision);
        return await cmd.ExecuteNonQueryAsync(ct) == 1 ? Results.NoContent() : Conflict();
    }
}
