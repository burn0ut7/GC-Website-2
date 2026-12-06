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

    private const string SessionDates = """
        LEFT JOIN gc.catalog_sessions s USING(server_id,mission_id)
        LEFT JOIN gc.mission_batches b ON b.server_id=p.server_id AND b.mission_id=p.mission_id AND b.stream='stats' AND b.revision=p.revision
        """;

    public static async Task<object?> Player(NpgsqlDataSource db,string identity,CancellationToken ct)
    {
        await using var q=db.CreateCommand($"""
            WITH participants AS (SELECT * FROM gc.mission_players WHERE identity=$1)
            SELECT p.name,(SELECT count(*) FROM participants),{TotalCounters},
                (SELECT prefs.display_name FROM gc.verified_game_identities g
                 JOIN gc.external_identities e ON e.provider='steam' AND e.subject=g.steam_id
                 JOIN gc.account_preferences prefs ON prefs.user_id=e.user_id
                 WHERE g.identity::text=$1)
            FROM participants p {SessionDates}
            ORDER BY coalesce(s.started_at,b.started_at) DESC NULLS LAST,p.server_id,p.mission_id LIMIT 1
            """);
        q.Parameters.AddWithValue(identity);
        await using var r=await q.ExecuteReaderAsync(ct);
        if(!await r.ReadAsync(ct))return null;
        return new { identity,name=r.GetString(0),sessions=r.GetInt64(1),totals=Json(r,2),accountName=r.IsDBNull(3)?null:r.GetString(3) };
    }

    public static async Task<object> PlayerSessions(NpgsqlDataSource db,string identity,int offset,CancellationToken ct)
    {
        await using var q=db.CreateCommand($"""
            SELECT p.server_id,p.mission_id,coalesce(s.started_at,b.started_at) AS started,m.id,m.name,s.metadata->>'missionName',
                   s.metadata->>'outcome',p.counters,p.details,s.metadata->>'serverName'
            FROM gc.mission_players p {SessionDates}
            LEFT JOIN gc.catalog_missions m ON m.id=s.catalog_id AND m.listed
            WHERE p.identity=$1 ORDER BY started DESC NULLS LAST,p.server_id,p.mission_id LIMIT 51 OFFSET $2
            """);
        q.Parameters.AddWithValue(identity);q.Parameters.AddWithValue(offset);
        var sessions=new List<object>();
        await using var r=await q.ExecuteReaderAsync(ct);
        while(await r.ReadAsync(ct))
        {
            if(sessions.Count==50)return new { sessions,nextOffset=(int?)(offset+50) };
            sessions.Add(new {serverId=r.GetGuid(0),sessionId=r.GetGuid(1),startedAt=r.IsDBNull(2)?(long?)null:r.GetInt64(2),
                catalogId=r.IsDBNull(3)?(Guid?)null:r.GetGuid(3),missionName=r.IsDBNull(4)?r.IsDBNull(5)?null:r.GetString(5):r.GetString(4),
                outcome=r.IsDBNull(6)?null:r.GetString(6),counters=Json(r,7),details=r.IsDBNull(8)?(JsonElement?)null:Json(r,8),
                serverName=r.IsDBNull(9)?null:r.GetString(9)});
        }
        return new {sessions,nextOffset=(int?)null};
    }

    public static async Task<object> Players(NpgsqlDataSource db,string search,int offset,CancellationToken ct,string? sort=null,bool descending=false,long? since=null)
    {
        var metric = sort switch
        {
            "sessions" => "sessions", "playSeconds" => "play_seconds", "kills" => "kills",
            "aiKills" => "ai_kills", "bandagesOthers" => "bandages", _ => "lower(name)"
        };
        var ranked = sort is not (null or "name");
        await using var q=db.CreateCommand($"""
            WITH appearances AS (
                SELECT p.identity,p.name,p.server_id,p.mission_id,p.counters::jsonb AS stats,
                       coalesce(s.started_at,b.started_at) AS started
                FROM gc.mission_players p {SessionDates}
            ), people AS (
                SELECT identity,(array_agg(name ORDER BY started DESC NULLS LAST,server_id,mission_id))[1] AS name,
                       count(*) AS sessions,max(started) AS last_seen,
                       sum((stats->>'playSeconds')::numeric) AS play_seconds,
                       sum((stats->>'kills')::numeric) AS kills,sum((stats->>'aiKills')::numeric) AS ai_kills,
                       sum((stats->>'bandagesOthers')::numeric) AS bandages,
                       bool_or(strpos(lower(name),lower($1))>0) AS name_match
                FROM appearances WHERE ($3::bigint IS NULL OR started >= $3)
                GROUP BY identity
            ), standings AS (
                SELECT *,rank() OVER (ORDER BY {metric} DESC NULLS LAST) AS position,
                       {(ranked?$"max({metric}) OVER () - {metric}":"NULL::numeric")} AS gap
                FROM people
            )
            SELECT identity,name,sessions,last_seen,play_seconds,kills,ai_kills,bandages,
                   CASE WHEN {metric} IS NOT NULL THEN position END,gap,count(*) OVER ()
            FROM standings WHERE name_match OR strpos(lower(identity),lower($1))>0 OR sessions::text=$1
            ORDER BY {metric} {(descending?"DESC":"ASC")} NULLS LAST,lower(name),identity LIMIT 51 OFFSET $2
            """);
        q.Parameters.AddWithValue(search);q.Parameters.AddWithValue(offset);
        q.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Bigint,(object?)since??DBNull.Value);
        var players=new List<object>();
        long total=0;
        await using var r=await q.ExecuteReaderAsync(ct);
        decimal? Value(int index)=>r.IsDBNull(index)?null:r.GetDecimal(index);
        while(await r.ReadAsync(ct))
        {
            if(players.Count==50)return new {players,total,nextOffset=(int?)(offset+50)};
            total=r.GetInt64(10);
            players.Add(new {identity=r.GetString(0),name=r.GetString(1),sessions=r.GetInt64(2),
                lastSeen=r.IsDBNull(3)?(long?)null:r.GetInt64(3),playSeconds=Value(4),kills=Value(5),
                aiKills=Value(6),bandagesOthers=Value(7),rank=ranked&&!r.IsDBNull(8)?r.GetInt64(8):(long?)null,gap=Value(9)});
        }
        return new {players,total,nextOffset=(int?)null};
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
                 WHERE aar_capture_server=$1 AND aar_session=$2 AND aar_status='posted'), md5(coalesce(s.metadata::text,''))
            FROM (SELECT 1) anchor LEFT JOIN ({MissionSessionLinks.Query}) s ON s.server_id=$1 AND s.mission_id=$2
            LEFT JOIN gc.catalog_missions m ON m.id=s.catalog_id AND m.listed
            """);
        q.Parameters.AddWithValue(server);q.Parameters.AddWithValue(session);
        await using var r=await q.ExecuteReaderAsync(ct);await r.ReadAsync(ct);
        if(summary is null && r.IsDBNull(0) && r.GetInt64(5)==0)return null;
        return new {serverId=server,sessionId=session,catalogId=r.IsDBNull(1)?(Guid?)null:r.GetGuid(1),
            missionName=r.IsDBNull(2)?null:r.GetString(2),startedAt=r.IsDBNull(3)?(long?)null:r.GetInt64(3),
            metadata=r.IsDBNull(4)?(JsonElement?)null:Json(r,4),recordedPlayers=r.GetInt64(5),totals=Json(r,6),profileIdentities=r.GetFieldValue<string[]>(7),
            editTag=r.GetString(9),aarThreadUrl=r.IsDBNull(8)?null:r.GetString(8),summary};
    }
}
