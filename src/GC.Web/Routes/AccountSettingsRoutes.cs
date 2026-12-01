using System.Security.Claims;
using System.Text.Json;
using GC.Infrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Npgsql;

namespace GC.Web;

public static class AccountSettingsRoutes
{
    public static void Map(WebApplication app)
    {
        var routes = app.MapGroup("/api/account/settings").RequireAuthorization();
        routes.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            var database = http.RequestServices.GetService<NpgsqlDataSource>();
            if (database is null) return Results.StatusCode(503);
            if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var user)) return Results.Unauthorized();
            var identity=await Accounts.DiscordIdentity(database,user,http.RequestAborted);
            if (identity is null) return Results.Unauthorized();
            http.Items[typeof(AccountSettingsRoutes)]=identity.Value;
            return await next(context);
        });
        routes.MapGet("/profile", async (HttpContext context) =>
        {
            var id=User(context);
            var (discordId,name,avatarHash)=(Accounts.LinkedDiscordUser)context.Items[typeof(AccountSettingsRoutes)]!;
            var avatarUrl = avatarHash is not null
                ? $"https://cdn.discordapp.com/avatars/{discordId}/{avatarHash}.png?size=128"
                : ulong.TryParse(discordId, out var snowflake)
                    ? $"https://cdn.discordapp.com/embed/avatars/{(snowflake >> 22) % 6}.png"
                    : null;
            var settings=await AccountPreferences.Read(context.RequestServices.GetRequiredService<NpgsqlDataSource>(),id,context.RequestAborted);
            return Results.Ok(new {id,discordId,name,avatarUrl,settings});
        });
        routes.MapGet("", async Task<IResult> (HttpContext context) => Results.Ok(
            await AccountPreferences.Read(context.RequestServices.GetRequiredService<NpgsqlDataSource>(), User(context), context.RequestAborted)));
        routes.MapPut("", async (HttpContext context, IAntiforgery antiforgery) =>
        {
            try { await antiforgery.ValidateRequestAsync(context); }
            catch (AntiforgeryValidationException) { return Results.BadRequest(new { error = "csrf_required" }); }
            if (!context.Request.HasJsonContentType()) return Results.StatusCode(415);
            // Preferences are small; bound chunked bodies too.
            using var body = new MemoryStream();
            var buffer = new byte[4096];
            int count;
            while ((count = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) > 0)
            {
                if (body.Length + count > 8192) return Results.StatusCode(413);
                body.Write(buffer, 0, count);
            }
            try
            {
                var value = JsonSerializer.Deserialize<AccountPreferences>(body.ToArray(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (value is null) return Results.BadRequest(new { error = "invalid_settings" });
                return Results.Ok(await AccountPreferences.Save(context.RequestServices.GetRequiredService<NpgsqlDataSource>(), User(context), value, context.RequestAborted));
            }
            catch (PostgresException error) when (error.ConstraintName == "unique_display_name")
            { return Results.Conflict(new { error = "name_taken" }); }
            catch (PostgresException error) when (error.ConstraintName is "valid_display_name" or "account_preferences_display_name_check")
            { return Results.BadRequest(new { error = "invalid_name" }); }
            catch (Exception error) when (error is JsonException or ArgumentException)
            { return Results.BadRequest(new { error = "invalid_settings" }); }
        });
    }

    private static Guid User(HttpContext context) => Guid.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
}
