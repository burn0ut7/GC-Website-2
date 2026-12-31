using System.Text.Json;
using GC.Web;
using Npgsql;

static class DonationChecks
{
    public static async Task Run(HttpClient visitor, IConfiguration config, NpgsqlDataSource db, Func<string,Task> sql)
    {
        static void Check(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }
        const string campaign = "1234";
        const string subject = "42424242";
        var unavailable = await visitor.GetStringAsync("/donations.html");
        Check(unavailable.Contains("Patreon estimate unavailable") && !unavailable.Contains("anonymous supporters") &&
            !unavailable.Contains("<progress") && unavailable.Contains("$97.19"), "Missing campaign displayed as zero");
        config["Patreon:CampaignId"] = campaign;
        config["Patreon:CreatorAccessToken"] = "fixture";
        await sql($"""
            INSERT INTO gc.external_identities(provider,subject,user_id,display_name)
              SELECT 'patreon','{subject}',user_id,'PrivateName' FROM gc.external_identities WHERE provider='discord' AND subject='11';
            INSERT INTO gc.donation_preferences(user_id,anonymous,show_amount)
              SELECT user_id,false,true FROM gc.external_identities WHERE provider='patreon' AND subject='{subject}';
            """);
        var now = DateTimeOffset.UtcNow;
        await DonationSync.Save(db, campaign, [new(subject, 8765, now.AddMonths(-3))], default, 9507, now);
        var page = await visitor.GetStringAsync("/donations.html");
        var response = await visitor.GetAsync("/api/donations");
        var json = await response.Content.ReadAsStringAsync();
        var funding = JsonSerializer.Deserialize<JsonElement>(json).GetProperty("funding");
        Check(page.Contains("href=\"https://paypal.me/GlobalConflictsArmA\"") && page.Contains("Monthly via Patreon") &&
            page.Contains("One-time via PayPal") && unavailable.Contains(DonationRoutes.PayPalUrl), "Payment destinations");
        Check(response.Headers.CacheControl?.NoStore == true && funding.EnumerateObject().Count() == 1 &&
            funding.GetProperty("supporterCount").GetInt32() == 1, "Non-aggregate public funding");
        Check(new[]{"Test11","PrivateName",subject,"8765","87.65","donors","donationSnapshot","avatar","supportingSince"}
            .All(term => !page.Contains(term) && !json.Contains(term)), "Linked patron data leaked");
        Check(page.Contains("1 anonymous supporter") && page.Contains("$2.12 to go") && page.Contains("$95.07") &&
            page.Contains("$95.19") && page.Contains("$2.00") && !page.Contains("donations.js"), "Incomplete server-rendered goal");
        await sql("UPDATE gc.patreon_campaign_sync SET checked_at=now()-interval '2 hours', public_estimate_at=now()-interval '7 hours'");
        var stale = await visitor.GetStringAsync("/donations.html");
        Check(!stale.Contains("anonymous supporter") && stale.Contains("Last Patreon estimate"), "Stale data looked current");
        await sql("UPDATE gc.patreon_campaign_sync SET public_estimate_at=now()-interval '25 hours'");
        Check(!(await visitor.GetStringAsync("/donations.html")).Contains("<progress"), "Expired estimate visible");
        foreach (var (cents,label) in new[]{(0,"$97.19 to go"),(9719,"Goal met"),(10000,"$2.81 over goal")})
        {
            var html = DonationSummary.Render(new("USD",9719,[new("<script>",9719,true)],
                new(0),new(cents,null,now)));
            Check(html.Contains(label) && !html.Contains("<script>") && html.Contains("Est.") &&
                html.Contains($"value=\"{Math.Min(cents,9719)}\""), "Invalid goal or unsafe cost label");
        }
        config["Patreon:CampaignId"] = null;
        config["Patreon:CreatorAccessToken"] = null;
        Console.WriteLine("PASS anonymous donations, verified estimate age, zero and exceeded goals");
    }
}
