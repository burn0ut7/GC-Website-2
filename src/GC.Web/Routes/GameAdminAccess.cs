using GC.Infrastructure;
using Npgsql;

namespace GC.Web;

internal static class GameAdminAccess
{
    private static IResult NewPlayer(bool allowed, int? color) => color is {} newGuyColor
        ? Results.Ok(new { version = 1, allowed, newGuy = true, newGuyColor })
        : Results.Ok(new { version = 1, allowed, newGuy = true });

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
            var lobby = await roles.Lobby(ct);
            if (subject is null) return NewPlayer(false, lobby.NewGuyColor);
            var assigned = await discord.ReadRoles(subject, ct);
            if (subject != await SteamAccounts.LinkedDiscordSubject(database, steamId, ct))
                return Results.StatusCode(503);
            var allowed = lobby.Admin is {} admin && assigned?.Contains(admin) == true;
            if (lobby.Member is null || assigned is null)
                return Results.Ok(new { version = 1, allowed });
            if (!assigned.Contains(lobby.Member)) return NewPlayer(allowed, lobby.NewGuyColor);
            return Results.Ok(new { version = 1, allowed, newGuy = false });
        }).RequireRateLimiting("game-admin");
    }
}
