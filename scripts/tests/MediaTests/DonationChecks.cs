using System.Text.Json;
using GC.Web;
using Npgsql;

static class DonationChecks
{
    public static async Task Reminders(HttpClient visitor,HttpClient owner,HttpClient other,IServiceProvider services,
        NpgsqlDataSource db,ProviderFixture fixture,Func<string,Task> sql)
    {
        const string path="/api/account/donations/paypal-reminder";
        static void Check(bool ok){if(!ok)throw new Exception("PayPal reminder check failed");}
        async Task<PayPalReminders.Setting?> Read(HttpClient client)=>await client.GetFromJsonAsync<PayPalReminders.Setting>(path);
        async Task Save(bool enabled,int days)=>(await owner.PutAsJsonAsync(path,new { enabled,days })).EnsureSuccessStatusCode();
        Check((await visitor.GetAsync(path)).StatusCode==System.Net.HttpStatusCode.Unauthorized);
        Check((await owner.GetStringAsync("/account.html")).Contains("paypal-reminder"));
        Check(await Read(owner) is { Enabled:false, Days:30, NextAt:null });
        Check((await owner.PutAsJsonAsync(path,new { enabled=true,days=1 })).StatusCode==System.Net.HttpStatusCode.BadRequest);
        await Save(true,30);
        var when=(await Read(owner))!.NextAt;
        Check((when-DateTimeOffset.UtcNow)?.TotalDays is >29.9 and <=30 && await Read(other) is { Enabled:false });
        await Save(true,30);
        Check((await Read(owner))!.NextAt==when);
        var worker=ActivatorUtilities.CreateInstance<PayPalReminders>(services);
        Check(!await worker.DeliverOne(db,default));
        const string due="UPDATE gc.donation_preferences SET paypal_next_at=now() WHERE paypal_next_at IS NOT NULL";
        await sql(due);
        await Task.WhenAll(worker.DeliverOne(db,default),worker.DeliverOne(db,default));
        Check(fixture.ReminderMessages.Count==1 && fixture.ReminderMessages[0].Contains("donations.html#paypal")
            && fixture.ReminderMessages[0].Contains("account.html#paypal-reminder") && fixture.ReminderMessages[0].Contains("Thank you"));
        await Save(true,60);
        Check(((await Read(owner))!.NextAt-DateTimeOffset.UtcNow)?.TotalDays is >59.9 and <=60);
        await sql(due);
        fixture.BlockDM=true;
        await worker.DeliverOne(db,default);
        Check(await Read(owner) is {Enabled:false, DeliveryFailed:true});
        await Save(true,90);
        await Save(false,90);
        Check(await Read(owner) is {Enabled:false,NextAt:null,DeliveryFailed:false} && !await worker.DeliverOne(db,default));
        string Text(long cents,bool stale=false)=>PayPalReminders.Message(9719,new(cents,null,DateTimeOffset.UtcNow,stale));
        Check(Text(9507).Contains("$2.12 short") && Text(9719).Contains("$77.81 below") &&
            !Text(17500).Contains('$') && !Text(9507,true).Contains('$'));
        Console.WriteLine("PASS opt-in, scheduling, privacy, Discord DM, duplicate prevention, blocked DMs, opt-out and funding text");
    }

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
        Check(page.Contains("$175.00") && page.Contains("paypal-reminder") && page.Split("<progress").Length==3, "Upgrade progress or reminder missing");
        var dialog = page.Split("<dialog id=\"paypal-dialog\"")[1].Split("</dialog>")[0];
        Check(dialog.Contains("id=\"paypal-reminder\"") && dialog.Contains("Continue to PayPal") &&
            !page.Contains("At this level of ongoing support") && !page.Contains("Both goals use") &&
            !page.Contains("Monthly running costs") && page.Contains("<span>USD</span>"),
            "PayPal reminder must be in the dialog and extra goal copy omitted");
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
