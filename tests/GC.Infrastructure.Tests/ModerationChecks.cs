using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;

internal static class ModerationChecks
{
    public static async Task Run(HttpClient admin, string memberCookie, NpgsqlDataSource db)
    {
        using var member = new HttpClient { BaseAddress = admin.BaseAddress };
        member.DefaultRequestHeaders.Add("Cookie", memberCookie);
        var profile = await member.GetFromJsonAsync<JsonElement>("/api/account/settings/profile");
        var target = profile.GetProperty("id").GetGuid();
        var path = $"/api/admin/accounts/{target}/moderation";
        var change = new {action="ban",expectedStatus="active"};
        using var forbidden = await member.PostAsJsonAsync(path, change);
        using var noToken = await admin.PostAsJsonAsync(path, change);
        if ((int)forbidden.StatusCode != 403 || (int)noToken.StatusCode != 400)
            throw new Exception("Moderation authorization or antiforgery failure");
        var adminCookie = admin.DefaultRequestHeaders.GetValues("Cookie").Single();
        using var proof = await admin.GetAsync("/api/auth/csrf");
        var csrf = await proof.Content.ReadFromJsonAsync<JsonElement>();
        admin.DefaultRequestHeaders.Remove("Cookie");
        admin.DefaultRequestHeaders.Add("Cookie", adminCookie + "; " + proof.Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
        try
        {
            await PlayerRecordChecks.Run(admin,member,target,csrf.GetProperty("token").GetString()!,db);
            using var collision = new HttpRequestMessage(HttpMethod.Put,"/api/account/settings"){
                Content=JsonContent.Create(new {displayName="ÉXAMPLE PLAYER"})};
            collision.Headers.Add("X-CSRF-TOKEN",csrf.GetProperty("token").GetString());
            using var taken=await admin.SendAsync(collision);
            if ((int)taken.StatusCode!=409) throw new Exception("Accent/case impersonation accepted");

            async Task Act(string action,string expected,int code=204)
            {
                using var request=new HttpRequestMessage(HttpMethod.Post,path){Content=JsonContent.Create(new {action,expectedStatus=expected})};
                request.Headers.Add("X-CSRF-TOKEN",csrf.GetProperty("token").GetString());
                using var response=await admin.SendAsync(request);
                if((int)response.StatusCode!=code)throw new Exception($"Unexpected {action} response: {response.StatusCode}");
            }
            await Act("hide","active");
            using var hidden = await member.GetAsync("/api/me");
            if(!hidden.IsSuccessStatusCode)throw new Exception("Hidden member lost access");
            await Act("ban","active",409);
            await Act("ban","hidden");
            using var banned = await member.GetAsync("/api/me");
            if((int)banned.StatusCode!=401)throw new Exception("Ban left a session active");
            await Act("remove","banned");
            var removed = await GC.Infrastructure.AccountPreferences.Read(db,target,default);
            if(!removed.DisplayName.StartsWith("Member #"))throw new Exception("Removed account retained its name");
            await Act("restore","removed");
            using var revoked=await member.GetAsync("/api/me");
            if((int)revoked.StatusCode!=401)throw new Exception("Restore revived a revoked session");
            await using var audit=db.CreateCommand("SELECT count(*) FROM gc.account_moderation_log WHERE target=$1");
            audit.Parameters.AddWithValue(target);
            if(!Equals(await audit.ExecuteScalarAsync(),4L))throw new Exception("Moderation audit mismatch");
        }
        finally {admin.DefaultRequestHeaders.Remove("Cookie");admin.DefaultRequestHeaders.Add("Cookie",adminCookie);}
        Console.WriteLine("PASS: Name ownership, moderation permissions, session revocation, restore and audit");
    }
}
