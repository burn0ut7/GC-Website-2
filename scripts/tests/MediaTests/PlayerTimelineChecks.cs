using System.Net;
using GC.Infrastructure;
using Npgsql;

internal static class PlayerTimelineChecks
{
    private static void Check(bool valid,string label)
    {
        if(!valid)throw new Exception(label);
    }

    internal static async Task Run(HttpClient guest,HttpClient member,HttpClient siteAdmin,NpgsqlDataSource owner)
    {
        const string root="/api/admin/workspace/players";
        var day=(DateTimeOffset.UtcNow.ToUnixTimeSeconds()/86400-2)*86400;
        var url=$"{root}/timeline?from={day}&until={day+86400}";
        Check((await guest.GetAsync(url)).StatusCode==HttpStatusCode.Unauthorized,"Anonymous timeline");
        Check((await member.GetAsync(url)).StatusCode==HttpStatusCode.Forbidden,"Member timeline");
        foreach(var range in new[]{(day,day),(day+1,day),(day-99*86400,day),(day-7*86400,day),(day,long.MaxValue)})
            Check((await siteAdmin.GetAsync($"{root}/timeline?from={range.Item1}&until={range.Item2}")).StatusCode
                ==HttpStatusCode.BadRequest,"Unbounded timeline");
        Check((await siteAdmin.GetAsync(root+"?days=7&since=0")).StatusCode==HttpStatusCode.BadRequest,"Unbounded calendar");
        var server=Guid.NewGuid();
        var other=Guid.NewGuid();
        var session=Guid.NewGuid();
        var next=Guid.NewGuid();
        var deleted=Guid.NewGuid();
        await using var seed=owner.CreateCommand($$$"""
            INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records) VALUES
              ('{{{server}}}','{{{session}}}','history',0,'{"phases":[{"phase":"GAME","sessionSeconds":0}],"missionName":"Birch","observedSeconds":20,"connectedPlayers":5}','Everon',{{{day-150}}},false,true,0),
              ('{{{server}}}','{{{session}}}','history',1,'{"scenarioResource":"{1111AAAA2222AAAA}Missions/Birch.conf","missionName":"Birch","observedSeconds":350,"connectedPlayers":0,"status":"completed"}','Everon',{{{day-150}}},true,true,0),
              ('{{{server}}}','{{{session}}}','stats',0,'{"durationSeconds":160,"population":[{"fromSeconds":0,"players":555}]}','Everon',{{{day-40}}},false,true,0),
              ('{{{server}}}','{{{session}}}','stats',1,'{"durationSeconds":200,"population":[{"fromSeconds":0,"players":3},{"fromSeconds":60,"players":5},{"fromSeconds":120,"players":0}]}','Everon',{{{day-40}}},true,true,0),
              ('{{{server}}}','{{{next}}}','history',0,'{"phases":[{"phase":"GAME","sessionSeconds":0}],"missionName":"New mission","observedSeconds":20,"connectedPlayers":4}','Unlisted',{{{day+300}}},false,true,0),
              ('{{{server}}}','{{{next}}}','history',1,'{"phases":[{"phase":"GAME","sessionSeconds":0}],"missionName":"New mission","observedSeconds":55,"connectedPlayers":7}','Unlisted',{{{day+300}}},true,true,0),
              ('{{{server}}}','{{{deleted}}}','history',0,'{"phases":[{"phase":"GAME","sessionSeconds":0}],"missionName":"Hidden","observedSeconds":10,"connectedPlayers":77}','Hidden',{{{day+21}}},true,true,0);
            INSERT INTO gc.deleted_sessions(server_id,mission_id,deleted_by) VALUES ('{{{server}}}','{{{deleted}}}',gen_random_uuid());
            INSERT INTO gc.mission_players(server_id,mission_id,revision,identity,name,counters,details,platform) VALUES
              ('{{{server}}}','{{{session}}}',1,'midnight-one','Test','{}','{"assignments":[{"fromSeconds":25,"untilSeconds":70},{"fromSeconds":65,"untilSeconds":80},{"fromSeconds":80,"untilSeconds":100}]}','xbox'),
              ('{{{server}}}','{{{session}}}',1,'midnight-two','Test','{}','{"assignments":[{"fromSeconds":1,"untilSeconds":40}]}','steam'),
              ('{{{server}}}','{{{session}}}',1,'midnight-three','Test','{}','{"assignments":[{"fromSeconds":45,"untilSeconds":70}]}','psn');
            INSERT INTO gc.server_resource_samples VALUES
              ('{{{server}}}',to_timestamp({{{day-151}}}),to_timestamp({{{day+21}}}),0,1000,88),
              ('{{{server}}}',to_timestamp({{{day-151}}}),to_timestamp({{{day+174}}}),0,1000,2),
              ('{{{server}}}',to_timestamp({{{day-151}}}),to_timestamp({{{day+184}}}),0,1000,1),
              ('{{{server}}}',to_timestamp({{{day+190}}}),to_timestamp({{{day+194}}}),0,1000,5),
              ('{{{other}}}',to_timestamp({{{day-20}}}),to_timestamp({{{day+21}}}),0,1000,99);
            INSERT INTO gc.server_performance VALUES
              ('{{{server}}}',to_timestamp({{{day-151}}}),to_timestamp({{{day+174}}}),10,10,10,10,8000,17,22,0,1,0),
              ('{{{server}}}',to_timestamp({{{day+199}}}),to_timestamp({{{day+250}}}),10,10,10,10,8000,8,22,0,1,0);
            """);
        await seed.ExecuteNonQueryAsync();
        await using(var posted=owner.CreateCommand(ReportedFixtures.Posted(server)))await posted.ExecuteNonQueryAsync();
        var response=await siteAdmin.GetAsync(url);
        response.EnsureSuccessStatusCode();
        Check(response.Headers.CacheControl?.NoStore==true,"Cacheable timeline");
        var report=(await response.Content.ReadFromJsonAsync<AdminPlayerTimeline.Report>())!;
        var track=report.Servers.Single(s=>s.Id==server);
        Check(track.Missions.Count==2 && track.Missions[0].Start==day-150 && track.Missions[0].End==day+200 &&
            track.Missions[0].MissionId==Guid.Parse("11111111-1111-1111-1111-111111111111") &&
            track.Missions[1].Session==next && track.Missions[1].MissionId==null,"Wrong clock, linked mission or deletion");
        int? Players(int seconds)=>track.Segments.SingleOrDefault(s=>s.From<=day+seconds && s.Until>day+seconds)?.Players;
        Check(Players(0)==3 && Players(19)==3 && Players(20)==5 && Players(21)==5 && Players(80)==0 && Players(159)==0 &&
            Players(160)==null,"Stats offset, double-counted revision or hidden zero");
        Check(Players(174)==2 && Players(179)==2 && Players(184)==1 && Players(187)==null && Players(194)==5 &&
            Players(212)==null && Players(250)==8 && Players(321)==4,"Host sample, process restart, gap or history fallback");
        Check(report.Servers.Single(s=>s.Id==other).Segments.Single().Players==99,"Mixed servers");
        var roster=await siteAdmin.GetFromJsonAsync<System.Text.Json.JsonElement>($"{root}?days=7&since={day}");
        var people=roster.EnumerateArray().Where(p=>p.GetProperty("identity").GetString()!.StartsWith("midnight-"))
            .OrderBy(p=>p.GetProperty("identity").GetString()).ToArray();
        Check(people.Length==2 && people[0].GetProperty("platform").GetString()=="xbox" &&
            people[1].GetProperty("first_seen").GetInt64()==day+5,"Player assigned after midnight or ended at midnight");
        var periods=people[0].GetProperty("periods")[0];
        Check(periods.GetArrayLength()==1 && periods[0][0].GetGuid()==server && periods[0][1].GetInt64()==day-15 &&
            periods[0][2].GetInt64()==day+60,"Contiguous and overlapping role assignments not merged");

        var layered=AdminPlayerTimeline.Overlay([new(3,9,5),new(12,14,6)],[new(1,17,2)]);
        Check(layered.SequenceEqual([new(1,3,2),new(3,9,5),new(9,12,2),new(12,14,6),new(14,17,2)]),
            "A lower-priority span must not bridge or mask recorded changes");
        Console.WriteLine("PASS protected player timeline, carry-in, independent stream clocks, gaps, history, host isolation and calendar membership");
    }
}
