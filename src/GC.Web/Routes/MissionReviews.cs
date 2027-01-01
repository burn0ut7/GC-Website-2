using GC.Infrastructure;
using Npgsql;
using System.Text.Json.Serialization;

namespace GC.Web;

// All three callers present an authenticated identity, never a player name or a session ID.
internal static class MissionReviews
{
    internal sealed record Summary(int Up,int Down,string State,string? Mine,int Comments=0,bool CanComment=false,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] Guid? Revision=null,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? MyComment=null,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] bool? Anonymous=null,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] bool CanEditComment=false,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] bool Deleted=false,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] bool Conflict=false);
    internal sealed record Result(string Title, Summary Summary, bool Created);
    internal const int CommentLimit=300;
    internal static string? Text(string? body) => string.IsNullOrWhiteSpace(body) ? null :
        body.ReplaceLineEndings("\n").Trim();
    internal static bool Valid(string? vote,string? comment=null,bool? anonymous=null,Guid? revision=null) =>
        (vote switch {
            "up" or "down" => revision==null,
            "comment" => revision==null && Text(comment)!=null,
            "edit-up" or "edit-down" => revision!=null && anonymous!=null,
            "delete" => revision!=null && comment==null && anonymous==null,
            _ => false
        }) &&
        (comment==null || (comment.Length<=CommentLimit &&
            !comment.Any(c=>char.IsControl(c) && c is not ('\r' or '\n' or '\t'))));

    internal static Task<Result?> Website(NpgsqlDataSource db, Guid id, Guid? user, string? vote, CancellationToken ct,
        string? comment=null,bool? anonymous=null,Guid? revision=null)
        => Review(db, id, "website", user ?? Guid.Empty, vote, ct, comment,anonymous,revision);

    internal static Task<Result?> Discord(NpgsqlDataSource db, Guid id, ulong user, string? vote, CancellationToken ct, string? comment=null)
        => Review(db, id, "discord", user.ToString(), vote, ct, comment);

    internal static async Task<Result?> Game(NpgsqlDataSource db, string scenario, string steam, string? vote, CancellationToken ct,
        string? comment=null,bool? anonymous=null,Guid? revision=null)
    {
        if (!SteamAccounts.ValidId(steam) || scenario is not { Length:16 } || !scenario.All(Uri.IsHexDigit)) return null;
        if (await Scenario(db,scenario,ct) is not Guid id) return null;
        return await Review(db, id, "game", steam, vote, ct, comment,anonymous,revision);
    }

    // Reforger supplies the server's mission header GUID. Renames and replays retain it.
    internal static async Task<Guid?> Scenario(NpgsqlDataSource db,string scenario,CancellationToken ct)
    {
        await using var find = db.CreateCommand("""
            SELECT id FROM gc.catalog_missions WHERE listed AND scenario_guid=$1
            ORDER BY available DESC,id LIMIT 1
            """);
        find.Parameters.AddWithValue(scenario.ToUpperInvariant());
        return await find.ExecuteScalarAsync(ct) as Guid?;
    }

    static async Task<Result?> Review(NpgsqlDataSource db, Guid id, string source, object subject, string? vote, CancellationToken ct,
        string? comment=null,bool? anonymous=null,Guid? revision=null)
    {
        if (vote != null && !Valid(vote,comment,anonymous,revision)) throw new ArgumentOutOfRangeException(nameof(vote));
        comment=Text(comment);
        var lookup = source switch {
            "website" => "u.id=$2",
            "discord" => "d.subject=$2",
            "game" => "s.subject=$2",
            _ => throw new ArgumentException(nameof(source))
        };
        // Resolve links and moderation in the insert itself, including on confirmation.
        var scope = $"""
            WITH mission AS (
                SELECT id,upper(nullif(scenario_guid,'')) AS scenario,name FROM gc.catalog_missions WHERE id=$1 AND listed
            ), account AS (
                SELECT u.id AS user_id,s.subject AS steam_id,
                       u.moderation_state IN ('active','hidden') AS allowed, d.subject IS NOT NULL AS discord,
                       u.moderation_state='active' AS can_publish
                FROM gc.users u
                LEFT JOIN gc.external_identities d ON d.user_id=u.id AND d.provider='discord'
                LEFT JOIN gc.external_identities s ON s.user_id=u.id AND s.provider='steam'
                WHERE {lookup}
            )
            """;
        var created = false;
        if (vote != null)
        {
            // All writers lock the parent first. A stale editor must never republish an
            // anonymous review by name, or overwrite a moderator's removal.
            await using var save = db.CreateCommand(scope + """
                , inserted AS (
                    INSERT INTO gc.mission_reviews(catalog_id,scenario_guid,user_id,steam_id,positive,source,anonymous)
                    SELECT m.id,m.scenario,a.user_id,a.steam_id,$3='up',$4,coalesce($6,false) FROM mission m CROSS JOIN account a
                    WHERE $3 IN ('up','down') AND a.allowed AND a.discord AND a.steam_id IS NOT NULL
                        AND ($5::text IS NULL OR a.can_publish)
                    ON CONFLICT DO NOTHING RETURNING catalog_id,user_id
                ), restored AS (
                    UPDATE gc.mission_reviews r SET revision=gen_random_uuid(),positive=$3='up',
                        anonymous=coalesce($6,false),source=$4,created_at=now()
                    FROM mission m,account a
                    WHERE (r.catalog_id=m.id OR r.scenario_guid=m.scenario)
                      AND r.user_id=a.user_id AND r.steam_id=a.steam_id AND a.discord AND a.allowed
                      AND r.positive IS NULL AND $3 IN ('up','down') AND ($5 IS NULL OR a.can_publish)
                      AND NOT EXISTS (SELECT FROM gc.mission_review_comments c
                          WHERE c.catalog_id=r.catalog_id AND c.user_id=r.user_id AND c.removed_by<>r.user_id)
                    RETURNING r.catalog_id,r.user_id
                ), changed AS (
                    UPDATE gc.mission_reviews r SET revision=gen_random_uuid(),
                        positive=CASE WHEN $3='delete' THEN NULL WHEN $3='comment' THEN r.positive ELSE $3='edit-up' END,
                        anonymous=CASE WHEN a.can_publish THEN coalesce($6,r.anonymous) ELSE r.anonymous END
                    FROM mission m,account a
                    WHERE (r.catalog_id=m.id OR r.scenario_guid=m.scenario)
                      AND r.user_id=a.user_id AND r.steam_id=a.steam_id AND a.discord AND a.allowed
                      AND r.positive IS NOT NULL AND (
                        ($3='comment' AND a.can_publish AND (NOT r.anonymous OR $6 IS TRUE)
                            AND r.revision=(SELECT original.revision FROM gc.mission_reviews original
                                WHERE original.catalog_id=r.catalog_id AND original.user_id=r.user_id)
                            AND NOT EXISTS(SELECT FROM gc.mission_review_comments c
                                WHERE c.catalog_id=r.catalog_id AND c.user_id=r.user_id))
                        OR (r.revision=$7 AND ($3='delete' OR ($3 IN ('edit-up','edit-down')
                            AND (a.can_publish OR $5 IS NULL)
                            AND ($5 IS NULL OR NOT EXISTS(SELECT FROM gc.mission_review_comments c
                                WHERE c.catalog_id=r.catalog_id AND c.user_id=r.user_id AND c.removed_by<>r.user_id))))))
                    RETURNING r.catalog_id,r.user_id,a.can_publish
                ), saved AS (
                    SELECT * FROM inserted UNION ALL SELECT * FROM restored
                    UNION ALL SELECT catalog_id,user_id FROM changed
                ), published AS (
                    INSERT INTO gc.mission_review_comments AS old(catalog_id,user_id,body,source)
                    SELECT catalog_id,user_id,$5,$4 FROM saved WHERE $5 IS NOT NULL
                    ON CONFLICT (catalog_id,user_id) DO UPDATE SET body=excluded.body,removed_at=NULL,removed_by=NULL,
                        id=CASE WHEN old.removed_at IS NULL THEN old.id ELSE excluded.id END,
                        anonymous_id=CASE WHEN old.removed_at IS NULL THEN old.anonymous_id ELSE excluded.anonymous_id END,
                        created_at=CASE WHEN old.removed_at IS NULL THEN old.created_at ELSE excluded.created_at END,
                        source=CASE WHEN old.removed_at IS NULL THEN old.source ELSE excluded.source END
                ), withdrawn AS (
                    UPDATE gc.mission_review_comments c SET body=NULL,removed_at=now(),removed_by=c.user_id
                    FROM changed r WHERE c.catalog_id=r.catalog_id AND c.user_id=r.user_id
                        AND $5 IS NULL AND c.removed_at IS NULL AND ($3='delete' OR r.can_publish)
                )
                SELECT EXISTS(SELECT FROM saved)
                """);
            save.Parameters.AddWithValue(id);
            save.Parameters.AddWithValue(subject);
            save.Parameters.AddWithValue(vote);
            save.Parameters.AddWithValue(source);
            save.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text,(object?)comment??DBNull.Value);
            save.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Boolean,(object?)anonymous??DBNull.Value);
            save.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Uuid,(object?)revision??DBNull.Value);
            created = await save.ExecuteScalarAsync(ct) is true;
        }

        // A separate statement also sees the winning row after a simultaneous insert.
        // A transferred Steam link blocks a second vote without revealing the first owner's choice.
        await using var read = db.CreateCommand(scope + """

            SELECT m.name, totals.up, totals.down, a.allowed, a.discord, a.steam_id,
                   totals.mine,totals.used,totals.comments,a.can_publish,totals.may_add,
                   own.revision,own.anonymous,own.body,own.writable,own.deleted
            FROM mission m LEFT JOIN account a ON true
            LEFT JOIN LATERAL (
                SELECT CASE WHEN r.positive IS NOT NULL THEN r.revision END AS revision,
                    CASE WHEN r.positive IS NOT NULL THEN r.anonymous END AS anonymous,
                    CASE WHEN c.removed_at IS NULL THEN c.body END AS body,
                    r.positive IS NOT NULL AND a.can_publish AND (c.removed_by IS NULL OR c.removed_by=r.user_id) AS writable,
                    r.positive IS NULL AS deleted
                FROM gc.mission_reviews r LEFT JOIN gc.mission_review_comments c USING(catalog_id,user_id)
                WHERE (r.catalog_id=m.id OR r.scenario_guid=m.scenario)
                    AND r.user_id=a.user_id AND r.steam_id=a.steam_id
                    AND a.discord AND a.allowed
            ) own ON true
            CROSS JOIN LATERAL (
                SELECT count(*) FILTER (WHERE positive)::int AS up,
                       count(*) FILTER (WHERE NOT positive)::int AS down,
                       bool_or(positive) FILTER (WHERE r.user_id=a.user_id) AS mine,
                       coalesce(bool_or((r.steam_id=a.steam_id OR r.user_id=a.user_id) AND
                           (r.positive IS NOT NULL OR r.steam_id<>a.steam_id OR r.user_id<>a.user_id
                            OR c.removed_by<>r.user_id)),false) AS used,
                       count(c.id) FILTER (WHERE c.removed_at IS NULL AND owner.moderation_state='active')::int AS comments,
                       coalesce(bool_or(r.steam_id=a.steam_id AND c.id IS NULL AND r.positive IS NOT NULL AND NOT r.anonymous)
                           FILTER (WHERE r.user_id=a.user_id),false) AS may_add
                FROM gc.mission_reviews r
                LEFT JOIN gc.mission_review_comments c USING(catalog_id,user_id)
                LEFT JOIN gc.users owner ON owner.id=c.user_id
                WHERE r.catalog_id=m.id OR r.scenario_guid=m.scenario
            ) totals
            """);
        read.Parameters.AddWithValue(id);
        read.Parameters.AddWithValue(subject);
        await using var row = await read.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return null;
        var state = subject is Guid user && user == Guid.Empty ? "sign_in"
            : row.IsDBNull(3) ? "link"
            : !row.GetBoolean(3) ? "restricted"
            : !row.GetBoolean(4) || row.IsDBNull(5) ? "link"
            : !row.IsDBNull(6) || row.GetBoolean(7) ? "reviewed" : "ready";
        var mine = state != "reviewed" || row.IsDBNull(6) ? null : row.GetBoolean(6) ? "up" : "down";
        var mayComment=(state=="ready" || (mine!=null && row.GetBoolean(10))) && row.GetBoolean(9);
        return new(row.GetString(0),new(row.GetInt32(1),row.GetInt32(2),state,mine,row.GetInt32(8),mayComment,
            row.IsDBNull(11)?null:row.GetGuid(11),row.IsDBNull(13)?null:row.GetString(13),
            row.IsDBNull(12)?null:row.GetBoolean(12),!row.IsDBNull(14) && row.GetBoolean(14),
            !row.IsDBNull(15) && row.GetBoolean(15)),created);
    }
}
