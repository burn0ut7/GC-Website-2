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
            if (subject is null) return Results.Ok(new { version = 1, allowed = false, newGuy = true });
            var ids = await roles.GameAdminIds(ct);
            var member = await roles.MemberId(ct);
            var assigned = await discord.ReadRoles(subject, ct);
            if (subject != await SteamAccounts.LinkedDiscordSubject(database, steamId, ct))
                return Results.StatusCode(503);
            var allowed = ids.Length == 1 && assigned?.Contains(ids[0]) == true;
            if (member is null || assigned is null)
                return Results.Ok(new { version = 1, allowed });
            return Results.Ok(new { version = 1, allowed, newGuy = !assigned.Contains(member) });
        }).RequireRateLimiting("game-admin");
    }
}
