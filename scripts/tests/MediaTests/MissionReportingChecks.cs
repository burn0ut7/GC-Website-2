using GC.Infrastructure;
using Npgsql;

internal static class MissionReportingChecks
{
    // Exercise the importer grants and the web role, including events arriving before
    // launch confirmation. Change the arrival order without changing any source rows.
    internal static async Task Run(NpgsqlDataSource db,NpgsqlDataSource owner,NpgsqlDataSource worker)
    {
        var host=Guid.NewGuid();
        var catalog="11111111-1111-1111-1111-111111111111";
        async Task Write(NpgsqlDataSource connection,string sql)
        {
            await using var cmd=connection.CreateCommand(sql);
            cmd.Parameters.AddWithValue(host);
            await cmd.ExecuteNonQueryAsync();
        }
        await Write(worker,"""
            INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records)
            SELECT $1,md5('audit'||i)::uuid,'history',0,jsonb_build_object('scenarioResource','0123456789ABCDEF',
                'status','completed','phases',jsonb_build_array(jsonb_build_object('phase',CASE WHEN i=3 THEN 'BRIEFING' ELSE 'GAME' END)))::text,
                'world',1712500000+i*120,true,true,0 FROM generate_series(1,10) i
            """);
        await Write(owner,$$$"""
            INSERT INTO gc.mission_launch_requests(request_id,catalog_id,server_id,claim_id,claimed_at,finished_at,status,
                manifest,requester_identity,aar_status,aar_message,aar_thread)
            SELECT md5('launch'||i)::uuid,'{{{catalog}}}',$1,gen_random_uuid(),to_timestamp(1712499990+i*120),
                to_timestamp(1712500010+i*120),'completed',jsonb_build_object('scenario',
                    CASE WHEN i=6 THEN '{FEDCBA9876543210}Different.conf' ELSE '{0123456789ABCDEF}Example.conf' END),
                CASE WHEN i=2 THEN 'server:postgame-vote' ELSE 'manual' END,
                CASE WHEN i IN (2,4) THEN NULL WHEN i=7 THEN 'pending' WHEN i=8 THEN 'failed' ELSE 'posted' END,
                CASE WHEN i NOT IN (2,4,7,8) THEN '123' END,'shared-thread' FROM generate_series(1,9) i
            """);
        async Task Expect(string ids)
        {
            await using var cmd=db.CreateCommand("""
                SELECT string_agg(i::text,',' ORDER BY i) FROM gc.reported_missions m
                JOIN generate_series(1,10) i ON m.mission_id=md5('audit'||i)::uuid WHERE m.server_id=$1
                """);
            cmd.Parameters.AddWithValue(host);
            var actual=await cmd.ExecuteScalarAsync() as string??"";
            if(actual!=ids)throw new Exception($"Reported missions {actual}, expected {ids}");
        }
        await Expect("");
        await Write(worker,"""
            INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records)
            SELECT $1,md5('audit'||i)::uuid,'stats',1,jsonb_build_object('population',jsonb_build_array(
                jsonb_build_object('players',CASE WHEN i=5 THEN 1 ELSE 2 END),jsonb_build_object('players',0)))::text,
                'world',1712500000+i*120,true,true,0 FROM generate_series(1,10) i
            """);
        await Expect("1,2,9");
        await Write(owner,"""
            UPDATE gc.mission_launch_requests SET aar_status='posted',aar_message='456'
            WHERE server_id=$1 AND aar_status='pending'
            """);
        await Expect("1,2,7,9");
        await Write(worker,"""
            INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records)
            VALUES ($1,gen_random_uuid(),'history',0,'{"scenarioResource":"0123456789ABCDEF"}','world',1712501081,true,true,0)
            """);
        await Expect("1,2,7");
        await Write(owner,"""
            UPDATE gc.mission_launch_requests SET aar_capture_server=$1,aar_session=md5('audit9')::uuid
            WHERE server_id=$1 AND request_id=md5('launch9')::uuid
            """);
        await Expect("1,2,7,9");
        var audit=await MissionReporting.Audit(db,default);
        if(audit.GetProperty("excluded").GetInt32()<7)throw new Exception("Audit lost unreported missions");
        Console.WriteLine("PASS minimum population, GAME, confirmed posts, votes, late evidence, quiet, missing and ambiguous launches");
    }
}
