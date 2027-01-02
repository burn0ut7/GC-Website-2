using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace GC.Infrastructure;

// Read-only, scoped to the administrator workspace. Public catalog counts use their
// own definition of a play. Here interrupted and unmatched runs matter, too.
public static class AdminStatistics
{
    private const string Period = """
        SELECT b.server_id,b.mission_id,min(b.started_at) started_at
        FROM gc.mission_batches b
        WHERE b.started_at >= $1 AND b.started_at <= $2
          AND NOT EXISTS(SELECT FROM gc.deleted_sessions x WHERE x.server_id=b.server_id AND x.mission_id=b.mission_id)
        GROUP BY b.server_id,b.mission_id
        """;

    private const string Session = """
        SELECT b.server_id,b.mission_id,min(b.started_at) started_at
        FROM gc.mission_batches b
        WHERE b.server_id=$1 AND b.mission_id=$2
          AND NOT EXISTS(SELECT FROM gc.deleted_sessions x WHERE x.server_id=b.server_id AND x.mission_id=b.mission_id)
        GROUP BY b.server_id,b.mission_id
        """;

    // Cumulative snapshots are never summed across revisions. The game phase avoids
    // attributing startup/loading costs to gameplay when phase-specific samples exist.
    private static string Runs(string source) => $"""
        WITH linked AS ({MissionSessionLinks.WithSessions(source)}), runs AS (
            SELECT s.*, clocks.origin,coalesce(clocks.history,clocks.origin)-clocks.origin AS history_offset,
                coalesce(clocks.has_session,false) AS has_session,clocks.history IS NOT NULL AS has_history,
                CASE WHEN (s.metadata->'gamePerformance'->>'samples')::int>0 THEN 'gamePerformance'
                     ELSE 'sessionPerformance' END AS perf,
                greatest(clocks.origin,clocks.last_event,nullif(s.metadata->>'endedAt','0')::bigint,
                    coalesce(clocks.history,clocks.origin) +
                    ceil(coalesce((s.metadata->>'observedSeconds')::float8,
                        (s.metadata->>'durationSeconds')::float8,0))::bigint) AS ended
            FROM linked s CROSS JOIN LATERAL (
                SELECT min(started_at) origin,min(started_at) FILTER(WHERE stream='history') history,
                    bool_or(stream='session') has_session,max(started_at+ceil(last_seconds)::bigint) last_event
                FROM gc.mission_batches b WHERE b.server_id=s.server_id AND b.mission_id=s.mission_id
            ) clocks
        )
        SELECT s.server_id,s.mission_id,s.origin,s.ended,s.catalog_id,
            jsonb_build_object(
                'server',s.server_id,'session',s.mission_id,'start',s.origin,'end',s.ended,
                'historyOffset',s.history_offset,'source',CASE WHEN s.has_session THEN 'session'
                    WHEN s.has_history THEN 'history' ELSE 'stats' END,
                'mission',m.id,'name',coalesce(nullif(s.metadata->>'missionName',''),m.name,nullif(s.world_resource,''),'Unnamed session'),
                'map',coalesce(nullif(m.metadata->'data'->>'map',''),nullif(regexp_replace(s.world_resource,'^.*[/\\]',''),'')),
                'link',s.link_status,'status',coalesce(s.play_status,'incomplete'),'outcome',coalesce(s.metadata->>'outcomeLabel',s.metadata->>'outcome'),
                'players',p.players,'seconds',p.seconds,'deaths',p.deaths,'kills',p.kills,
                'peak',s.metadata->'sessionPerformance'->'peakSampledPlayers','ai',s.metadata->'sessionPerformance'->'peakSampledActiveAI',
                'game',s.perf='gamePerformance','samples',f.stats->'samples',
                'fps',CASE WHEN (f.stats->>'samples')::int>0 THEN f.stats->'meanSampleFps' END,
                'min',CASE WHEN (f.stats->>'samples')::int>0 THEN f.stats->'minimumSampleFps' END,
                'low',f.stats->'samplesBelow15Fps','gap',f.stats->'largestSampleGapSeconds',
                'frame',engine.slowest,'spikes',engine.spikes,'errors',engine.errors,
                'counted',coalesce(a.counted,false),'reachedGame',coalesce(a.reached_game,false),
                'peakPlayers',coalesce(a.peak,0),'launch',coalesce(a.source,'unmatched'),
                'weekendOverride',coalesce(a.protected AND NOT a.qualified,false),
                'logs',CASE WHEN l.log_id IS NOT NULL THEN jsonb_build_object(
                    'available',l.available,'expires',l.expires_at,'bytes',l.zip_bytes,'files',l.file_count,
                    'missions',l.missions,'warnings',l.warnings,'errors',l.errors,'crash',l.crash_log,
                    'disconnects',drops.total,'flagged',drops.flagged) END,
                'recording',replay.recording_id) AS detail
        FROM runs s LEFT JOIN gc.catalog_missions m ON m.id=s.catalog_id AND m.listed
        LEFT JOIN gc.mission_reporting a ON a.server_id=s.server_id AND a.mission_id=s.mission_id
        LEFT JOIN gc.mission_log_links l ON l.server_id=s.server_id AND l.mission_id=s.mission_id
        LEFT JOIN LATERAL (
            SELECT count(*) AS total,count(*) FILTER(WHERE d.flagged) AS flagged
            FROM gc.server_disconnects d WHERE d.server_id=l.server_id AND d.log_id=l.log_id
              AND (l.since IS NULL OR d.observed_at>=l.since) AND (l.until IS NULL OR d.observed_at<l.until)
        ) drops ON true
        CROSS JOIN LATERAL(SELECT s.metadata->s.perf AS stats) f
        LEFT JOIN LATERAL (
            SELECT nullif(count(*),0) players,sum((c->>'playSeconds')::float8) seconds,
                   sum((c->>'deaths')::bigint) deaths,sum((c->>'kills')::bigint) kills
            FROM (SELECT counters::jsonb c FROM gc.mission_players WHERE server_id=s.server_id AND mission_id=s.mission_id) rows
        ) p ON true
        LEFT JOIN LATERAL (
            SELECT max(maximum_ms) slowest,nullif(count(*) FILTER(WHERE maximum_ms>=100),0) spikes,sum(errors) errors
            FROM gc.server_performance g WHERE g.server_id=s.server_id
                AND measured_at>=to_timestamp(s.origin) AND measured_at<=to_timestamp(s.ended)
        ) engine ON true
        LEFT JOIN LATERAL (
            SELECT t.recording_id FROM gc.telemetry_batches t WHERE t.server_id=s.server_id AND t.mission_id=s.mission_id
            AND t.record_count>0 ORDER BY t.recording_id LIMIT 1
        ) replay ON true
        """;

    // Collapse repeated reports before grouping players. This is the first retained
    // mission session for a game identity across hosts, independent of account linking.
    private const string FirstSession = """
        SELECT min(b.started_at) AS first_seen
        FROM gc.mission_players previous JOIN gc.mission_batches b USING(server_id,mission_id)
        WHERE lower(previous.identity)=t.identity AND EXISTS(
            SELECT FROM eligible d WHERE d.server_id=previous.server_id AND d.mission_id=previous.mission_id)
        """;

    private static readonly string SummarySql = $"""
        WITH eligible AS MATERIALIZED (SELECT * FROM gc.reported_missions),sessions AS MATERIALIZED (SELECT * FROM ({Runs(Period)}) runs WHERE $3 OR (detail->>'counted')::boolean),
        people AS MATERIALIZED (
            SELECT DISTINCT lower(p.identity) identity FROM sessions s JOIN gc.mission_players p USING(server_id,mission_id)
            WHERE p.identity<>'' AND (s.detail->>'counted')::boolean
        )
        SELECT jsonb_build_object('from',$1::bigint,'until',$2::bigint,
            'sessions',coalesce((SELECT jsonb_agg(detail ORDER BY origin DESC,server_id,mission_id) FROM sessions),'[]'::jsonb),
            'uniquePlayers',(SELECT count(*) FROM people),
            'newPlayers',(SELECT count(*) FROM people t CROSS JOIN LATERAL ({FirstSession}) first WHERE first.first_seen >= $1),
            'listedMissions',(SELECT count(*) FROM gc.catalog_missions WHERE listed),
            'intake',(SELECT jsonb_build_object('issues',count(*)) FROM gc.ingest_receipts
                WHERE status IN ('failed','rejected') AND received_at>=to_timestamp($1)),
            'host',(SELECT jsonb_build_object('at',h.checked_at,'started',h.process_started_at,'server',
                coalesce(h.server_id,CASE WHEN h.process_started_at IS NULL THEN (
                    SELECT server_id FROM (
                        (SELECT server_id,measured_at FROM gc.server_performance ORDER BY measured_at DESC LIMIT 1)
                        UNION ALL
                        (SELECT server_id,measured_at FROM gc.server_resource_samples ORDER BY measured_at DESC LIMIT 1)
                    ) recent ORDER BY measured_at DESC LIMIT 1) END),
                'mission',h.live->>'mission','phase',h.live->>'phase','players',h.live->'count','limit',coalesce(h.live->'capacity',to_jsonb(h.max_players)),
                'sampling',h.sampling,'measured',r.measured_at,'cpu',r.cpu_percent,'bytes',r.working_set_bytes,
                'receiveMbps',r.receive_mbps,'sendMbps',r.send_mbps,
                'sample',g.measured_at,'fps',g.fps,'maxMs',g.maximum_ms,'memory',g.memory_kb,'ai',g.ai,'errors',g.errors,'warnings',g.warnings)
                FROM gc.game_host_status h LEFT JOIN LATERAL (
                    SELECT * FROM gc.server_performance f WHERE f.server_id=h.server_id AND f.process_started_at=h.process_started_at
                        AND f.measured_at>=h.process_started_at-interval '1 second'
                    ORDER BY measured_at DESC LIMIT 1
                ) g ON true LEFT JOIN LATERAL (
                    SELECT * FROM gc.server_resource_samples s WHERE s.server_id=h.server_id AND s.process_started_at=h.process_started_at
                        AND s.measured_at>=h.process_started_at
                    ORDER BY measured_at DESC LIMIT 1
                ) r ON true)
        )::text
        """;

    public static async Task<JsonElement> Summary(NpgsqlDataSource db,int days,CancellationToken ct,bool includeExcluded=true)
    {
        if(days is not (1 or 7 or 30 or 90)) throw new ArgumentOutOfRangeException(nameof(days));
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await using var query=db.CreateCommand(SummarySql);
        query.CommandTimeout=12;
        query.Parameters.AddWithValue(now-86400L*days);
        query.Parameters.AddWithValue(now);
        query.Parameters.AddWithValue(includeExcluded);
        return JsonSerializer.Deserialize<JsonElement>((string)(await query.ExecuteScalarAsync(ct))!);
    }

    // An explicit all-dates inspection is paged before resolving the catalog,
    // performance samples and roster. Scan at most one latest header per search.
    public static async Task<object> Archive(NpgsqlDataSource db,string filter,string search,int offset,CancellationToken ct,bool includeExcluded=true)
    {
        const string page="""
            SELECT a.server_id,a.mission_id,a.started_at FROM gc.mission_reporting a
            LEFT JOIN gc.mission_log_links l USING(server_id,mission_id)
            WHERE ($4 OR a.counted) AND CASE $1
                WHEN '' THEN true WHEN 'counted' THEN a.counted WHEN 'excluded' THEN NOT a.counted
                WHEN 'weekend' THEN a.protected AND NOT a.qualified
                WHEN 'solo' THEN a.peak<2 WHEN 'no-game' THEN NOT a.reached_game
                WHEN 'unverified' THEN a.source NOT IN ('discord','vote')
                WHEN 'logs' THEN l.available WHEN 'crash' THEN l.crash_log
                WHEN 'flagged' THEN EXISTS(SELECT FROM gc.server_disconnects d
                    WHERE d.server_id=l.server_id AND d.log_id=l.log_id AND d.flagged
                    AND (l.since IS NULL OR d.observed_at>=l.since) AND (l.until IS NULL OR d.observed_at<l.until))
                ELSE a.source=$1 END
            AND ($2='' OR strpos(lower(concat_ws(' ',a.server_id,a.mission_id,a.scenario_path,
                (SELECT e.fields->>'missionName' FROM gc.session_edits e WHERE e.server_id=a.server_id AND e.mission_id=a.mission_id),
                (SELECT concat_ws(' ',b.header::jsonb->>'missionName',b.world) FROM gc.mission_batches b
                 WHERE b.server_id=a.server_id AND b.mission_id=a.mission_id AND b.stream='history'
                 ORDER BY b.revision DESC LIMIT 1))),lower($2))>0)
            ORDER BY a.started_at DESC,a.server_id,a.mission_id LIMIT 41 OFFSET $3
            """;
        await using var q=db.CreateCommand($"SELECT detail::text FROM ({Runs(page)}) t ORDER BY origin DESC,server_id,mission_id");
        q.CommandTimeout=12;
        q.Parameters.AddWithValue(filter);q.Parameters.AddWithValue(search);q.Parameters.AddWithValue(offset);q.Parameters.AddWithValue(includeExcluded);
        await using var r=await q.ExecuteReaderAsync(ct);
        var sessions=new List<JsonElement>();
        while(await r.ReadAsync(ct))
        {
            if(sessions.Count==40)return new {sessions,next=offset+40};
            sessions.Add(JsonSerializer.Deserialize<JsonElement>(r.GetString(0)));
        }
        return new {sessions,next=(int?)null};
    }

    public static async Task<JsonElement?> Run(NpgsqlDataSource db,Guid server,Guid mission,CancellationToken ct)
    {
        await using var query=db.CreateCommand($"SELECT detail::text FROM ({Runs(Session)}) one");
        query.Parameters.AddWithValue(server);
        query.Parameters.AddWithValue(mission);
        return await query.ExecuteScalarAsync(ct) is string json ? JsonSerializer.Deserialize<JsonElement>(json) : null;
    }

    public static async Task<JsonElement> Overlapping(NpgsqlDataSource db,Guid server,long from,long until,CancellationToken ct)
    {
        // Include runs already in progress when the hour starts. Only the latest
        // history revision or a session batch with overlapping events is needed.
        const string candidates="""
            WITH bounds AS (
                SELECT b.server_id,b.mission_id,min(b.started_at) started_at,
                    max(b.started_at+ceil(coalesce(b.last_seconds,0))::bigint) last_event,
                    max(b.revision) FILTER(WHERE b.stream='history') history
                FROM gc.mission_batches b
                WHERE b.server_id=$1 AND b.started_at<=$3
                GROUP BY b.server_id,b.mission_id
            )
            SELECT r.server_id,r.mission_id,r.started_at
            FROM bounds r LEFT JOIN gc.mission_batches h
                ON h.server_id=r.server_id AND h.mission_id=r.mission_id AND h.stream='history' AND h.revision=r.history
            WHERE (r.last_event>=$2 OR greatest((h.header::jsonb->>'endedAt')::bigint,
                  h.started_at+ceil(coalesce(h.header::jsonb->>'observedSeconds',h.header::jsonb->>'durationSeconds')::float8)::bigint)>=$2)
              AND NOT EXISTS(SELECT FROM gc.deleted_sessions x WHERE x.server_id=r.server_id AND x.mission_id=r.mission_id)
            """;
        await using var query=db.CreateCommand($"""
            SELECT coalesce(jsonb_agg(jsonb_build_object('server',server_id,'session',mission_id,'start',origin,
                'end',ended,'name',detail->>'name') ORDER BY origin),'[]')::text
            FROM ({Runs(candidates)}) t WHERE origin<=$3 AND ended>=$2
            """);
        query.Parameters.AddWithValue(server);query.Parameters.AddWithValue(from);query.Parameters.AddWithValue(until);
        query.CommandTimeout=8;
        return JsonSerializer.Deserialize<JsonElement>((string)(await query.ExecuteScalarAsync(ct))!);
    }

    // Calendar reports include a previous day's session if it still has recorded players.
    // Keep the latest stats clock separate from the world/session clock.
    private const string PlayerPeriod = """
        SELECT s.server_id,s.mission_id,s.started_at
        FROM (
            SELECT server_id,mission_id,min(started_at) started_at,max(revision) FILTER(WHERE stream='stats') stats
            FROM gc.mission_batches WHERE started_at<=$2 GROUP BY server_id,mission_id
        ) s LEFT JOIN gc.mission_batches b ON b.server_id=s.server_id AND b.mission_id=s.mission_id
            AND b.stream='stats' AND b.revision=s.stats
        WHERE (s.started_at>=$1 OR b.started_at+coalesce((b.header::jsonb->>'durationSeconds')::float8,0)>=$1)
          AND NOT EXISTS(SELECT FROM gc.deleted_sessions x WHERE x.server_id=s.server_id AND x.mission_id=s.mission_id)
        """;

    public static async Task<JsonElement> Players(NpgsqlDataSource db,int days,Guid? server,Guid? session,CancellationToken ct,
        long? since=null,bool includeExcluded=true)
    {
        if(days is not (1 or 7 or 30 or 90) || server.HasValue!=session.HasValue || (server.HasValue && since.HasValue))
            throw new ArgumentException();
        var source=server.HasValue ? Session : since.HasValue ? PlayerPeriod : Period;
        // A player may change roles many times without disconnecting. Merge touching
        // ranges first. A legacy appearance has no duration and cannot imply concurrency.
        const string presence = """
            LEFT JOIN gc.mission_batches st ON st.server_id=s.server_id AND st.mission_id=s.mission_id
                AND st.stream='stats' AND st.revision=p.revision
            LEFT JOIN LATERAL (
                SELECT jsonb_agg(jsonb_build_array(s.server_id,lower(span),upper(span)) ORDER BY lower(span)) spans,
                    min(lower(span)) first_at,max(upper(span)) last_at
                FROM unnest((
                    SELECT range_agg(int8range(st.started_at+floor(a)::bigint,st.started_at+ceil(b)::bigint,'[)'))
                    FROM (
                        SELECT (item->>'fromSeconds')::float8 a,(item->>'untilSeconds')::float8 b
                        FROM jsonb_array_elements(nullif(p.details->'assignments','null')) AS items(item)
                    ) periods WHERE st.started_at IS NOT NULL AND a>=0 AND b>a
                )) span
            ) activity ON true
            """;
        await using var query=db.CreateCommand($"""
            WITH eligible AS MATERIALIZED (SELECT * FROM gc.reported_missions),sessions AS ({source}), appearances AS MATERIALIZED (
                SELECT s.server_id,s.mission_id,s.started_at,p.name,lower(p.identity) AS identity,p.platform,p.counters::jsonb c,p.longest_kill_metres
                    {(since.HasValue?",activity.spans,activity.first_at":"")}
                FROM sessions s JOIN gc.mission_players p USING(server_id,mission_id)
                {(server.HasValue && includeExcluded?"":"JOIN eligible USING(server_id,mission_id)")}
                {(since.HasValue?presence:"")}
                WHERE p.identity<>''
                    {(since.HasValue?"AND (activity.last_at>$1 OR (activity.spans IS NULL AND s.started_at>=$1))":"")}
            ), totals AS (
                SELECT identity,(array_agg(name ORDER BY started_at DESC,server_id,mission_id))[1] AS name,
                    (array_agg(platform ORDER BY started_at DESC,server_id,mission_id) FILTER(WHERE platform IS NOT NULL))[1] AS platform,
                    count(*) AS sessions,max({(since.HasValue?"coalesce(first_at,started_at)":"started_at")}) AS last_seen,
                    array_agg(DISTINCT started_at ORDER BY started_at) AS appearances,
                    {(since.HasValue ? """
                    jsonb_agg(coalesce(spans,jsonb_build_array(jsonb_build_array(server_id,started_at,started_at))) ORDER BY started_at) AS periods,
                    min(coalesce(first_at,started_at)) AS first_at,
                    """ : "")}
                    sum((c->>'playSeconds')::float8) AS seconds,sum((c->>'kills')::bigint) AS kills,
                    sum((c->>'aiKills')::bigint) AS ai,sum((c->>'teamKills')::bigint) AS friendly,
                    sum((c->>'deaths')::bigint) AS deaths,sum((c->>'shots')::bigint) AS shots,
                    sum((c->>'bandagesOthers')::bigint) AS aid,sum((c->>'leaderMissions')::bigint) AS led,
                    sum((c->>'commanderMissions')::bigint) AS commanded,
                    sum((c->>'walkMetres')::float8) AS walked,sum((c->>'driveMetres')::float8) AS driven,
                    sum((c->>'pilotMetres')::float8) AS flown,max(longest_kill_metres) AS longest,
                    (array_agg(json_build_array(server_id,mission_id) ORDER BY longest_kill_metres DESC,
                        started_at DESC,server_id,mission_id) FILTER (WHERE longest_kill_metres>0))[1] AS longest_match
                FROM appearances GROUP BY identity
            )
            SELECT coalesce(jsonb_agg((to_jsonb(t)-'first_at') || jsonb_build_object('account',e.user_id,
                'first_seen',{(since.HasValue?"CASE WHEN first.first_seen=t.appearances[1] THEN t.first_at ELSE first.first_seen END":"first.first_seen")},'until',$3::bigint,
                'platform',coalesce(t.platform,CASE WHEN EXISTS(SELECT FROM gc.game_identity_observations o
                    WHERE o.identity=g.identity AND o.steam_id=g.steam_id AND o.from_game_server)
                    THEN 'steam' ELSE 'unknown' END))
                ORDER BY seconds DESC NULLS LAST,t.identity),'[]')::text
            FROM totals t CROSS JOIN LATERAL ({FirstSession}) first
            LEFT JOIN gc.verified_game_identities g ON g.identity::text=t.identity
            LEFT JOIN gc.external_identities e ON e.provider='steam' AND e.subject=g.steam_id
            """);
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if(server.HasValue)
        {
            query.Parameters.AddWithValue(server.Value);
            query.Parameters.AddWithValue(session!.Value);
        }
        else
        {
            query.Parameters.AddWithValue(since??(now-86400L*days));
            query.Parameters.AddWithValue(now);
        }
        query.Parameters.AddWithValue(now);
        query.CommandTimeout=12;
        return JsonSerializer.Deserialize<JsonElement>((string)(await query.ExecuteScalarAsync(ct))!);
    }
}
