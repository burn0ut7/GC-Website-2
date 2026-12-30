using GC.Infrastructure;
using Npgsql;

namespace GC.Web;

internal static class GameAdminAccess
{
    public static void Map(WebApplication app, Func<HttpContext, IResult?> authorizeServer)
    {
        var gateway = app.Services.GetRequiredService<DiscordRoleGateway>();
        var changes = gateway.Changes;
        // One native ban-list page. Only return verified observations from this server,
        // including players who never linked a website or Discord account.
        app.MapPost("/api/v1/players/moderation/steam", async (HttpContext context,CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl="no-store";
            if (authorizeServer(context) is {} denial) return denial;
            if (!context.Request.HasJsonContentType()) return Results.BadRequest();
            var body=new byte[1025];
            var count=await context.Request.Body.ReadAtLeastAsync(body,body.Length,false,ct);
            if (count==body.Length) return Results.BadRequest();
            Guid[]? ids;
            try { ids=System.Text.Json.JsonSerializer.Deserialize<Guid[]>(body.AsSpan(0,count)); }
            catch (System.Text.Json.JsonException) { return Results.BadRequest(); }
            if (ids is not {Length: >0 and <=10} || ids.Contains(Guid.Empty)) return Results.BadRequest();
            if (context.RequestServices.GetService<NpgsqlDataSource>() is not {} db ||
                await PlayerFirstVisits.ResolveServer(db,app.Configuration["Ingest:ServerId"],ct) is not Guid server)
                return Results.StatusCode(503);
            return Results.Ok(new {steamIds=await ModerationSteamIds(db,server,ids,ct)});
        }).RequireRateLimiting("game-admin");

        app.MapPost("/api/v1/players/game-admin/changes", async (HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (authorizeServer(context) is {} denial) return denial;
            if (!context.Request.HasJsonContentType() || context.Request.ContentLength > 16384)
                return Results.BadRequest();
            // Reforger streams chunked POSTs. Bound the actual bytes before parsing.
            var body = new byte[16385];
            var count = await context.Request.Body.ReadAtLeastAsync(body, body.Length, false, ct);
            if (count == body.Length) return Results.BadRequest();
            WatchRequest? request;
            try { request = System.Text.Json.JsonSerializer.Deserialize<WatchRequest>(body.AsSpan(0, count), System.Text.Json.JsonSerializerOptions.Web); }
            catch (System.Text.Json.JsonException) { return Results.BadRequest(); }
            if (request?.Watches is not { Length: > 0 and <= 256 } watches) return Results.BadRequest();
            return Results.Ok(new { version = 1, changed = await changes.Wait(watches, ct) });
        }).RequireRateLimiting("game-admin-changes");

        app.MapGet("/api/v1/players/steam/{steamId}/game-admin", async
            (HttpContext context, string steamId, AccountRoles roles, DiscordDeveloperAccess discord, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (authorizeServer(context) is {} denial) return denial;
            if (!SteamAccounts.ValidId(steamId)) return Results.BadRequest();
            if (context.RequestServices.GetService<NpgsqlDataSource>() is not {} database)
                return Results.Json(new { error = "database_unavailable" }, statusCode: 503);

            var requested = context.Request.Query["watch"] == "1";
            var watch = requested ? changes.Start(steamId) : Guid.Empty;
            try
            {
                var subject = await SteamAccounts.LinkedDiscordSubject(database, steamId, ct);
                if (requested && subject != null) changes.Bind(watch, subject);
                var lobby = await roles.Lobby(ct);
                if (requested && !lobby.CatalogAvailable) return Results.StatusCode(503);
                var assigned = subject == null ? null : await discord.ReadRoles(subject, ct);
                if (subject != null && ((requested && assigned == null)
                    || subject != await SteamAccounts.LinkedDiscordSubject(database, steamId, ct)))
                    return Results.StatusCode(503);
                var allowed = lobby.Admin is {} admin && assigned?.Contains(admin) == true;
                var result = new Dictionary<string, object> { ["version"] = 1, ["allowed"] = allowed };
                if (subject == null || (lobby.Member != null && assigned != null))
                {
                    var newGuy = subject == null || !assigned!.Contains(lobby.Member!);
                    result["newGuy"] = newGuy;
                    if (newGuy && lobby.NewGuyColor is {} color) result["newGuyColor"] = color;
                }
                if (requested)
                {
                    if (!changes.Complete(watch, lobby.Admin, lobby.Member, assigned)) return Results.StatusCode(503);
                    result["watch"] = watch;
                }
                return Results.Ok(result);
            }
            catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
            {
                app.Logger.LogWarning("Game access lookup unavailable ({Cause})", ex.GetType().Name);
                return Results.StatusCode(503);
            }
        }).RequireRateLimiting("game-admin");
    }

    internal static async Task<string[]> ModerationSteamIds(NpgsqlDataSource db,Guid server,Guid[] ids,CancellationToken ct)
    {
        await using var query=db.CreateCommand("""
            SELECT v.identity,v.steam_id FROM gc.verified_game_identities v
            JOIN gc.game_identity_observations o USING(identity,steam_id)
            WHERE o.server_id=$1 AND o.from_game_server AND v.identity=ANY($2)
            """);
        query.Parameters.AddWithValue(server);
        query.Parameters.AddWithValue(ids);
        await using var rows=await query.ExecuteReaderAsync(ct);
        var found=new Dictionary<Guid,string>();
        while(await rows.ReadAsync(ct))
            if(SteamAccounts.ValidId(rows.GetString(1))) found[rows.GetGuid(0)]=rows.GetString(1);
        return ids.Select(id=>found.GetValueOrDefault(id,"")).ToArray();
    }

    private sealed record WatchRequest(Guid[]? Watches);
}
