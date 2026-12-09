using GC.Infrastructure;
using Npgsql;

namespace GC.Web;

internal static class GameAdminAccess
{
    public static void Map(WebApplication app, Func<HttpContext, IResult?> authorizeServer)
    {
        app.MapGet("/api/v1/players/steam/{steamId}/game-admin", async
            (HttpContext context, string steamId, AccountRoles roles, DiscordDeveloperAccess discord, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (authorizeServer(context) is {} denial) return denial;
            if (!SteamAccounts.ValidId(steamId)) return Results.BadRequest();
            if (context.RequestServices.GetService<NpgsqlDataSource>() is not {} database)
                return Results.Json(new { error = "database_unavailable" }, statusCode: 503);

            var subject = await SteamAccounts.LinkedDiscordSubject(database, steamId, ct);
            if (subject is null) return Results.Ok(new { version = 1, allowed = false });
            var ids = await roles.GameAdminIds(ct);
            if (ids.Length != 1)
                return Results.Json(new { error = "game_admin_role_unavailable" }, statusCode: 503);
            var allowed = await discord.HasAnyRole(subject, ids, ct, fresh: false);
            // Linking can change while the Discord request is in flight.
            if (allowed)
                allowed = subject == await SteamAccounts.LinkedDiscordSubject(database, steamId, ct);
            return Results.Ok(new { version = 1, allowed });
        }).RequireRateLimiting("game-admin");
    }
}
