using System.Net.Http.Json;
using System.Text.Json;
using GC.Infrastructure;
using Npgsql;

internal static class PlayerRecordChecks
{
    public static async Task Run(HttpClient admin,HttpClient member,Guid user,string token,NpgsqlDataSource db)
    {
        var identity=Guid.NewGuid();
        const string steam="76561198999999876";
        await using var seed=db.CreateCommand("""
            INSERT INTO gc.mission_players(server_id,mission_id,revision,identity,name,counters)
            VALUES(gen_random_uuid(),gen_random_uuid(),1,$1,'Profile test','{}')
            """);
        seed.Parameters.AddWithValue(identity.ToString());await seed.ExecuteNonQueryAsync();
        await SteamAccounts.Link(db,user,steam,default);
        await using var observe=db.CreateCommand("""
            INSERT INTO gc.game_identity_observations(identity,steam_id,server_id,mission_id)
            VALUES($1,$2,gen_random_uuid(),gen_random_uuid())
            """);
        observe.Parameters.AddWithValue(identity);observe.Parameters.AddWithValue(steam);await observe.ExecuteNonQueryAsync();
        var path="/api/admin/game/player/records?identity="+identity;
        var self="/api/account/game/player/records?identity="+identity;
        var stats=await member.GetFromJsonAsync<JsonElement>("/api/account/game/player?identity="+identity);
        if(stats.GetProperty("sessions").GetInt32()!=1 || string.IsNullOrEmpty(stats.GetProperty("accountName").GetString()))
            throw new Exception("Linked account or session count missing from owner profile");
        using var otherProfile=await member.GetAsync("/api/account/game/player/records?identity="+Guid.NewGuid());
        if((int)otherProfile.StatusCode!=403)throw new Exception("Member could read another profile");
        var entry=new {kind="note",message="Private entry",adminOnly=true};
        using var unauthorized=await member.PostAsJsonAsync(path,entry);
        using var missingProof=await admin.PostAsJsonAsync(path,entry);
        if((int)unauthorized.StatusCode!=403||(int)missingProof.StatusCode!=400)throw new Exception("Record write permissions failed");
        foreach(var kind in new[]{"warning","ban","note"})
        {
            using var request=new HttpRequestMessage(HttpMethod.Post,path){
                Content=JsonContent.Create(new {kind,message=kind+" entry",adminOnly=kind=="note"})};
            request.Headers.Add("X-CSRF-TOKEN",token);
            using var added=await admin.SendAsync(request);added.EnsureSuccessStatusCode();
        }
        var staff=(await admin.GetFromJsonAsync<JsonElement>(path)).GetProperty("items");
        var visible=(await member.GetFromJsonAsync<JsonElement>(self)).GetProperty("items");
        if(staff.GetArrayLength()!=3||visible.GetArrayLength()!=2||visible.EnumerateArray().Any(
            r=>r.GetProperty("adminOnly").GetBoolean()||string.IsNullOrWhiteSpace(r.GetProperty("author").GetString())))
            throw new Exception("Player record visibility or attribution failed");
        await SteamAccounts.Disconnect(db,user,default);
        using var expired=await member.GetAsync(self);
        if((int)expired.StatusCode!=403)throw new Exception("Unlinked account retained player record access");
        Console.WriteLine("PASS: Player records enforce Steam ownership, developer writes, CSRF, attribution and private notes");
    }
}
