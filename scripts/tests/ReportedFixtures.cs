// Isolated, disposable fixtures only. Exercise the real evidence trigger and a
// confirmed launch binding even when a statistics test seeds just one stream.
internal static class ReportedFixtures
{
    internal static string Posted(Guid? server=null)
    {
        var scope=server.HasValue?$"AND f.server_id='{server}'":"";
        return $$$"""
            INSERT INTO gc.catalog_missions(id,repository,scenario_guid,world_guid,scenario_path,name,author,description,tags,metadata,source_hash,listed)
            VALUES ('11111111-1111-1111-1111-111111111111','local/manual','1111AAAA2222AAAA','2222AAAA1111AAAA','path','Fixture','Test','','{}','{}','fixture',true)
            ON CONFLICT(id) DO NOTHING;
            INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records)
            SELECT f.server_id,f.mission_id,'history',0,'{"connectedPlayers":2,"phases":[{"phase":"GAME","sessionSeconds":0}]}',
                (SELECT world FROM gc.mission_batches b WHERE b.server_id=f.server_id AND b.mission_id=f.mission_id LIMIT 1),
                f.started_at,true,true,0
            FROM gc.mission_facts f WHERE history_at IS NULL {{{scope}}};
            INSERT INTO gc.mission_launch_requests(request_id,server_id,catalog_id,requester_identity,status,manifest,aar_status,
                aar_message,aar_capture_server,aar_session)
            SELECT gen_random_uuid(),f.server_id,'11111111-1111-1111-1111-111111111111','fixture','completed','{}','posted',
                '123',f.server_id,f.mission_id FROM gc.mission_facts f WHERE true {{{scope}}} ON CONFLICT DO NOTHING;
            """;
    }

    internal static string Clear(Guid server)=>$"""
        DELETE FROM gc.mission_launch_requests WHERE server_id='{server}';
        DELETE FROM gc.mission_facts WHERE server_id='{server}';
        """;
}
