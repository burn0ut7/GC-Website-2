using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace GC.Web;

internal static class CommunityEvents
{
    internal sealed record Entry(string Title, string Kind, DateTimeOffset StartsAt, DateTimeOffset EndsAt, int Revision, string? Description = null, string[]? ReservedSlots = null, EventRosters.Settings? SlotSettings = null,EventPhotos.Input[]? Photos = null);

    public static void Map(WebApplication app)
    {
        EventRosters.Map(app);
        EventBriefings.Map(app);
        EventPhotos.Map(app);
        string Page(string name) => Path.Combine(AppContext.BaseDirectory, "Pages", name);
        var template = File.ReadAllText(Page("event.html"));
        var editor = File.ReadAllText(Page("event-editor.html"));
        var clock = File.ReadAllText(Page("event-clock.html"));
        var schedulePage = File.ReadAllText(Page("events.html")).Replace("{{editor}}", editor).Replace("{{clock}}", clock);
        app.MapGet("/events", (HttpRequest request) => Guid.TryParse(request.Query["edit"], out var id)
            ? Results.Redirect($"/events/{id}#edit")
            : Results.Content(schedulePage, "text/html"));
        app.MapGet("/events/{id:guid}", async (Guid id, HttpContext http, [FromServices] NpgsqlDataSource db, IAuthorizationService auth, CancellationToken ct) =>
        {
            await using var cmd = db.CreateCommand($"SELECT title, kind, starts_at, ends_at, revision, description, reserved_slots, roster_mission, roster_title, slot_gate, unlock_at, {EventPhotos.References} FROM gc.community_events e WHERE id=$1");
            cmd.Parameters.AddWithValue(id);
            await using var rows = await cmd.ExecuteReaderAsync(ct);
            if (!await rows.ReadAsync(ct)) return Results.NotFound();
            var title = WebUtility.HtmlEncode(rows.GetString(0));
            var kind = WebUtility.HtmlEncode(rows.GetString(1));
            var start = rows.GetDateTime(2);
            var end = rows.GetDateTime(3);
            var description = rows.GetString(5);
            var slots = rows.GetFieldValue<string[]>(6);
            var data = new { id, title = rows.GetString(0), kind = rows.GetString(1), startsAt = start,
                endsAt = end, revision = rows.GetInt32(4), description, reservedSlots = slots, slotSettings = EventRosters.ReadSettings(rows, 7),photos=EventPhotos.Read(rows,11) };
            await rows.CloseAsync();
            var canManage = (await auth.AuthorizeAsync(http.User, http, EventManagementRequirement.Policy)).Succeeded;
            http.Response.Headers.CacheControl = "private, no-store";
            var endFormat = start.Date == end.Date ? "HH:mm" : "ddd, dd MMM yyyy HH:mm";
            var schedule = $"{start:ddd, dd MMM yyyy HH:mm} – {end.ToString(endFormat)} UTC";
            var actions = canManage
                ? """<button type="button" id="edit-event" data-icon="edit" aria-label="Edit event"></button>"""
                : "";
            var gallery=JsonSerializer.Serialize(data.photos,JsonSerializerOptions.Web);
            var cover=data.photos.FirstOrDefault() is {} photo
                ? $"<img id=\"event-cover\" class=\"event-cover\" alt=\"{WebUtility.HtmlEncode(photo.Alt)}\" src=\"/api/events/photos/{photo.Id}\" fetchpriority=\"high\">" : "";
            var detailEditor = canManage
                ? editor + $"<script type=\"application/json\" id=\"event-data\">{JsonSerializer.Serialize(data, JsonSerializerOptions.Web)}</script><script type=\"module\" src=\"/event-detail.js\"></script>"
                : "";
            var html = System.Text.RegularExpressions.Regex.Replace(template, @"\{\{(title|kind|schedule|description|cover|gallery|actions|editor|start|end|clock|slots|id|mission)\}\}", match =>
                match.Groups[1].Value switch {
                    "title" => title, "kind" => kind, "cover"=>cover, "gallery"=>gallery, "schedule" => schedule, "actions" => actions, "editor" => detailEditor,
                    "start" => start.ToString("O"), "end" => end.ToString("O"), "clock" => clock, "id" => id.ToString(), "mission"=>data.slotSettings.MissionId?.ToString()??"",
                    "slots" => data.slotSettings.MissionId != null ? "<p>Loading roster…</p>" : slots.Length == 0 ? "<p>No reserved slots.</p>" :
                        "<ol>" + string.Concat(slots.Select(name => $"<li>{WebUtility.HtmlEncode(name)}</li>")) + "</ol>",
                    _ => WebUtility.HtmlEncode(description)
                });
            return Results.Content(html, "text/html");
        });
        app.MapGet("/api/events", async (HttpContext http, [FromServices] NpgsqlDataSource db, IAuthorizationService auth, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var canManage = (await auth.AuthorizeAsync(http.User, http, EventManagementRequirement.Policy)).Succeeded;
            await using var cmd = db.CreateCommand($"""
                SELECT id,title,kind,starts_at,ends_at,revision,description,reserved_slots,roster_mission,roster_title,slot_gate,unlock_at,
                    {EventPhotos.References},jsonb_array_length(roster),(SELECT count(*)::int FROM gc.event_reservations WHERE event_id=e.id)
                FROM gc.community_events e
                ORDER BY starts_at,id
                """);
            var events = new List<object>();
            await using var rows = await cmd.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct))
                events.Add(new { id = rows.GetGuid(0), title = rows.GetString(1), kind = rows.GetString(2),
                    startsAt = rows.GetDateTime(3), endsAt = rows.GetDateTime(4), revision = rows.GetInt32(5), description = rows.GetString(6), reservedSlots = rows.GetFieldValue<string[]>(7), slotSettings = EventRosters.ReadSettings(rows, 8),
                    photos=EventPhotos.Read(rows,12),slots=rows.GetInt32(13),reserved=rows.GetInt32(14) });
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
        manage.MapPost("", (Entry entry, [FromServices] NpgsqlDataSource db, CancellationToken ct) => Save(null, entry, db, ct)).WithMetadata(new RequestSizeLimitAttribute(EventPhotos.UploadLimit));
        manage.MapPut("/{id:guid}", (Guid id, Entry entry, [FromServices] NpgsqlDataSource db, CancellationToken ct) => Save(id, entry, db, ct)).WithMetadata(new RequestSizeLimitAttribute(EventPhotos.UploadLimit));
        manage.MapDelete("/{id:guid}", async (Guid id, int revision, [FromServices] NpgsqlDataSource db, CancellationToken ct) =>
        {
            await using var cmd = db.CreateCommand("DELETE FROM gc.community_events WHERE id=$1 AND revision=$2");
            cmd.Parameters.AddWithValue(id);
            cmd.Parameters.AddWithValue(revision);
            if(await cmd.ExecuteNonQueryAsync(ct)!=1) return Conflict();
            EventRosterChanges.Publish(id);
            return Results.NoContent();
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
        if (entry.Description?.Length > 4000)
            return Results.BadRequest(new { error = "Keep the description to 4,000 characters or fewer." });
        var slots = entry.ReservedSlots?.Select(name => name?.Trim()).ToArray();
        if (slots is { Length: > 256 } || slots?.Any(name => name is not { Length: > 0 and <= 100 } || name.Contains('\n') || name.Contains('\r')) == true)
            return Results.BadRequest(new { error = "Use up to 256 slots, each with a name of 1–100 characters on one line." });
        var eventId = id ?? Guid.NewGuid();
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using var cmd = new NpgsqlCommand(id.HasValue ? """
            UPDATE gc.community_events SET title=$2,kind=$3,starts_at=$4,ends_at=$5,description=coalesce($6,description),reserved_slots=coalesce($7,reserved_slots),revision=revision+1
            WHERE id=$1 AND revision=$8
            """ : "INSERT INTO gc.community_events (id,title,kind,starts_at,ends_at,description,reserved_slots) VALUES ($1,$2,$3,$4,$5,coalesce($6,''),coalesce($7,'{}'::text[]))", conn, tx);
        cmd.Parameters.AddWithValue(eventId);
        cmd.Parameters.AddWithValue(title);
        cmd.Parameters.AddWithValue(kind);
        cmd.Parameters.AddWithValue(entry.StartsAt.UtcDateTime);
        cmd.Parameters.AddWithValue(entry.EndsAt.UtcDateTime);
        cmd.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, (object?)entry.Description?.Trim() ?? DBNull.Value);
        cmd.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text, (object?)slots ?? DBNull.Value);
        if (id.HasValue) cmd.Parameters.AddWithValue(entry.Revision);
        if (await cmd.ExecuteNonQueryAsync(ct) != 1) return Conflict();
        if (entry.SlotSettings is {} settings &&
            await EventRosters.Configure(conn, tx, eventId, settings, ct) is {} error) return error;
        if(entry.Photos is {} photos && await EventPhotos.Save(eventId,photos,conn,tx,ct) is {} photoError) return photoError;
        await tx.CommitAsync(ct);
        EventRosterChanges.Publish(eventId);
        return Results.NoContent();
    }
}
