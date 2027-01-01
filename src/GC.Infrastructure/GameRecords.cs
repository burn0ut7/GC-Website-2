using System.Text.Json;
using Npgsql;

namespace GC.Infrastructure;

public static class GameRecords
{
    // A projected player row is already the latest revision for one server/session/identity.
    // Sum recorded keys only; absent measurements must stay absent.
    private const string TotalCounters = """
        (SELECT coalesce(jsonb_object_agg(key,total),'{}'::jsonb)
         FROM (SELECT key,sum(value::numeric) AS total
               FROM participants CROSS JOIN LATERAL jsonb_each_text(counters::jsonb)
               WHERE value IS NOT NULL GROUP BY key) sums)
        """;

    private static JsonElement Json(NpgsqlDataReader reader,int column) =>
        JsonSerializer.Deserialize<JsonElement>(reader.GetString(column));

    // mission_players is replaced transactionally with the newest cumulative revision.
    // Scope the lookup using the existing history index before reading assignment JSON.
    // Whole matches are selected by the statistics clock. Participation still clips time.
    private const string Appearances = """
        FROM gc.mission_players p
        JOIN gc.mission_batches b USING(server_id,mission_id,revision)
        WHERE b.stream='stats' AND lower(p.identity)=lower($1) AND (p.identity=$1 OR $4)
          AND ($2::bigint IS NULL OR b.started_at>=$2) AND ($3::bigint IS NULL OR b.started_at<$3)
          AND NOT EXISTS(SELECT FROM gc.deleted_sessions d WHERE d.server_id=p.server_id AND d.mission_id=p.mission_id)
        """;

    private static void Scope(NpgsqlCommand q,string identity,long? since,long? before)
    {
        q.Parameters.AddWithValue(identity);
        q.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Bigint,(object?)since??DBNull.Value);
        q.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Bigint,(object?)before??DBNull.Value);
        q.Parameters.AddWithValue(Guid.TryParseExact(identity,"D",out _));
    }

    public static async Task<object?> Player(NpgsqlDataSource db,string identity,CancellationToken ct,
        long? since=null,long? before=null,Guid? server=null,Guid? session=null)
    {
        // No event scan, replay decode, Discord lookup or database write on the profile path.
        await using var q=db.CreateCommand($"""
            SELECT a.name,a.server_id,a.mission_id,a.started_at,a.finished,a.source_complete,
                coalesce(nullif(e.fields->>'missionName',''),nullif(h.header::json->>'missionName',''),a.world),
                (SELECT prefs.display_name FROM gc.verified_game_identities g
                 JOIN gc.external_identities e ON e.provider='steam' AND e.subject=g.steam_id
                 JOIN gc.account_preferences prefs ON prefs.user_id=e.user_id
                 WHERE g.identity::text=lower($1)),
                a.counters,a.details,a.recorded_combat,a.identity,a.revision,a.duration
            FROM (SELECT p.name,p.server_id,p.mission_id,b.started_at,b.finished,b.source_complete,
                         b.world,p.counters,p.details,p.recorded_combat,p.identity,b.revision,
                         CASE WHEN $6::uuid IS NOT NULL THEN b.header::json->>'durationSeconds' END AS duration
                  {Appearances}
                  AND ($5::uuid IS NULL OR (p.server_id=$5 AND p.mission_id=$6::uuid))) a
            LEFT JOIN gc.session_edits e USING(server_id,mission_id)
            LEFT JOIN LATERAL (
                SELECT header FROM gc.mission_batches h
                WHERE h.server_id=a.server_id AND h.mission_id=a.mission_id AND h.stream='history'
                ORDER BY revision DESC LIMIT 1
            ) h ON true
            ORDER BY a.started_at DESC,a.server_id,a.mission_id
            """);
        Scope(q,identity,since,before);
        q.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Uuid,(object?)server??DBNull.Value);
        q.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Uuid,(object?)session??DBNull.Value);
        await using var r=await q.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess,ct);
        var stats=new PlayerService();
        string? name=null,accountName=null;
        string? recordedIdentity=null;
        int revision=0;
        double? duration=null;
        while(await r.ReadAsync(ct))
        {
            name??=r.GetString(0);
            var host=r.GetGuid(1);
            var mission=r.GetGuid(2);
            var started=r.GetInt64(3);
            var finished=r.GetBoolean(4);
            var complete=r.GetBoolean(5);
            var match=new PlayerService.Match(host,mission,started,r.GetString(6));
            accountName??=r.IsDBNull(7)?null:r.GetString(7);
            using var counters=JsonDocument.Parse(r.GetString(8));
            using var details=r.IsDBNull(9)?null:r.GetFieldValue<JsonDocument>(9);
            using var recorded=r.IsDBNull(10)?null:r.GetFieldValue<JsonDocument>(10);
            stats.Include(match,counters.RootElement,details?.RootElement??default,recorded?.RootElement??default,
                finished,complete,session.HasValue);
            if (session.HasValue)
            {
                recordedIdentity=r.GetString(11);
                revision=r.GetInt32(12);
                if (!r.IsDBNull(13) && double.TryParse(r.GetString(13),System.Globalization.CultureInfo.InvariantCulture,
                    out var span) && double.IsFinite(span)) duration=span;
            }
        }
        if (name is null && (session.HasValue || (since is null && before is null))) return null;
        await r.CloseAsync();
        var log=server is Guid hostId && session is Guid missionId && recordedIdentity!=null
            ? await PlayerLog(db,hostId,missionId,recordedIdentity,revision,duration,ct) : null;
        return stats.Result(identity,name,accountName,log);
    }

    // Hit regions are damage notifications, never additional kills or an accuracy
    // denominator. Bound the lookup to an opened mission and the requesting player.
    private static async Task<object> PlayerLog(NpgsqlDataSource db,Guid server,Guid session,string identity,
        int revision,double? duration,CancellationToken ct)
    {
        await using var q=db.CreateBatch();
        var window=new NpgsqlBatchCommand("""
            SELECT min(started_at),max(last_seconds),max(dropped_records),bool_or(finished),
                count(*)=max(revision)::bigint+1
            FROM gc.mission_batches WHERE server_id=$1 AND mission_id=$2 AND stream='session'
            """);
        var hits=new NpgsqlBatchCommand("""
            SELECT region,count(*) FILTER(WHERE actor=$3),count(*) FILTER(WHERE target=$3)
            FROM (
                SELECT actor,target,detail::json->>'hitRegion' region FROM gc.session_events
                WHERE server_id=$1 AND mission_id=$2 AND event_type='damage'
                  AND ((actor=$3 AND actor<>'') OR (target=$3 AND target<>''))
            ) hits
            WHERE region IN ('head','upperTorso','lowerTorso','leftArm','rightArm','leftLeg','rightLeg')
            GROUP BY region
            """);
        foreach (var command in new[]{window,hits})
        {
            command.Parameters.AddWithValue(server);
            command.Parameters.AddWithValue(session);
            q.BatchCommands.Add(command);
        }
        hits.Parameters.AddWithValue(identity);
        await using var r=await q.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        var stream=r.IsDBNull(0)?null:new {
            startedAt=r.GetInt64(0),through=r.IsDBNull(1)?(double?)null:r.GetDouble(1),
            dropped=r.GetInt32(2),closed=r.GetBoolean(3),continuous=r.GetBoolean(4)
        };
        await r.NextResultAsync(ct);
        var regions=new Dictionary<string,object>();
        while (await r.ReadAsync(ct)) regions[r.GetString(0)]=new {dealt=r.GetInt64(1),received=r.GetInt64(2)};
        return new {revision,duration,stream,regions};
    }

    public static async Task<object> PlayerSessions(NpgsqlDataSource db,string identity,int offset,CancellationToken ct,
        long? since=null,long? before=null,string search="",bool compact=false,string? sort=null,bool ascending=false)
    {
        var order=sort switch {
            "mission"=>"lower(title)", "kills"=>"(counters::json->>'kills')::bigint",
            "aiKills"=>"(counters::json->>'aiKills')::bigint", "deaths"=>"(counters::json->>'deaths')::bigint",
            "playSeconds"=>"(counters::json->>'playSeconds')::float8", "longestKillMetres"=>"longest_kill_metres", _=>"started_at"
        };
        var direction=ascending?"ASC":"DESC";
        // For normal browsing and counter sorts, match scenario names only on the
        // requested page. A title sort or text filter needs the full candidate set.
        var pageFirst=search.Length==0 && sort!="mission";
        var source=$"SELECT p.server_id,p.mission_id,b.started_at {Appearances}";
        if (pageFirst) source+=$" ORDER BY {order} {direction} NULLS LAST,p.server_id,p.mission_id LIMIT 51 OFFSET $6";
        await using var q=db.CreateCommand($"""
            WITH runs AS ({MissionSessionLinks.WithSessions(source)}),
            matched AS (
                SELECT p.server_id,p.mission_id,s.started_at,m.id,
                    coalesce(nullif(m.name,''),nullif(s.metadata->>'missionName',''),s.world_resource) title,
                    s.metadata->>'outcome' outcome,p.counters,CASE WHEN NOT $7 THEN p.details END details,
                    s.metadata->>'serverName' host, s.metadata->>'map' terrain,s.play_status,p.longest_kill_metres
                FROM runs s JOIN gc.mission_players p USING(server_id,mission_id)
                LEFT JOIN gc.catalog_missions m ON m.id=s.catalog_id AND m.listed
                WHERE lower(p.identity)=lower($1) AND (p.identity=$1 OR $4)
            )
            SELECT page.*,ARRAY(SELECT DISTINCT recording_id FROM gc.telemetry_batches t
                WHERE t.server_id=page.server_id AND t.mission_id=page.mission_id AND t.record_count>0
                ORDER BY recording_id LIMIT 2)
            FROM (SELECT * FROM matched
                WHERE $5='' OR strpos(lower(concat_ws(' ',title,terrain,outcome,host)),lower($5))>0
                ORDER BY {order} {direction} NULLS LAST,server_id,mission_id LIMIT 51 OFFSET {(pageFirst?"0":"$6")}) page
            ORDER BY {order} {direction} NULLS LAST,server_id,mission_id
            """);
        Scope(q,identity,since,before);
        q.Parameters.AddWithValue(search);
        q.Parameters.AddWithValue(offset);
        q.Parameters.AddWithValue(compact);
        var sessions=new List<object>();
        await using var r=await q.ExecuteReaderAsync(ct);
        while(await r.ReadAsync(ct))
        {
            if(sessions.Count==50)return new { sessions,nextOffset=(int?)(offset+50) };
            string? Value(int index)=>r.IsDBNull(index)?null:r.GetString(index);
            sessions.Add(new {serverId=r.GetGuid(0),sessionId=r.GetGuid(1),startedAt=r.GetInt64(2),
                catalogId=r.IsDBNull(3)?(Guid?)null:r.GetGuid(3),missionName=Value(4),outcome=Value(5),
                counters=Json(r,6),details=MissionDetails.Report(Value(7)),serverName=Value(8),map=Value(9),
                status=Value(10),longestKillMetres=r.IsDBNull(11)?(double?)null:r.GetDouble(11),recordings=r.GetFieldValue<Guid[]>(12)});
        }
        return new {sessions,nextOffset=(int?)null};
    }

    public static async Task<object?> Session(NpgsqlDataSource db,Guid server,Guid session,CancellationToken ct)
    {
        var summary=await Missions.Summary(db,server,session,ct);
        await using var q=db.CreateCommand($"""
            WITH participants AS (SELECT * FROM gc.mission_players WHERE server_id=$1 AND mission_id=$2)
            SELECT s.mission_id,m.id,m.name,s.started_at,s.metadata,(SELECT count(*) FROM participants),{TotalCounters},
                ARRAY(SELECT ref FROM (
                    SELECT actor AS ref FROM gc.session_events WHERE server_id=$1 AND mission_id=$2
                    UNION SELECT target FROM gc.session_events WHERE server_id=$1 AND mission_id=$2
                    UNION SELECT c->>'identity' FROM jsonb_array_elements(s.metadata->'commanders') c
                ) refs WHERE ref<>'' AND EXISTS(SELECT 1 FROM gc.mission_players known WHERE known.identity=ref)),
                (SELECT 'https://discord.com/channels/'||aar_guild||'/'||aar_thread FROM gc.mission_launch_requests
                 WHERE aar_capture_server=$1 AND aar_session=$2 AND aar_status='posted'), md5(coalesce(s.metadata::text,'')),s.play_status
            FROM (SELECT 1) anchor LEFT JOIN ({MissionSessionLinks.Query}) s ON s.server_id=$1 AND s.mission_id=$2
            LEFT JOIN gc.catalog_missions m ON m.id=s.catalog_id AND m.listed
            """);
        q.Parameters.AddWithValue(server);q.Parameters.AddWithValue(session);
        await using var r=await q.ExecuteReaderAsync(ct);await r.ReadAsync(ct);
        if(summary is null && r.IsDBNull(0) && r.GetInt64(5)==0)return null;
        return new {serverId=server,sessionId=session,catalogId=r.IsDBNull(1)?(Guid?)null:r.GetGuid(1),
            missionName=r.IsDBNull(2)?null:r.GetString(2),startedAt=r.IsDBNull(3)?(long?)null:r.GetInt64(3),
            metadata=r.IsDBNull(4)?(JsonElement?)null:Json(r,4),recordedPlayers=r.GetInt64(5),totals=Json(r,6),profileIdentities=r.GetFieldValue<string[]>(7),
            status=r.IsDBNull(10)?null:r.GetString(10),editTag=r.GetString(9),aarThreadUrl=r.IsDBNull(8)?null:r.GetString(8),summary};
    }
}
