using GC.Infrastructure;
using Npgsql;

namespace GC.Web;

internal static class GameAdminAccess
{
    public static void Map(WebApplication app, Func<HttpContext, IResult?> authorizeServer)
    {
        var roleId = app.Configuration["GameAdmin:DiscordRoleId"];
        app.MapGet("/api/v1/players/steam/{steamId}/game-admin", async
            (HttpContext context, string steamId, DiscordDeveloperAccess discord, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (authorizeServer(context) is {} denial) return denial;
            if (!SteamAccounts.ValidId(steamId)) return Results.BadRequest();
            if (!ulong.TryParse(roleId, out var role) || role == 0 ||
                context.RequestServices.GetService<NpgsqlDataSource>() is not {} database)
                return Results.StatusCode(503);

            var subject = await SteamAccounts.LinkedDiscordSubject(database, steamId, ct);
            var allowed = subject is not null && await discord.HasAnyRole(subject, [roleId], ct, fresh: false);
            // Linking can change while the Discord request is in flight.
            if (allowed)
                allowed = subject == await SteamAccounts.LinkedDiscordSubject(database, steamId, ct);
            return Results.Ok(new { version = 1, allowed });
        }).RequireRateLimiting("game-admin");
    }
}
