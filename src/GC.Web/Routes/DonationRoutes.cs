using System.Security.Claims;
using System.Text.Json;
using GC.Infrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Npgsql;

namespace GC.Web;

public static class DonationRoutes
{
    public sealed record Privacy(bool Anonymous = false, bool ShowAmount = false);
    public sealed record Cost(string Name, decimal MonthlyCents, bool Estimated);
    internal sealed record Funding(int? SupporterCount);
    internal sealed record DonationPage(string Currency, decimal GoalCents, Cost[] Costs, Funding Funding, PatreonCampaignTotals.Totals Campaign)
    {
        public decimal? UpgradeGoalCents => GoalCents < UpgradeTarget ? UpgradeTarget : null;
        public string PatreonUrl => DonationRoutes.PatreonUrl;
        public string PayPalUrl => DonationRoutes.PayPalUrl;
    }
    internal const decimal UpgradeTarget = 17500;
    internal const string PatreonUrl = "https://www.patreon.com/c/globalconflicts/";
    internal const string PayPalUrl = "https://paypal.me/GlobalConflictsArmA";

    internal static Cost[]? Costs(IConfiguration config)
    {
        var costs = config.GetSection("Donations:Costs").Get<Cost[]>() ?? [new("Game server", 9519, false), new("Cloudflare", 200, false)];
        if (costs.Length == 0 || costs.Any(c => string.IsNullOrWhiteSpace(c.Name) || c.MonthlyCents < 0 ||
            c.MonthlyCents != decimal.Truncate(c.MonthlyCents)) || costs.Sum(c => c.MonthlyCents) <= 0) return null;

        return costs;
    }

    private static async Task<DonationPage?> PageData(HttpContext http, IConfiguration config)
    {
        var costs = Costs(config);
        if (costs is null) return null;
        var campaign = config["Patreon:CampaignId"];
        var totals = http.RequestServices.GetRequiredService<PatreonCampaignTotals>().Current(campaign);
        int? count = null;
        if (DonationSync.Enabled(config) && http.RequestServices.GetService<NpgsqlDataSource>() is { } db)
        {
            try
            {
                // Count the last complete snapshot. No identities, pledge amounts or preferences enter this projection.
                await using var query = db.CreateCommand("""
                    SELECT CASE WHEN checked_at >= now() - interval '1 hour' THEN
                        (SELECT count(*)::int FROM gc.patreon_campaign_members WHERE campaign_id=$1) END,
                        public_earnings_cents,public_estimate_at
                    FROM gc.patreon_campaign_sync WHERE campaign_id=$1 AND currency='USD'
                    """);
                query.Parameters.AddWithValue(campaign!);
                await using var row = await query.ExecuteReaderAsync(http.RequestAborted);
                if (await row.ReadAsync(http.RequestAborted))
                {
                    if (!row.IsDBNull(0)) count = row.GetInt32(0);
                    // Only use persisted data on cold start. An explicit hidden estimate always wins.
                    if (totals is null && !row.IsDBNull(1) && !row.IsDBNull(2))
                        totals = PatreonCampaignTotals.At(new(row.GetInt64(1), null, row.GetFieldValue<DateTimeOffset>(2)), DateTimeOffset.UtcNow);
                }
            }
            catch (NpgsqlException) { /* Costs and any current public estimate remain available. */ }
        }
        totals ??= new(null, null, null);
        return new("USD", costs.Sum(c => c.MonthlyCents), costs,
            new(count ?? (totals.Stale ? null : totals.PaidMembers)), totals);
    }

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/donations", async Task<IResult> (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var data = await PageData(http, app.Configuration);
            return data is null ? Results.Json(new { error = "invalid_cost_configuration" }, statusCode: 503) : Results.Ok(data);
        });
        app.MapGet("/donations.html", async (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var data = await PageData(http, app.Configuration);
            var template = await File.ReadAllTextAsync(Path.Combine(app.Environment.WebRootPath, "donations.html"), http.RequestAborted);
            return Results.Content(template.Replace("<!--donation-summary-->", DonationSummary.Render(data))
                .Replace("<!--patreon-url-->", PatreonUrl).Replace("<!--paypal-url-->", PayPalUrl), "text/html; charset=utf-8");
        });
        var group = app.MapGroup("/api/account/donations").RequireAuthorization();
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            var db = http.RequestServices.GetService<NpgsqlDataSource>();
            if (db is null) return Results.StatusCode(503);
            if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var user)
                || await Accounts.DiscordIdentity(db, user, http.RequestAborted) is null) return Results.Unauthorized();
            return await next(context);
        });
        PayPalReminders.Map(group);
        group.MapGet("", async Task<IResult> (HttpContext http) => Results.Ok(await ReadPrivacy(
            http.RequestServices.GetRequiredService<NpgsqlDataSource>(), User(http), http.RequestAborted)));
        group.MapPut("", async (HttpContext http, IAntiforgery csrf) =>
        {
            try { await csrf.ValidateRequestAsync(http); }
            catch (AntiforgeryValidationException) { return Results.BadRequest(new { error = "csrf_required" }); }
            if (!http.Request.HasJsonContentType()) return Results.StatusCode(415);
            using var body = new MemoryStream();
            var buffer = new byte[1024];
            int count;
            while ((count = await http.Request.Body.ReadAsync(buffer, http.RequestAborted)) > 0)
            {
                if (body.Length + count > 1024) return Results.StatusCode(413);
                body.Write(buffer, 0, count);
            }
            Privacy? value;
            try { value = JsonSerializer.Deserialize<Privacy>(body.ToArray(), new JsonSerializerOptions(JsonSerializerDefaults.Web)); }
            catch (JsonException) { return Results.BadRequest(); }
            if (value is null) return Results.BadRequest();
            // Full anonymity always wins over amount disclosure.
            value = value with { ShowAmount = !value.Anonymous && value.ShowAmount };
            await SavePrivacy(http.RequestServices.GetRequiredService<NpgsqlDataSource>(), User(http), value, http.RequestAborted);
            return Results.Ok(value);
        });
    }

    internal static Guid User(HttpContext http) => Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    public static async Task<Privacy> ReadPrivacy(NpgsqlDataSource db, Guid user, CancellationToken token)
    {
        await using var command = db.CreateCommand("SELECT anonymous,show_amount FROM gc.donation_preferences WHERE user_id=$1");
        command.Parameters.AddWithValue(user);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? new(reader.GetBoolean(0), reader.GetBoolean(1)) : new();
    }
    public static async Task SavePrivacy(NpgsqlDataSource db, Guid user, Privacy privacy, CancellationToken token)
    {
        await using var command = db.CreateCommand("INSERT INTO gc.donation_preferences(user_id,anonymous,show_amount) VALUES($1,$2,$3) ON CONFLICT(user_id) DO UPDATE SET anonymous=excluded.anonymous,show_amount=excluded.show_amount");
        command.Parameters.AddWithValue(user); command.Parameters.AddWithValue(privacy.Anonymous);
        command.Parameters.AddWithValue(!privacy.Anonymous && privacy.ShowAmount);
        await command.ExecuteNonQueryAsync(token);
    }
}
