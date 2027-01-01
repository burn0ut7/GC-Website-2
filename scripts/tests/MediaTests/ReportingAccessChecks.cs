using System.Net;
using System.Text.Json;
using Npgsql;

internal static class ReportingAccessChecks
{
    private static void Check(bool ok,string message)
    {
        if(!ok)throw new Exception(message);
    }

    internal static async Task Run(NpgsqlDataSource owner,HttpClient guest,HttpClient member,HttpClient staff)
    {
        var server=Guid.NewGuid();var mission=Guid.NewGuid();var recording=Guid.NewGuid();var identity=Guid.NewGuid();
        async Task Sql(string sql)
        {
            await using var q=owner.CreateCommand(sql);
            await q.ExecuteNonQueryAsync();
        }
        await Sql($$$"""
            INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records)
            VALUES ('{{{server}}}','{{{mission}}}','stats',1,'{"population":[{"players":2}]}','Everon',1797703200,true,true,0),
                ('{{{server}}}','{{{mission}}}','history',1,'{"missionName":"Audit range","phases":[{"phase":"GAME","sessionSeconds":0}]}','Everon',1797703200,true,true,0);
            INSERT INTO gc.mission_players(server_id,mission_id,revision,identity,name,counters)
                VALUES ('{{{server}}}','{{{mission}}}',1,'{{{identity}}}','ScopeMarker','{"kills":9,"playSeconds":30}');
            INSERT INTO gc.session_events(server_id,mission_id,sequence,session_seconds,event_type,actor,target,detail)
                VALUES ('{{{server}}}','{{{mission}}}',1,12,'kill','{{{identity}}}','other','{"targetKind":"player"}');
            INSERT INTO gc.ingest_receipts(server_id,stream,recording_id,revision,sha256,byte_count,archive_name,status)
                VALUES ('{{{server}}}','telemetry','{{{recording}}}',0,'fixture',1,'fixture','projected');
            INSERT INTO gc.telemetry_batches(server_id,recording_id,revision,header,from_ms,until_ms,record_count,first_sequence,closed,dropped_records,type_counts,spawned_entities,mission_id)
                VALUES ('{{{server}}}','{{{recording}}}',0,'{"world":"Everon","startedAt":1797703200}',0,1,1,1,true,0,'{}','{}','{{{mission}}}');
            INSERT INTO gc.mission_launch_requests(request_id,server_id,catalog_id,requester_identity,status,manifest,aar_capture_server,aar_session)
                VALUES(gen_random_uuid(),'{{{server}}}','11111111-1111-1111-1111-111111111111','manual','completed','{}','{{{server}}}','{{{mission}}}');
            """);
        var game="/api/session-data/game/";
        var detail=game+$"sessions/{server}/{mission}";
        var events=$"/api/session-data/missions/{server}/{mission}";
        var replay=$"/api/session-data/recordings/{server}/{recording}";
        var player=detail+"/player?identity="+identity;
        var activity=detail+"/player/activity?kind=kills&identity="+identity;
        async Task Expect(HttpClient client,string url,HttpStatusCode status)
        {
            using var response=await client.GetAsync(url);
            Check(response.StatusCode==status,$"Expected {status} on {url}, got {response.StatusCode}");
        }
        async Task Public(bool visible)
        {
            var expected=visible?HttpStatusCode.OK:HttpStatusCode.NotFound;
            foreach(var path in new[]{"/sessions/"+server+"/"+mission,"/playback?server="+server+"&recording="+recording,
                detail,detail+"?report=true",player,activity,events+"/players",events+"/events",events+"/hit-locations",replay})
                await Expect(guest,path,expected);
            await Expect(member,detail,expected);
            if(!visible)
            {
                await Expect(guest,replay+"/batches/0",HttpStatusCode.NotFound);
                await Expect(member,replay+"/batches/0",HttpStatusCode.NotFound);
            }
            var history=await guest.GetStringAsync(game+"sessions?search=Audit%20range");
            var replays=await guest.GetStringAsync("/api/session-data/recordings");
            var directory=await guest.GetStringAsync(game+"players?search=ScopeMarker");
            var leaderboard=await guest.GetStringAsync(game+"leaderboard");
            var profile=await guest.GetStringAsync(game+"player/sessions?identity="+identity);
            Check(history.Contains(mission.ToString())==visible && replays.Contains(recording.ToString())==visible &&
                directory.Contains("ScopeMarker")==visible && leaderboard.Contains("ScopeMarker")==visible &&
                profile.Contains(mission.ToString())==visible,"A public list or cached ranking used the wrong reporting scope");
        }
        await Public(false); // New weekend tests receive no exception.
        foreach(var url in new[]{detail,player,activity,replay,"/api/admin/workspace/sessions/"+server+"/"+mission})
            await Expect(staff,url,HttpStatusCode.OK);
        await Sql($"UPDATE gc.mission_launch_requests SET aar_status='posted',aar_message='123' WHERE server_id='{server}'");
        await Public(true);
        await Sql($"UPDATE gc.mission_launch_requests SET aar_status='failed',aar_message=NULL WHERE server_id='{server}'");
        await Public(false);
        await Sql($"UPDATE gc.mission_facts SET historical=true WHERE server_id='{server}'");
        await Public(true);
        await using(var raw=owner.CreateCommand($"SELECT count(*) FROM gc.mission_players WHERE server_id='{server}' AND counters::jsonb->>'kills'='9'"))
            Check((long)(await raw.ExecuteScalarAsync())! ==1,"Projection changed during a visibility transition");

        // Use independently specified UTC clocks at winter and summer boundaries.
        await using var test=owner.CreateCommand("""
            WITH expected(instant,keep) AS (VALUES
                ('2026-12-19 17:59:59Z'::timestamptz,false),('2026-12-19 18:00:00Z',true),
                ('2026-12-21 02:00:00Z',true),('2026-12-21 02:00:01Z',false),
                ('2026-06-20 17:00:00Z',true),('2026-06-22 01:00:00Z',true),
                ('2026-06-22 01:00:01Z',false),('2026-06-22 17:00:00Z',false))
            INSERT INTO gc.mission_facts(server_id,mission_id,started_at,historical,scenario)
                SELECT $1,gen_random_uuid(),extract(epoch FROM instant)::bigint,true,keep::text FROM expected;
            """);
        var historical=Guid.NewGuid();
        test.Parameters.AddWithValue(historical);
        await test.ExecuteNonQueryAsync();
        await using var check=owner.CreateCommand("""
            SELECT count(*),bool_and(counted=scenario::boolean AND NOT qualified)
                FROM gc.mission_reporting WHERE server_id=$1
            """);
        check.Parameters.AddWithValue(historical);
        await using var rows=await check.ExecuteReaderAsync();
        Check(await rows.ReadAsync() && rows.GetInt64(0)==8 && rows.GetBoolean(1),"Eastern weekend audit boundaries");
        Console.WriteLine("PASS historical Eastern window, reversible visibility, guest and member links, caches, replays and staff inspection");
    }
}
