using Npgsql;
using NpgsqlTypes;

namespace GC.Infrastructure;

public static class Participation
{
    public sealed record Player(string Identity, string Name, string Status, double PlaySeconds,
        double EligibleSeconds, long Sessions, double LifetimeEligible, double VotingSeconds,
        double? CurrentSeconds, bool Linked);
    public sealed record Page(List<Player> Players, long Total, int? NextOffset);

    public static async Task<Page> Read(NpgsqlDataSource db, string guild, string? memberId, string? identity,
        long? since, long? before, string search, string? status, string? sort, bool ascending, int offset,
        int limit, CancellationToken ct)
    {
        var order = sort switch
        {
            "name" => "lower(name)", "status" => "status", "sessions" => "sessions",
            "eligibleSeconds" => "eligible", "votingSeconds" => "voting", _ => "played"
        };
        // Filter only the requested statistics. Current roles and the rolling window
        // are always measured at query time, including when browsing past dates.
        await using var query = db.CreateCommand($"""
            WITH bounds AS (
                SELECT coalesce(to_timestamp($1::bigint),'-infinity') AS lo,
                       least(to_timestamp($2::bigint),now()) AS hi
            ), appearances AS (
                SELECT p.identity,p.name,b.started_at,b.server_id,b.mission_id,
                       (p.counters::jsonb->>'playSeconds')::float8 AS seconds,
                       NOT b.finished AND EXISTS (
                           SELECT FROM jsonb_array_elements(p.details->'assignments') a
                           WHERE (a->>'untilSeconds')::float8 >= (b.header::jsonb->>'durationSeconds')::float8 - 1
                       ) AND EXISTS (
                           SELECT FROM gc.ingest_receipts r WHERE r.server_id=b.server_id AND r.recording_id=b.mission_id
                             AND r.stream='stats' AND r.revision=b.revision AND r.received_at>now()-interval '5 minutes'
                       ) AS active,
                       CASE WHEN to_timestamp(b.started_at)>=lo
                             AND to_timestamp(b.started_at+(b.header::jsonb->>'durationSeconds')::float8)<=hi
                            THEN (p.counters::jsonb->>'playSeconds')::float8
                            WHEN to_timestamp(b.started_at)>=hi OR to_timestamp(b.started_at+
                                (b.header::jsonb->>'durationSeconds')::float8)<=lo THEN 0
                            WHEN jsonb_array_length(p.details->'assignments')>0 THEN (
                                SELECT sum(extract(epoch FROM upper(span)-lower(span)))::float8 FROM unnest((
                                    SELECT range_agg(tstzrange(greatest(lo,ts),least(hi,te)))
                                    FROM (SELECT to_timestamp(b.started_at+(a->>'fromSeconds')::float8) ts,
                                                 to_timestamp(b.started_at+(a->>'untilSeconds')::float8) te
                                          FROM jsonb_array_elements(p.details->'assignments') a) parts
                                    WHERE greatest(lo,ts)<least(hi,te)
                                )) span)
                            WHEN to_timestamp(b.started_at)>=lo THEN (p.counters::jsonb->>'playSeconds')::float8 END AS selected
                FROM gc.mission_players p JOIN gc.mission_batches b USING(server_id,mission_id,revision)
                CROSS JOIN bounds
                WHERE b.stream='stats' AND ($3::text IS NULL OR p.identity=$3)
                  AND NOT EXISTS (SELECT FROM gc.deleted_sessions d WHERE d.server_id=p.server_id AND d.mission_id=p.mission_id)
            ), people AS (
                SELECT identity,(array_agg(name ORDER BY started_at DESC,server_id,mission_id))[1] AS name,
                       coalesce(sum(selected),0) AS played,count(*) FILTER (WHERE selected>0) AS sessions,
                       (array_agg(seconds ORDER BY started_at DESC) FILTER (WHERE active))[1] AS current_seconds
                FROM appearances GROUP BY identity
                HAVING bool_or(strpos(lower(name),lower($4))>0) OR strpos(lower(identity),lower($4))>0
            ), metrics AS (
                SELECT p.*,d.subject IS NOT NULL AS linked,
                    CASE WHEN d.subject IS NULL OR NOT r.member THEN 'New Guy'
                         WHEN r.subject IS NULL OR $6::text IS NULL THEN 'Unknown'
                         WHEN NOT ($6=ANY(r.role_ids)) THEN 'New Guy'
                         WHEN v.voter_id=ANY(r.role_ids) THEN 'Voter' ELSE 'Member' END AS status,
                    coalesce(t.eligible,0) AS eligible,coalesce(t.lifetime,0) AS lifetime,coalesce(t.voting,0) AS voting
                FROM people p CROSS JOIN bounds
                LEFT JOIN gc.verified_game_identities g ON g.identity::text=lower(p.identity)
                LEFT JOIN gc.external_identities s ON s.provider='steam' AND s.subject=g.steam_id
                LEFT JOIN gc.external_identities d ON d.user_id=s.user_id AND d.provider='discord'
                LEFT JOIN gc.discord_member_roles r ON r.guild_id=$5 AND r.user_id=d.user_id AND r.subject=d.subject
                LEFT JOIN gc.playtime_roles v ON v.guild_id=$5
                LEFT JOIN gc.eligible_play e ON e.steam_id=g.steam_id
                LEFT JOIN LATERAL (
                    SELECT sum(extract(epoch FROM greatest(interval '0',least(hi,upper(span))-greatest(lo,lower(span)))))::float8 eligible,
                           sum(extract(epoch FROM upper(span)-lower(span)))::float8 lifetime,
                           sum(extract(epoch FROM greatest(interval '0',upper(span)-greatest(now()-interval '720 hours',lower(span)))))::float8 voting
                    FROM unnest(e.periods * tstzmultirange(tstzrange(NULL,now()))) span
                ) t ON true
            ), matches AS (
                SELECT * FROM metrics WHERE ($7::text IS NULL OR status=$7)
            )
            SELECT identity,name,status,played,eligible,sessions,lifetime,voting,current_seconds,linked,totals.n
            FROM (SELECT count(*) AS n FROM matches) totals LEFT JOIN (
                SELECT * FROM matches ORDER BY {order} {(ascending?"ASC":"DESC")},identity LIMIT $8 OFFSET $9
            ) page ON true ORDER BY {order} {(ascending?"ASC":"DESC")},identity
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
        List<Player> players = [];
        long count = 0;
        await using var rows = await query.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
        {
            count=rows.GetInt64(10);
            if (!rows.IsDBNull(0)) players.Add(new(rows.GetString(0),rows.GetString(1),rows.GetString(2),
                rows.GetDouble(3),rows.GetDouble(4),rows.GetInt64(5),rows.GetDouble(6),rows.GetDouble(7),
                rows.IsDBNull(8)?null:rows.GetDouble(8),rows.GetBoolean(9)));
        }
        return new(players,count,offset+limit<count ? offset+limit : null);
    }
}
