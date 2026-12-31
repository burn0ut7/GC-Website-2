using GC.Infrastructure;
using Npgsql;

namespace GC.Web;

// All three callers present an authenticated identity, never a player name or a session ID.
internal static class MissionReviews
{
    internal sealed record Summary(int Up, int Down, string State, string? Mine);
    internal sealed record Result(string Title, Summary Summary, bool Created);
    internal static bool Valid(string? vote) => vote is "up" or "down";

    internal static Task<Result?> Website(NpgsqlDataSource db, Guid id, Guid? user, string? vote, CancellationToken ct)
        => Review(db, id, "website", user ?? Guid.Empty, vote, ct);

    internal static Task<Result?> Discord(NpgsqlDataSource db, Guid id, ulong user, string? vote, CancellationToken ct)
        => Review(db, id, "discord", user.ToString(), vote, ct);

    internal static async Task<Result?> Game(NpgsqlDataSource db, string scenario, string steam, string? vote, CancellationToken ct)
    {
        if (!SteamAccounts.ValidId(steam) || scenario is not { Length:16 } || !scenario.All(Uri.IsHexDigit)) return null;
        // Reforger supplies the server's mission header GUID. Renames and replays retain it.
        await using var find = db.CreateCommand("""
            SELECT id FROM gc.catalog_missions WHERE listed AND scenario_guid=$1
            ORDER BY available DESC,id LIMIT 1
            """);
        find.Parameters.AddWithValue(scenario.ToUpperInvariant());
        if (await find.ExecuteScalarAsync(ct) is not Guid id) return null;
        return await Review(db, id, "game", steam, vote, ct);
    }

    static async Task<Result?> Review(NpgsqlDataSource db, Guid id, string source, object subject, string? vote, CancellationToken ct)
    {
        if (vote != null && !Valid(vote)) throw new ArgumentOutOfRangeException(nameof(vote));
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
                       u.moderation_state IN ('active','hidden') AS allowed, d.subject IS NOT NULL AS discord
                FROM gc.users u
                LEFT JOIN gc.external_identities d ON d.user_id=u.id AND d.provider='discord'
                LEFT JOIN gc.external_identities s ON s.user_id=u.id AND s.provider='steam'
                WHERE {lookup}
            )
            """;
        var created = false;
        if (vote != null)
        {
            await using var save = db.CreateCommand(scope + """

                INSERT INTO gc.mission_reviews(catalog_id,scenario_guid,user_id,steam_id,positive,source)
                SELECT m.id,m.scenario,a.user_id,a.steam_id,$3,$4 FROM mission m CROSS JOIN account a
                WHERE a.allowed AND a.discord AND a.steam_id IS NOT NULL
                ON CONFLICT DO NOTHING
                """);
            save.Parameters.AddWithValue(id);
            save.Parameters.AddWithValue(subject);
            save.Parameters.AddWithValue(vote == "up");
            save.Parameters.AddWithValue(source);
            created = await save.ExecuteNonQueryAsync(ct) == 1;
        }

        // A separate statement also sees the winning row after a simultaneous insert.
        // A transferred Steam link blocks a second vote without revealing the first owner's choice.
        await using var read = db.CreateCommand(scope + """

            SELECT m.name, totals.up, totals.down, a.allowed, a.discord, a.steam_id,
                   totals.mine, totals.used
            FROM mission m LEFT JOIN account a ON true
            CROSS JOIN LATERAL (
                SELECT count(*) FILTER (WHERE positive)::int AS up,
                       count(*) FILTER (WHERE NOT positive)::int AS down,
                       bool_or(positive) FILTER (WHERE r.user_id=a.user_id) AS mine,
                       coalesce(bool_or(r.steam_id=a.steam_id),false) AS used
                FROM gc.mission_reviews r WHERE r.catalog_id=m.id OR r.scenario_guid=m.scenario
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
        return new(row.GetString(0),new(row.GetInt32(1),row.GetInt32(2),state,mine),created);
    }
}
