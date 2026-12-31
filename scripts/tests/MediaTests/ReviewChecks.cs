using System.Net;
using System.Text.Json;
using Discord;
using GC.Web;
using Npgsql;

static class ReviewChecks
{
    static void Check(bool valid, string reason)
    {
        if (!valid) throw new Exception(reason);
    }

    public static async Task Run(HttpClient visitor, HttpClient owner, HttpClient member, Guid mission, Guid hidden,
        NpgsqlDataSource db, Func<string,Task> sql, string gameKey)
    {
        const string steam="76561198000000011", scenario="1111AAAA2222AAAA";
        var path=$"/api/catalog/{mission}/reviews";
        const string game="/api/v1/catalog/reviews";
        const string second="33333333-3333-3333-3333-333333333333";
        const string otherPath="/api/catalog/"+second+"/reviews";
        async Task<HttpResponseMessage> Game(string vote,string key,string guid=scenario,string player=steam,string? comment=null)
        {
            using var req=new HttpRequestMessage(HttpMethod.Post,game) {
                Content=JsonContent.Create(new { steamId=player, scenario=guid, vote, comment })
            };
            req.Headers.Authorization=new("Bearer",key);
            return await visitor.SendAsync(req);
        }
        async Task<MissionReviews.Summary> Summary(HttpClient client)
            => (await client.GetFromJsonAsync<MissionReviews.Summary>(path))!;
        async Task<MissionReviews.Summary> InGame(string choice,string player=steam)
        {
            using var res=await Game(choice,gameKey,player:player);
            res.EnsureSuccessStatusCode();
            return (await res.Content.ReadFromJsonAsync<MissionReviews.Summary>())!;
        }
        async Task Expect(Task<HttpResponseMessage> task,HttpStatusCode code)
        {
            using var res=await task;
            Check(res.StatusCode==code,$"Unexpected review status {res.StatusCode}, wanted {code}");
        }

        Check((await Summary(visitor)) is { Up:0,Down:0,State:"sign_in",Mine:null } &&
            (await Summary(owner)).State=="ready" && (await Summary(member)).State=="link","Link checks");
        await Expect(visitor.PostAsJsonAsync(path,new { vote="up" }),HttpStatusCode.Unauthorized);
        await Expect(member.PostAsJsonAsync(path,new { vote="up" }),HttpStatusCode.Forbidden);
        await Expect(owner.PostAsJsonAsync(path,new { vote="down",steamId=steam }),HttpStatusCode.BadRequest);
        await Expect(owner.PostAsJsonAsync(path,new { vote="reset" }),HttpStatusCode.BadRequest);
        await Expect(owner.PostAsJsonAsync(path,new { vote=new string('x',600) }),HttpStatusCode.BadRequest);
        await Expect(owner.PostAsJsonAsync($"/api/catalog/{hidden}/reviews",new { vote="up" }),HttpStatusCode.NotFound);
        await Expect(Game("up","wrong"),HttpStatusCode.Unauthorized);
        await Expect(Game("up",gameKey,Guid.NewGuid().ToString()),HttpStatusCode.BadRequest);
        await Expect(Game("edit",gameKey),HttpStatusCode.BadRequest);
        await Expect(Game("up",gameKey,player:"Test11"),HttpStatusCode.BadRequest);
        Check((await InGame("status")).State=="ready" && (await InGame("down","76561198000000014")).State=="link",
            "Server Steam identity lookup");
        Check((await MissionReviews.Discord(db,mission,12,"down",default)) is { Created:false,Summary.State:"link" },
            "Unlinked Discord review");

        var post=JsonSerializer.SerializeToElement(DiscordReviews.Buttons(mission))[0].GetProperty("components");
        Check(post.GetArrayLength()==2 && DiscordReviews.Command().Name.Value=="review","Discord command and AAR buttons");
        var prompt=DiscordReviews.Prompt(mission,11,"up",(await MissionReviews.Discord(db,mission,11,null,default))!);
        var save=((ButtonComponent)((ActionRowComponent)prompt.Controls.Components.First()).Components.First()).CustomId;
        Check(DiscordReviews.Parse(post[0].GetProperty("custom_id").GetString()!,11)==(mission,"up") &&
            DiscordReviews.Parse(post[1].GetProperty("custom_id").GetString()!,11)==(mission,"down") &&
            DiscordReviews.Parse(save,11)==(mission,"save-up") && DiscordReviews.Parse(save,12)==null &&
            DiscordReviews.Parse($"gc:review:{mission:N}:save-down",11)==null && prompt.Text.Contains("permanent"),
            "Confirmation binding");

        var modal=DiscordReviews.CommentForm(mission,11,"up");
        Check(DiscordReviews.Parse(modal.CustomId,11)==(mission,"submit-up") && DiscordReviews.Parse(modal.CustomId,12)==null,
            "Public comment form binding");
        await Expect(owner.PostAsJsonAsync(path,new {vote="up",comment=new string('x',301)}),HttpStatusCode.BadRequest);
        await Expect(owner.PostAsJsonAsync(path,new {vote="up",comment="internal\0"}),HttpStatusCode.BadRequest);
        await Expect(owner.PostAsJsonAsync(path,new {vote="comment",comment="No vote yet"}),HttpStatusCode.Forbidden);
        await Expect(Game("status",gameKey,comment:"Injected comment"),HttpStatusCode.BadRequest);
        // No prior play required. Race opposing votes from all three public paths.
        var website=owner.PostAsJsonAsync(path,new {vote="up"});
        var discord=MissionReviews.Discord(db,mission,11,"down",default);
        var lobby=InGame("down");
        await Task.WhenAll(website,discord,lobby);
        var first=await Summary(owner);
        Check(first.Up+first.Down==1 && first.State=="reviewed" && first.Mine is "up" or "down" &&
            (await lobby)==first && (await discord)?.Summary==first &&
            (await website).StatusCode is HttpStatusCode.Created or HttpStatusCode.Conflict,"Cross-channel race");
        var opposite=first.Mine=="up"?"down":"up";
        await Expect(owner.PostAsJsonAsync(path,new { vote=opposite }),HttpStatusCode.Conflict);
        Check((await InGame(opposite))==first && (await MissionReviews.Discord(db,mission,11,opposite,default)) is
            { Created:false } again && again.Summary==first,"Duplicate changed the review");
        using var publicRead=await visitor.GetAsync(path);
        var publicJson=await publicRead.Content.ReadFromJsonAsync<JsonElement>();
        Check(publicRead.Headers.CacheControl is { NoStore:true, Private:true } &&
            publicJson.EnumerateObject().Count()==6 && publicJson.GetProperty("mine").ValueKind==JsonValueKind.Null &&
            (await Summary(visitor))==first with { State="sign_in",Mine=null,CanComment=false },"Private review leaked");

        await sql($$"""
            INSERT INTO gc.catalog_sources(repository,branch) VALUES ('test/reimport','dev');
            INSERT INTO gc.catalog_missions(id,repository,scenario_guid,world_guid,scenario_path,name,author,description,tags,metadata,source_hash)
                VALUES (gen_random_uuid(),'test/reimport','{{scenario}}','2222AAAA1111AAAA','Renamed.conf','Alias','Alpha','','{}','{}','alias');
            """);
        await using var alias=db.CreateCommand("SELECT id FROM gc.catalog_missions WHERE repository='test/reimport'");
        var aliasId=(Guid)(await alias.ExecuteScalarAsync())!;
        Check((await MissionReviews.Discord(db,aliasId,11,opposite,default)) is { Created:false } replay && replay.Summary==first,
            "Scenario reimport reopened a review");
        await sql("UPDATE gc.catalog_missions SET listed=false WHERE repository='test/reimport'");
        await Expect(owner.PostAsJsonAsync(otherPath,new { vote="down",comment="  <b>Revisit the extraction timer</b>  " }),HttpStatusCode.Created);
        Check((await MissionReviews.Discord(db,Guid.Parse(second),11,"up",default))?.Summary is
            { Down:1, Up:0, Mine:"down" },"Distinct mission or negative vote");

        await sql("""
            UPDATE gc.external_identities SET subject='76561198000000013' WHERE provider='steam' AND subject='76561198000000011';
            INSERT INTO gc.external_identities(provider,subject,user_id,display_name)
              SELECT 'steam','76561198000000011',user_id,'Test12' FROM gc.external_identities WHERE provider='discord' AND subject='12';
            """);
        await Expect(member.PostAsJsonAsync(path,new { vote=opposite }),HttpStatusCode.Conflict);
        Check((await Summary(member))==first with { Mine=null,CanComment=false } && (await Summary(owner))==first with { CanComment=false },"Relink bypass or disclosure");
        await sql("""
            UPDATE gc.external_identities SET subject='76561198000000012' WHERE provider='steam' AND subject='76561198000000011';
            UPDATE gc.external_identities SET subject='76561198000000011' WHERE provider='steam' AND subject='76561198000000013';
            UPDATE gc.users SET moderation_state='banned' WHERE id=(SELECT user_id FROM gc.external_identities WHERE provider='discord' AND subject='12');
            """);
        Check((await InGame("up","76561198000000012")).State=="restricted" &&
            (await MissionReviews.Discord(db,mission,12,"down",default)) is { Created:false,Summary.State:"restricted" },
            "Suspended account voted");
        await sql("""
            UPDATE gc.users SET moderation_state='active' WHERE id=(SELECT user_id FROM gc.external_identities WHERE provider='discord' AND subject='12');
            """);
        await Expect(owner.PostAsJsonAsync(path,new { vote="comment",comment="Strong opening." }),HttpStatusCode.Created);
        await Expect(owner.PostAsJsonAsync(path,new { vote="comment",comment="Duplicate." }),HttpStatusCode.Conflict);
        Check((await MissionReviews.Discord(db,mission,12,opposite,default,"More transports needed.")) is
            { Created:true,Summary.Up:1,Summary.Down:1 } && (await InGame("up","76561198000000012")).Mine==opposite,
            "Second reviewer or aggregate");
        var inGame=await Game("up",gameKey,"1111aaaa2222bbbb","76561198000000012","Loved the terrain.");
        Check(await inGame.Content.ReadFromJsonAsync<MissionReviews.Summary>() is { Mine:"up",State:"reviewed",Up:1,Down:1 },
            "Game review creation");
        await Expect(member.PostAsJsonAsync(otherPath,new {vote="down"}),HttpStatusCode.Conflict);
        var feedback=await visitor.GetFromJsonAsync<MissionReviewComments.Page>(otherPath+"/comments");
        Check(feedback is {Items.Count:2,More:false} && feedback.Items.All(c=>!c.CanRemove) &&
            feedback.Items[0].Body=="Loved the terrain." && feedback.Items[1].Body=="<b>Revisit the extraction timer</b>",
            "Public feedback or game capture failed");
        var posted=await owner.GetFromJsonAsync<MissionReviewComments.Page>(path+"/comments");
        Check(posted is {Items.Count:2} && posted.Items[0].Body=="More transports needed." &&
            posted.Items[1].CanRemove && !posted.Items[0].CanRemove && !(await Summary(owner)).CanComment,"Lifetime comment");
        var remove=path+"/comments/"+posted!.Items[1].Id;
        await Expect(visitor.DeleteAsync(remove),HttpStatusCode.Unauthorized);
        await Expect(member.DeleteAsync(remove),HttpStatusCode.Forbidden);
        await Expect(owner.DeleteAsync(remove),HttpStatusCode.NoContent);
        await Expect(owner.PostAsJsonAsync(path,new {vote="comment",comment="Repost"}),HttpStatusCode.Conflict);
        Check((await Summary(owner)) is { Up:1,Down:1,Comments:1,CanComment:false },"Removal reopened voting");
        await sql("DELETE FROM gc.external_identities WHERE provider='steam' AND subject='76561198000000012'");
        await using var grants=db.CreateCommand("""
            SELECT has_table_privilege(current_user,'gc.mission_reviews','UPDATE') OR
                   has_table_privilege(current_user,'gc.mission_reviews','DELETE') OR
                   has_table_privilege(current_user,'gc.mission_reviews','TRUNCATE')
            """);
        Check(await grants.ExecuteScalarAsync() is false,"Website can mutate lifetime reviews");
        Console.WriteLine("PASS linked mission reviews, website CSRF, Discord controls, dedicated game key, concurrent conflicts, relinks and replays");
    }
}
