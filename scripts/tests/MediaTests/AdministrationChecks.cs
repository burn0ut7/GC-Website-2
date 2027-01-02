using System.Net;
using System.Text.Json;
using GC.Web;
using Npgsql;

internal static class AdministrationChecks
{
    private const string Root="/api/admin/workspace/";
    private static void Check(bool pass,string message)
    {
        if(!pass)throw new Exception(message);
    }

    internal static async Task Run(HttpClient guest,HttpClient member,HttpClient siteAdmin,HttpClient staff,NpgsqlDataSource owner,
        NpgsqlDataSource web,ProviderFixture discord,DiscordDeveloperAccess access)
    {
        async Task<JsonElement> Get(string url)
        {
            using var response=await siteAdmin.GetAsync(url);
            if(!response.IsSuccessStatusCode)throw new Exception($"{url} {response.StatusCode}");
            if(url.StartsWith(Root))Check(response.Headers.CacheControl?.NoStore==true,"Private responses must not be cached");
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
        const string overview=Root+"overview?days=7";
        Check((await guest.GetAsync(overview)).StatusCode==HttpStatusCode.Unauthorized,"Public dashboard");
        Check((await member.GetAsync(overview)).StatusCode==HttpStatusCode.Forbidden,"Member dashboard");
        Check((await siteAdmin.GetStringAsync("/admin")).Contains("href=\"/missions/archive\""),"Archive missing on signed-in page");
        var navigation=await Get("/api/navigation");
        Check(navigation.EnumerateArray().Select(p=>p.GetProperty("href").GetString()).SequenceEqual(
            new[]{"/events","/server-mods","/aar","/media","/donations.html","/account.html","/admin"}),
            "Signed-in Explore order");
        var calls=discord.AdminReads;
        Check(await access.HasAnyRole("88",["93","96"],default,false) && !await access.HasAnyRole("88",["95"],default,false)
            && discord.AdminReads==calls,"Policy checks must share one Discord lookup");
        Check((await siteAdmin.GetAsync(Root+"overview?days=900")).StatusCode==HttpStatusCode.BadRequest,"Unbounded report");
        const string server="10368f3e-6c9e-4433-b3e5-26b6afaca7ec",session="38d566a8-e2f8-4359-ba32-320a4fc5b342";
        var start=DateTimeOffset.UtcNow.ToUnixTimeSeconds()-4000;
        await using(var seed=owner.CreateCommand($$$"""
            INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records) VALUES
              ('{{{server}}}','{{{session}}}','history',0,'{"status":"running","observedSeconds":30,"sessionPerformance":{"samples":3,"meanSampleFps":40,"samplesBelow15Fps":0}}','Everon',{{{start}}},false,true,0),
              ('{{{server}}}','{{{session}}}','history',1,'{"connectedPlayers":2,"missionName":"Operation Aspen","scenarioResource":"{1111AAAA2222AAAA}Missions/Birch.conf","status":"completed","observedSeconds":60,"sessionPerformance":{"samples":6,"meanSampleFps":30,"minimumSampleFps":9,"samplesBelow15Fps":1,"peakSampledActiveAI":55},"phases":[{"phase":"GAME","sessionSeconds":20}]}','Everon',{{{start}}},true,true,0),
              ('{{{server}}}','{{{session}}}','session',0,'{}','Everon',{{{start+8}}},true,true,2);
            INSERT INTO gc.mission_players(server_id,mission_id,revision,identity,name,counters)
              VALUES ('{{{server}}}','{{{session}}}',1,'aspen-a','Operator','{"playSeconds":40,"deaths":0,"kills":2,"aiKills":3}');
            INSERT INTO gc.session_events(server_id,mission_id,sequence,session_seconds,event_type,actor,target,detail)
              SELECT '{{{server}}}','{{{session}}}',i,10+i*.01,'shot','aspen-a','',
                jsonb_build_object('type','shot','actorName','Operator','actor','aspen-a','sessionSeconds',10+i*.01,'sequence',i)::text
              FROM generate_series(1,151) i;
            UPDATE gc.mission_batches SET first_sequence=1,last_sequence=151,first_seconds=10.01,last_seconds=11.51
              WHERE stream='session' AND mission_id='{{{session}}}';
            INSERT INTO gc.server_performance VALUES
              ('{{{server}}}',to_timestamp({{{start-60}}}),to_timestamp({{{start+18}}}),12,80,12,601,31000,20,32,4,2,1),
              (gen_random_uuid(),to_timestamp({{{start-60}}}),to_timestamp({{{start+18}}}),1,80,12,905,31000,20,32,4,2,1);
            INSERT INTO gc.server_resource_samples VALUES
              ('{{{server}}}',to_timestamp({{{start-60}}}),to_timestamp({{{start+8}}}),NULL,4250000000,19,NULL,NULL),
              ('{{{server}}}',to_timestamp({{{start-60}}}),to_timestamp({{{start+18}}}),27.5,4380000000,20,4.5,12.75),
              (gen_random_uuid(),to_timestamp({{{start-60}}}),to_timestamp({{{start+18}}}),50,8000000000,60,30,40);
            INSERT INTO gc.game_host_status(checked_at,process_started_at,server_id,sampling)
              VALUES(now(),to_timestamp({{{start-60}}}),'{{{server}}}','{"identified":true}') ON CONFLICT(singleton)
              DO UPDATE SET checked_at=now(),server_id=excluded.server_id,process_started_at=excluded.process_started_at,sampling=excluded.sampling;
            INSERT INTO gc.ingest_receipts(server_id,stream,recording_id,revision,sha256,byte_count,archive_name,status,error_code) VALUES
              ('{{{server}}}','session','{{{session}}}',0,'fixture',64,'fixture','failed','unavailable'),
              (gen_random_uuid(),'session','{{{session}}}',0,'fixture',64,'fixture','projected',NULL);
            """))
            await seed.ExecuteNonQueryAsync();
        await using(var posted=owner.CreateCommand(ReportedFixtures.Posted(Guid.Parse(server))))await posted.ExecuteNonQueryAsync();
        var summary=await Get(overview);
        Check(summary.GetProperty("uniquePlayers").GetInt32()==1 && summary.GetProperty("newPlayers").GetInt32()==1,
            "Initial appearance counted more than once");
        Check(summary.GetProperty("host").GetProperty("cpu").GetDouble()==27.5 &&
            summary.GetProperty("host").GetProperty("bytes").GetInt64()==4380000000L &&
            summary.GetProperty("host").GetProperty("sendMbps").GetDouble()==12.75 &&
            summary.GetProperty("host").GetProperty("receiveMbps").GetDouble()==4.5,"Wrong process on overview");
        Check(summary.GetProperty("intake").GetProperty("issues").GetInt32()==1 &&
            (await Get(Root+"issues?days=7")).GetProperty("rows")[0].GetProperty("code").GetString()=="unavailable" &&
            (await Get($"/api/admin/explorer?stream=session&server={server}&id={session}")).GetProperty("rows").GetArrayLength()==1,
            "Batch issues and host-specific source data");
        var sample=summary.GetProperty("sessions").EnumerateArray().Single(s=>s.GetProperty("session").GetString()==session);
        Check(sample.GetProperty("mission").GetString()=="11111111-1111-1111-1111-111111111111" &&
            sample.GetProperty("frame").GetInt32()==601 && sample.GetProperty("low").GetInt32()==1,"Correlated catalog, frame and history");
        var run=Root+$"sessions/{server}/{session}";
        var signal=await Get(run);
        var hour=await Get(Root+$"server/{server}?until={start+3600+10}");
        Check(hour.GetProperty("resources").GetArrayLength()==1 &&
            hour.GetProperty("resources")[0].GetProperty("at").GetDouble()==8 &&
            signal.GetProperty("resources").GetArrayLength()==2 &&
            signal.GetProperty("resources")[1].GetProperty("sendMbps").GetDouble()==12.75 &&
            signal.GetProperty("resources")[0].GetProperty("receiveMbps").ValueKind==JsonValueKind.Null &&
            signal.GetProperty("resources")[0].GetProperty("cpu").ValueKind==JsonValueKind.Null,
            "Wrong host, time range or invented initial CPU");
        Check(hour.GetProperty("sessions")[0].GetProperty("session").GetString()==session &&
            hour.GetProperty("frames").GetArrayLength()==1,"Server hour did not link to a run already in progress");
        Check(signal.GetProperty("history")[1].GetProperty("fps").GetDouble()==20 &&
            signal.GetProperty("history")[1].GetProperty("low").GetInt32()==1 &&
            signal.GetProperty("frames").GetArrayLength()==1 && signal.GetProperty("dropped").GetInt32()==2,"Snapshot delta or cross-host contamination");
        var log=run+"/log?from=18&until=20";
        var events=await Get(log);
        Check(events.GetProperty("offset").GetInt32()==8 && events.GetProperty("next").GetInt32()==150 &&
            (await Get(log+"&after=150")).GetProperty("items").GetArrayLength()==1,"Time-aligned log pagination");
        Check((await Get(run+"/log?from=10&until=12")).GetProperty("items").GetArrayLength()==0,"Unaligned clocks");
        Check((await siteAdmin.GetAsync(run+"/log?from=0&until=310")).StatusCode==HttpStatusCode.BadRequest,"Unbounded log");
        var download=await Get(log+"&download=true");
        Check(download.GetProperty("window").GetProperty("items").GetArrayLength()==151 &&
            download.GetProperty("frames").GetArrayLength()==1 && download.GetProperty("resources").GetArrayLength()==1 &&
            download.GetProperty("resources")[0].GetProperty("at").GetDouble()==18,"Incomplete log export");
        const string withoutHistory="b2f55580-5ac4-4ab8-967d-d97727c77b8b";
        await using(var extra=owner.CreateCommand($$$"""
            INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records,last_seconds) VALUES
            ('{{{server}}}','{{{withoutHistory}}}','session',0,'{}','Everon',{{{start-800}}},false,false,0,240.4)
            """))await extra.ExecuteNonQueryAsync();
        var partial=(await Get(Root+$"sessions/{server}/{withoutHistory}")).GetProperty("session");
        Check(partial.GetProperty("end").GetInt64()-partial.GetProperty("start").GetInt64()==241,"Session-only timeline was cut off");
        await using(var earlier=owner.CreateCommand($$$"""
            UPDATE gc.mission_batches SET started_at={{{start-4}}} WHERE mission_id='{{{session}}}' AND stream='session'
            """))await earlier.ExecuteNonQueryAsync();
        var shifted=await Get(run);
        Check(shifted.GetProperty("history")[0].GetProperty("from").GetDouble()==4 &&
            shifted.GetProperty("phases")[0].GetProperty("at").GetDouble()==24 &&
            (await Get(run+"/log?from=10&until=12")).GetProperty("items").GetArrayLength()==150,
            "Events before history did not align");
        var player=(await Get(Root+$"players?days=7&server={server}&session={session}"))[0];
        Check(player.GetProperty("seconds").GetDouble()==40 && player.GetProperty("kills").GetInt32()==2,"Player double-counted");
        Check(player.GetProperty("platform").GetString()=="unknown","Missing Steam is not console evidence");
        await using(var past=owner.CreateCommand($$$"""
            INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records)
              VALUES ('{{{server}}}','33333333-3333-3333-3333-333333333334','stats',1,'{}','Everon',{{{start-864000}}},true,true,0);
            INSERT INTO gc.mission_players(server_id,mission_id,revision,identity,name,counters)
              VALUES ('{{{server}}}','33333333-3333-3333-3333-333333333334',1,'ASPEN-A','Former name','{}'),
                     ('{{{server}}}','{{{session}}}',1,'aspen-b','Operator','{"playSeconds":15}');
            UPDATE gc.mission_players SET platform=CASE WHEN identity='aspen-a' THEN 'psn' ELSE 'xbox' END
              WHERE mission_id='{{{session}}}';
            """)) await past.ExecuteNonQueryAsync();
        await using(var posted=owner.CreateCommand(ReportedFixtures.Posted(Guid.Parse(server))))await posted.ExecuteNonQueryAsync();
        var trends=await Get(Root+"overview?days=1");
        var appearances=await Get(Root+"players?days=1");
        Check(trends.GetProperty("uniquePlayers").GetInt32()==2 && trends.GetProperty("newPlayers").GetInt32()==1 &&
            appearances.GetArrayLength()==2 && appearances[0].GetProperty("first_seen").GetInt64()==start-864000 &&
            appearances[0].GetProperty("appearances").GetArrayLength()==1,"Historical players, renames and duplicate names");
        Check(appearances[0].GetProperty("platform").GetString()=="psn" &&
            appearances[1].GetProperty("platform").GetString()=="xbox","Console families and per-identity attribution");
        await PlayerTimelineChecks.Run(guest,member,siteAdmin,owner);
        var accounts=await Get(Root+"review/accounts?search=Test12");
        var account=accounts.GetProperty("rows")[0];
        var id=account.GetProperty("id").GetGuid();
        var url=$"/api/admin/accounts/{id}/moderation";
        var action=new {action="hide",expectedStatus="active",revision=account.GetProperty("revision").GetString(),reason="Quality check"};
        Check((await siteAdmin.PostAsJsonAsync(url,action)).StatusCode==HttpStatusCode.BadRequest,"Account CSRF");
        var media=(await Get(Root+"review/media?filter=visible")).GetProperty("rows")[0];
        var post=media.GetProperty("id").GetGuid();
        var change=new {action="hide",revision=media.GetProperty("revision").GetString(),files=media.GetProperty("files").GetInt32(),reason="Moderation test"};
        var target=Root+"media/"+post;
        Check((await siteAdmin.PostAsJsonAsync(target,change)).StatusCode==HttpStatusCode.BadRequest,"Media CSRF");
        const string comments="/api/catalog/33333333-3333-3333-3333-333333333333/reviews/comments";
        var comment=(await Get(comments)).GetProperty("items")[0];
        var removeComment=comments+"/"+comment.GetProperty("id").GetGuid();
        Check(comment.GetProperty("canRemove").GetBoolean() && comment.GetProperty("name").GetString()=="Anonymous" &&
            (await siteAdmin.DeleteAsync(comments.Replace("/comments","/moderation/")+comment.GetProperty("id").GetGuid())).StatusCode==HttpStatusCode.BadRequest &&
            (await siteAdmin.DeleteAsync(removeComment)).StatusCode==HttpStatusCode.BadRequest,"Comment moderation CSRF");
        siteAdmin.DefaultRequestHeaders.Add("X-CSRF-TOKEN",(await Get("/api/auth/csrf")).GetProperty("token").GetString());
        Check((await siteAdmin.DeleteAsync(removeComment)).StatusCode==HttpStatusCode.NoContent &&
            (await Get(comments)).GetProperty("items").GetArrayLength()==1 &&
            (await Get(Root+"review/activity?filter=missions")).GetProperty("rows").EnumerateArray()
                .Any(r=>r.GetProperty("action").GetString()=="Removed comment" && r.GetProperty("account").ValueKind==JsonValueKind.Null),
            "Comment moderation and audit");
        Check((await siteAdmin.PostAsJsonAsync($"/api/admin/accounts/{accounts.GetProperty("self").GetGuid()}/moderation",action)).StatusCode==HttpStatusCode.BadRequest,"Self moderation");
        Check((await siteAdmin.PostAsJsonAsync(url,action)).StatusCode==HttpStatusCode.NoContent &&
            (await siteAdmin.PostAsJsonAsync(url,action)).StatusCode==HttpStatusCode.Conflict,"Stale account action");
        Check((await siteAdmin.PostAsJsonAsync(url,new {action="sign-out",expectedStatus="hidden"})).StatusCode==HttpStatusCode.NoContent &&
            (await member.GetAsync("/api/me")).StatusCode==HttpStatusCode.Unauthorized,"Session was not revoked");
        Check((await siteAdmin.PostAsJsonAsync(target,change)).StatusCode==HttpStatusCode.NoContent &&
            (await siteAdmin.PostAsJsonAsync(target,change)).StatusCode==HttpStatusCode.Conflict,"Media revision");
        async Task<bool> Visible()
        {
            await using var q=web.CreateCommand("SELECT EXISTS(SELECT FROM gc.media_gallery WHERE id=$1)");
            q.Parameters.AddWithValue(post);return await q.ExecuteScalarAsync() is true;
        }
        Check(!await Visible(),"Hidden media still visible");
        var hidden=(await Get(Root+"review/media?filter=hidden&id="+post)).GetProperty("rows")[0];
        Check((await siteAdmin.PostAsJsonAsync(target,new {action="restore",revision=hidden.GetProperty("revision").GetString(),files=1})).StatusCode==HttpStatusCode.NoContent &&
            await Visible(),"Restore did not reinstate the post");
        Check((await Get(Root+"review/activity?search=Quality")).GetProperty("rows").GetArrayLength()==1 &&
            (await Get(Root+"review/activity?filter=media")).GetProperty("rows").GetArrayLength()>=2,"Activity history");
        await using(var group=owner.CreateCommand("""
            INSERT INTO gc.media_posts(creator_id,provider,remote_id,message_id,kind,title,published_at)
            SELECT c.id,'discord',remote,'778899','photo','Group test',now() FROM gc.media_creators c
            CROSS JOIN (VALUES ('700008'),('700009')) f(remote) WHERE c.guild_id='1' AND c.discord_id='11'
            """))
            Check(await group.ExecuteNonQueryAsync()==2,"Grouped media fixture");
        async Task<JsonElement> Group(string status)=>(await Get(Root+"review/media?search=Group%20test&filter="+status)).GetProperty("rows");
        var groupRows=await Group("visible");
        Check(groupRows.GetArrayLength()==2 && groupRows[0].GetProperty("files").GetInt32()==2,"Missing attachment");
        async Task<HttpStatusCode> Apply(JsonElement item,string op,int files=2,HttpClient? client=null)=>(await (client??siteAdmin).PostAsJsonAsync(
            Root+"media/"+item.GetProperty("id").GetGuid(),new {action=op,revision=item.GetProperty("revision").GetString(),files,reason="Grouped test"})).StatusCode;
        Check(await Apply(groupRows[0],"remove",1)==HttpStatusCode.Conflict,"Attachment count must match");
        Check(await Apply(groupRows[0],"hide")==HttpStatusCode.NoContent && (await Group("visible")).GetArrayLength()==0 &&
            await Apply((await Group("hidden"))[0],"restore")==HttpStatusCode.NoContent,"Grouped visibility");
        Check(await Apply(groupRows[0],"remove")==HttpStatusCode.Conflict &&
            await Apply((await Group("visible"))[0],"hide",client:staff)==HttpStatusCode.NoContent &&
            await Apply((await Group("hidden"))[0],"restore",client:staff)==HttpStatusCode.Forbidden &&
            await Apply((await Group("hidden"))[0],"remove",client:staff)==HttpStatusCode.NoContent,"Stale removal or hidden group removal");
        await using(var removed=owner.CreateCommand("""
            SELECT (SELECT count(*) FROM gc.media_posts WHERE message_id='778899' AND removed_at IS NOT NULL)=2
                AND (SELECT count(*) FROM gc.media_deletions WHERE message_id='778899')=1
                AND EXISTS(SELECT FROM gc.media_actions WHERE action='remove' AND reason='Grouped test')
            """))
            Check(await removed.ExecuteScalarAsync() is true,"Grouped deletion and audit must commit together");
        discord.CanAdmin=false;
        Check((await siteAdmin.PostAsJsonAsync(url,new {action="restore",expectedStatus="hidden"})).StatusCode==HttpStatusCode.Forbidden,"Stale write grant");
        Check(!(await Get("/api/navigation")).EnumerateArray().Any(p=>p.GetProperty("href").GetString()=="/admin"),"Revoked admin link");
        Console.WriteLine("PASS admin role cache, account moderation, sign-out, reversible media, audit, session stats, aligned frames, log pagination and download");
    }
}
