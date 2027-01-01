using Npgsql;
using NpgsqlTypes;

namespace GC.Infrastructure;

public static class Participation
{
    public sealed record Player(string Identity, string Name, string Status, double PlaySeconds,
        double EligibleSeconds, long Sessions, double LifetimeEligible, double VotingSeconds,
        double? CurrentSeconds, bool Linked, long? LastSeen, decimal? Kills, decimal? Deaths,
        decimal? Shots, decimal? Grenades, decimal? BandagesOthers, decimal? WalkMetres,
        decimal? DriveMetres, decimal? LeaderMissions, int? StatusColor = null, double? LongestKillMetres = null);
    public sealed record Page(List<Player> Players, long Total, int? NextOffset, long PlayerCount, bool RefreshPending = false,
        IReadOnlyDictionary<string,int?>? RoleColors = null);

    // Scope display refreshes to the visible page. A status filter also needs stale
    // matches that would otherwise be hidden by their previous classification.
    public static async Task<List<string>> StaleSubjects(NpgsqlDataSource db, string guild,
        string[] visible, string? filteredSearch, DateTime since, CancellationToken ct)
    {
        await using var query = db.CreateCommand("""
            SELECT DISTINCT d.subject
            FROM gc.verified_game_identities g
            JOIN gc.external_identities s ON s.provider='steam' AND s.subject=g.steam_id
            JOIN gc.external_identities d ON d.user_id=s.user_id AND d.provider='discord'
            LEFT JOIN gc.discord_member_roles r ON r.guild_id=$1 AND r.user_id=d.user_id AND r.subject=d.subject
            WHERE (r.observed_at IS NULL OR r.observed_at < $2)
              AND (g.identity::text=ANY($3) OR ($4::text IS NOT NULL AND EXISTS (
                  SELECT FROM gc.mission_players p WHERE lower(p.identity)=g.identity::text
                    AND (strpos(lower(p.name),lower($4))>0 OR strpos(lower(p.identity),lower($4))>0)
                    AND NOT EXISTS (SELECT FROM gc.deleted_sessions x WHERE x.server_id=p.server_id AND x.mission_id=p.mission_id)
              )))
            ORDER BY d.subject LIMIT 9
            """);
        query.Parameters.AddWithValue(guild);
        query.Parameters.AddWithValue(since);
        query.Parameters.AddWithValue(visible);
        query.Parameters.AddWithValue(NpgsqlDbType.Text,(object?)filteredSearch??DBNull.Value);
        var subjects = new List<string>();
        await using var rows = await query.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct)) subjects.Add(rows.GetString(0));
        return subjects;
    }

    public static async Task<Page> Read(NpgsqlDataSource db, string guild, string? memberId, string? identity,
        long? since, long? before, string search, string? status, string? sort, bool ascending, int offset,
        int limit, CancellationToken ct, DateTime? freshSince = null, string? gmId = null, int? gmColor = null,
        bool publicDirectory = false)
    {
        var order = sort switch
        {
            "name" => "lower(name)", "status" => "status", "sessions" => "sessions",
            "lastSeen" => "last_seen", "kills" => "kills", "deaths" => "deaths", "shots" => "shots",
            "grenades" => "grenades", "bandagesOthers" => "bandages", "walkMetres" => "walk_metres",
            "longestKillMetres" => "longest_kill_metres", "driveMetres" => "drive_metres", "leaderMissions" => "leader_missions",
            "eligibleSeconds" => "eligible", "votingSeconds" => "voting", _ => "played"
        };
        // Expand assignment ranges only for the selected Steam account. For the
        // directory materialize them once, even if the planner chooses nested loops.
        // Public directory rows have no eligibility windows or live participation.
        // Constant predicates let PostgreSQL skip both sources entirely.
        var account=publicDirectory ? "WHERE FALSE" : identity==null ? "" :
            "WHERE steam_id=(SELECT steam_id FROM gc.verified_game_identities WHERE identity::text=lower($3))";
        var subject=Guid.TryParseExact(identity,"D",out _) ? "lower(p.identity)=lower($3)" :
            "($3::text IS NULL OR p.identity=$3)";
        // Filter only the requested statistics. Current roles and the rolling window
        // are always measured at query time, including when browsing past dates.
        await using var query = db.CreateCommand($"""
            WITH bounds AS (
                SELECT coalesce(to_timestamp($1::bigint),'-infinity') AS lo,
                       least(to_timestamp($2::bigint),now()) AS hi
            ), credits AS MATERIALIZED (
                SELECT steam_id,periods,voting_periods FROM gc.eligible_play {account}
            ), appearances AS (
                SELECT coalesce($3::text,p.identity) identity,p.name,b.started_at,b.server_id,b.mission_id,
                       decoded.counters AS counters,p.longest_kill_metres,
                       (decoded.counters->>'playSeconds')::float8 AS seconds,
                       {(publicDirectory?"FALSE":"TRUE")} AND NOT b.finished AND EXISTS (
                           SELECT FROM jsonb_array_elements(p.details->'assignments') a
                           WHERE (a->>'untilSeconds')::float8 >= (b.header::jsonb->>'durationSeconds')::float8 - 1
                       ) AND EXISTS (
                           SELECT FROM gc.ingest_receipts r WHERE r.server_id=b.server_id AND r.recording_id=b.mission_id
                             AND r.stream='stats' AND r.revision=b.revision AND r.received_at>now()-interval '5 minutes'
                       ) AS active,
                       CASE WHEN to_timestamp(b.started_at)>=lo
                             AND to_timestamp(b.started_at+(b.header::jsonb->>'durationSeconds')::float8)<=hi
                            THEN (decoded.counters->>'playSeconds')::float8
                            WHEN to_timestamp(b.started_at)>=hi OR to_timestamp(b.started_at+
                                (b.header::jsonb->>'durationSeconds')::float8)<=lo THEN 0
                            WHEN jsonb_array_length(p.details->'assignments')>0 THEN (
                                SELECT sum(extract(epoch FROM upper(span)-lower(span)))::float8 FROM unnest((
                                    SELECT range_agg(tstzrange(greatest(lo,ts),least(hi,te)))
                                    FROM (SELECT to_timestamp(b.started_at+(a->>'fromSeconds')::float8) ts,
                                                 to_timestamp(b.started_at+(a->>'untilSeconds')::float8) te
                                          FROM jsonb_array_elements(p.details->'assignments') a) parts
                                    -- PostgreSQL ignores NULL in greatest/least. An undated assignment
                                    -- must not expand to the entire requested (possibly unbounded) window.
                                    WHERE ts IS NOT NULL AND te IS NOT NULL AND greatest(lo,ts)<least(hi,te)
                                )) span)
                            WHEN to_timestamp(b.started_at)>=lo THEN (decoded.counters->>'playSeconds')::float8 END AS selected
                FROM gc.mission_players p JOIN gc.mission_batches b USING(server_id,mission_id,revision)
                CROSS JOIN bounds
                CROSS JOIN LATERAL (SELECT p.counters::jsonb AS counters OFFSET 0) decoded
                WHERE b.stream='stats' AND {subject}
                  AND NOT EXISTS (SELECT FROM gc.deleted_sessions d WHERE d.server_id=p.server_id AND d.mission_id=p.mission_id)
                -- Keep the date clip below the aggregates without spooling the roster.
                OFFSET 0
            ), filtered AS (
                SELECT *,CASE WHEN selected>0 OR ($1 IS NULL AND $2 IS NULL) THEN counters END AS stats
                FROM appearances
            ), people AS (
                SELECT identity,(array_agg(name ORDER BY started_at DESC,server_id,mission_id))[1] AS name,
                       coalesce(sum(selected),0) AS played,count(stats) AS sessions,
                       max(started_at) FILTER (WHERE stats IS NOT NULL) AS last_seen,
                       max(longest_kill_metres) FILTER (WHERE stats IS NOT NULL) AS longest_kill_metres,
                       sum(coalesce((stats->>'kills')::numeric,0)+coalesce((stats->>'aiKills')::numeric,0))
                           FILTER (WHERE stats->>'kills' IS NOT NULL OR stats->>'aiKills' IS NOT NULL) AS kills,
                       sum((stats->>'shots')::numeric) AS shots,sum((stats->>'leaderMissions')::numeric) AS leader_missions,
                       sum((stats->>'deaths')::numeric) AS deaths,sum((stats->>'grenades')::numeric) AS grenades,
                       sum((stats->>'walkMetres')::numeric) AS walk_metres,sum((stats->>'driveMetres')::numeric) AS drive_metres,
                       sum((stats->>'bandagesOthers')::numeric) AS bandages,
                       bool_or(strpos(lower(name),lower($4))>0) AS name_match,
                       (array_agg(seconds ORDER BY started_at DESC) FILTER (WHERE active))[1] AS current_seconds
                FROM filtered GROUP BY identity
            ), metrics AS (
                SELECT p.*,d.subject IS NOT NULL AS linked,
                    -- This is a display of Discord assignments. Only the role worker evaluates thresholds.
                    CASE WHEN d.subject IS NULL THEN 'New Guy'
                         WHEN r.subject IS NULL OR r.observed_at < $10 THEN 'Unknown'
                         WHEN NOT r.member THEN 'New Guy'
                         WHEN $11::text=ANY(r.role_ids) THEN 'Arma GM'
                         WHEN v.voter_id=ANY(r.role_ids) THEN 'Voter'
                         WHEN $6::text IS NULL THEN 'Unknown'
                         WHEN $6=ANY(r.role_ids) THEN 'Member' ELSE 'New Guy' END AS status,
                    coalesce(t.eligible,0) AS eligible,coalesce(t.lifetime,0) AS lifetime,coalesce(t.voting,0) AS voting
                FROM people p CROSS JOIN bounds
                LEFT JOIN gc.verified_game_identities g ON g.identity::text=lower(p.identity)
                LEFT JOIN gc.external_identities s ON s.provider='steam' AND s.subject=g.steam_id
                LEFT JOIN gc.external_identities d ON d.user_id=s.user_id AND d.provider='discord'
                LEFT JOIN gc.discord_member_roles r ON r.guild_id=$5 AND r.user_id=d.user_id AND r.subject=d.subject
                LEFT JOIN gc.playtime_roles v ON v.guild_id=$5
                LEFT JOIN credits e ON e.steam_id=g.steam_id
                LEFT JOIN LATERAL (
                    SELECT sum(extract(epoch FROM greatest(interval '0',least(hi,upper(span))-greatest(lo,lower(span)))))::float8 eligible,
                           sum(extract(epoch FROM upper(span)-lower(span)))::float8 lifetime,
                           (SELECT sum(extract(epoch FROM upper(v)-lower(v)))::float8
                            FROM unnest(e.voting_periods * tstzmultirange(tstzrange(now()-interval '720 hours',now()))) v) AS voting
                    FROM unnest(e.periods * tstzmultirange(tstzrange(NULL,now()))) span
                ) t ON true
            ), matches AS (
                SELECT * FROM metrics WHERE ($7::text IS NULL OR status=$7)
                  AND (name_match OR strpos(lower(identity),lower($4))>0 OR sessions::text=$4)
            )
            SELECT identity,name,status,played,eligible,sessions,lifetime,voting,current_seconds,linked,totals.n,
                   last_seen,kills,deaths,shots,grenades,bandages,walk_metres,drive_metres,leader_missions,totals.people,longest_kill_metres
            FROM (SELECT count(*) AS n,(SELECT count(*) FROM people) AS people FROM matches) totals LEFT JOIN (
                SELECT * FROM matches ORDER BY {order} {(ascending?"ASC":"DESC")} NULLS LAST,lower(name),identity LIMIT $8 OFFSET $9
            ) page ON true ORDER BY {order} {(ascending?"ASC":"DESC")} NULLS LAST,lower(name),identity
            """);
        query.Parameters.AddWithValue(NpgsqlDbType.Bigint,(object?)since??DBNull.Value);
        query.Parameters.AddWithValue(NpgsqlDbType.Bigint,(object?)before??DBNull.Value);
        query.Parameters.AddWithValue(NpgsqlDbType.Text,(object?)identity??DBNull.Value);
        query.Parameters.AddWithValue(search);
        query.Parameters.AddWithValue(guild);
        query.Parameters.AddWithValue(NpgsqlDbType.Text,(object?)memberId??DBNull.Value);
        query.Parameters.AddWithValue(NpgsqlDbType.Text,(object?)status??DBNull.Value);
        query.Parameters.AddWithValue(limit);
        query.Parameters.AddWithValue(offset);
        query.Parameters.AddWithValue(NpgsqlDbType.TimestampTz,(object?)freshSince??DBNull.Value);
        query.Parameters.AddWithValue(NpgsqlDbType.Text,(object?)gmId??DBNull.Value);
        List<Player> players = [];
        long count = 0, playerCount = 0;
        await using var rows = await query.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
        {
            decimal? Metric(int column) => rows.IsDBNull(column)?null:rows.GetDecimal(column);
            count=rows.GetInt64(10);
            playerCount=rows.GetInt64(20);
            if (!rows.IsDBNull(0)) players.Add(new(rows.GetString(0),rows.GetString(1),rows.GetString(2),
                rows.GetDouble(3),rows.GetDouble(4),rows.GetInt64(5),rows.GetDouble(6),rows.GetDouble(7),
                rows.IsDBNull(8)?null:rows.GetDouble(8),rows.GetBoolean(9),rows.IsDBNull(11)?null:rows.GetInt64(11),
                Metric(12),Metric(13),Metric(14),Metric(15),Metric(16),Metric(17),Metric(18),Metric(19),
                rows.GetString(2)=="Arma GM" ? gmColor : null,rows.IsDBNull(21)?null:rows.GetDouble(21)));
        }
        return new(players,count,offset+limit<count ? offset+limit : null,playerCount);
    }
}
