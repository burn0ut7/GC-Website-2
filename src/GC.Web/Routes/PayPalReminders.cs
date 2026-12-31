using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Npgsql;
using static GC.Web.DonationRoutes;
using static GC.Web.DonationSummary;

namespace GC.Web;

internal sealed class PayPalReminders(IServiceProvider services, IConfiguration config, IHttpClientFactory clients,
    PatreonCampaignTotals totals, ILogger<PayPalReminders> log) : BackgroundService
{
    internal sealed record Setting(bool Enabled, int Days, DateTimeOffset? NextAt, bool DeliveryFailed);
    internal sealed record Choice(bool Enabled, int Days);

    internal static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/paypal-reminder", async (HttpContext http, NpgsqlDataSource db) =>
            Results.Ok(await Read(db, User(http), http.RequestAborted)));
        group.MapPut("/paypal-reminder", async Task<IResult> (HttpContext http, IAntiforgery csrf, NpgsqlDataSource db,
            IConfiguration settings, Choice choice) =>
        {
            try { await csrf.ValidateRequestAsync(http); }
            catch (AntiforgeryValidationException) { return Results.BadRequest(); }
            if (choice.Days is not (30 or 60 or 90)) return Results.BadRequest();
            if (choice.Enabled && string.IsNullOrWhiteSpace(settings["Discord:BotToken"])) return Results.StatusCode(503);
            var user = User(http);
            await using var cmd = db.CreateCommand("""
                INSERT INTO gc.donation_preferences(user_id,paypal_days,paypal_next_at)
                VALUES($1,$2,CASE WHEN $3 THEN now()+make_interval(days=>$2) END)
                ON CONFLICT(user_id) DO UPDATE SET paypal_days=$2, paypal_failures=0,
                    paypal_next_at=CASE WHEN NOT $3 THEN NULL
                        WHEN donation_preferences.paypal_days=$2 AND donation_preferences.paypal_next_at IS NOT NULL
                            THEN donation_preferences.paypal_next_at ELSE excluded.paypal_next_at END
                """);
            cmd.Parameters.AddWithValue(user);
            cmd.Parameters.AddWithValue(choice.Days);
            cmd.Parameters.AddWithValue(choice.Enabled);
            await cmd.ExecuteNonQueryAsync(http.RequestAborted);
            return Results.Ok(await Read(db, user, http.RequestAborted));
        });
    }

    static async Task<Setting> Read(NpgsqlDataSource db, Guid user, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("SELECT paypal_days,paypal_next_at,paypal_failures FROM gc.donation_preferences WHERE user_id=$1");
        cmd.Parameters.AddWithValue(user);
        await using var row = await cmd.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return new(false,30,null,false);
        return new(!row.IsDBNull(1),row.GetInt32(0),row.IsDBNull(1) ? null : row.GetFieldValue<DateTimeOffset>(1),row.GetInt32(2)>0);
    }

    internal static string Message(decimal? cost, PatreonCampaignTotals.Totals? estimate)
    {
        var gap = "";
        if (cost is { } goal && estimate is { Stale:false, EarningsCents: { } cents, CheckedAt: not null })
        {
            if (cents < goal)
                gap = $"Patreon’s monthly estimate is {Money(goal-cents)} short of our {Money(goal)} running costs. One-time PayPal donations aren’t included.\n\n";
            else if (cents < UpgradeTarget)
                gap = $"We’re exploring a faster server. Patreon’s monthly estimate is {Money(UpgradeTarget-cents)} below the {Money(UpgradeTarget)} upgrade target. One-time PayPal donations aren’t included.\n\n";
        }
        return "**Global Conflicts · Your PayPal reminder**\nThank you for being part of GC. Your support helps keep our game server running.\n\n"
            + gap + "If you’d like to chip in this time, [visit the donations page](https://new.globalconflicts.net/donations.html#paypal).\n"
            + "No payment is automatic. [Change or stop reminders](https://new.globalconflicts.net/account.html#paypal-reminder)";
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (services.GetService<NpgsqlDataSource>() is not { } db || string.IsNullOrWhiteSpace(config["Discord:BotToken"])) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                for (int i=0; i<50 && await DeliverOne(db,ct); i++) await Task.Delay(1500,ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("PayPal reminder check failed ({Reason})", e.GetType().Name);
            }
        }
    }

    internal async Task<bool> DeliverOne(NpgsqlDataSource db, CancellationToken ct)
    {
        // Reserve the next interval before contacting Discord, including during overlapping IIS restarts.
        await using var cmd = db.CreateCommand("""
            WITH due AS (
                SELECT p.user_id, d.subject FROM gc.donation_preferences p
                JOIN gc.users u ON u.id=p.user_id AND u.moderation_state='active'
                JOIN gc.external_identities d ON d.user_id=p.user_id AND d.provider='discord'
                WHERE p.paypal_next_at<=now()
                ORDER BY p.paypal_next_at LIMIT 1 FOR UPDATE OF p SKIP LOCKED
            )
            UPDATE gc.donation_preferences p SET paypal_next_at=now()+make_interval(days=>p.paypal_days)
            FROM due WHERE p.user_id=due.user_id
            RETURNING p.user_id,due.subject,p.paypal_next_at,p.paypal_failures
            """);
        Guid user;
        string recipient;
        DateTimeOffset next;
        int failures;
        await using (var row = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct)) return false;
            user=row.GetGuid(0);
            recipient=row.GetString(1);
            next=row.GetFieldValue<DateTimeOffset>(2);
            failures=row.GetInt32(3);
        }
        var text=Message(Costs(config)?.Sum(c=>c.MonthlyCents),totals.Current(config["Patreon:CampaignId"]));
        var success=false;
        var retry=false;
        try
        {
            using var client=clients.CreateClient("discord-roles");
            client.DefaultRequestHeaders.Authorization=new("Bot",config["Discord:BotToken"]);
            using var channel=await client.PostAsJsonAsync("https://discord.com/api/v10/users/@me/channels",new { recipient_id=recipient },ct);
            channel.EnsureSuccessStatusCode();
            var dm=await channel.Content.ReadFromJsonAsync<JsonElement>(ct);
            if (dm.GetProperty("type").GetInt32()!=1 || !ulong.TryParse(dm.GetProperty("id").GetString(),out var id))
                throw new JsonException();
            using var sent=await client.PostAsJsonAsync($"https://discord.com/api/v10/channels/{id}/messages",
                new { content=text, allowed_mentions=new { parse=Array.Empty<string>() }, flags=4 },ct);
            sent.EnsureSuccessStatusCode();
            success=true;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            retry=failures<2 && e is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError };
            log.LogWarning("Discord reminder delivery failed ({Reason}), retry {Retry}",e.GetType().Name,retry);
        }
        // An opt-out or reschedule during delivery always takes precedence.
        await using var update=db.CreateCommand("""
            UPDATE gc.donation_preferences SET paypal_failures=CASE WHEN $3 THEN 0 ELSE paypal_failures+1 END,
                paypal_next_at=CASE WHEN $3 THEN paypal_next_at WHEN $4 THEN now()+interval '1 hour' ELSE NULL END
            WHERE user_id=$1 AND paypal_next_at=$2
            """);
        update.Parameters.AddWithValue(user);
        update.Parameters.AddWithValue(next);
        update.Parameters.AddWithValue(success);
        update.Parameters.AddWithValue(retry);
        await update.ExecuteNonQueryAsync(ct);
        return success;
    }
}
