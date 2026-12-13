using System.Text.Json;
using System.Text.Encodings.Web;
using Npgsql;

namespace GC.Infrastructure;

// Shared by the startup download and older Lobby builds that fetch votes at debrief.
public sealed class GameMissionCatalog(bool localLauncher, TimeProvider clock)
{
    // JSON inside JSON. Keep quotes as backslash escapes and non-ASCII text as UTF-8.
    private static readonly JsonSerializerOptions Wire = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    public sealed record Snapshot(string Revision, DateTimeOffset BuiltAt,
        IReadOnlyDictionary<int, byte[]> Pages, string[] Ballots)
    {
        public object Candidates(int offset)
        {
            var rows = Ballots.Skip(offset).Take(25).ToArray();
            return new { version = 1, rows, nextOffset = offset + rows.Length < Ballots.Length ? offset + rows.Length : -1 };
        }
    }

    private readonly SemaphoreSlim gate = new(1);
    private readonly List<Snapshot> snapshots = [];

    public async Task<Snapshot?> Get(NpgsqlDataSource db, string? revision, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var now = clock.GetUtcNow();
            snapshots.RemoveAll(s => now - s.BuiltAt >= TimeSpan.FromMinutes(5));
            if (revision != null) return snapshots.Find(s => s.Revision == revision);
            if (snapshots.Count > 0 && now - snapshots[^1].BuiltAt < TimeSpan.FromMinutes(1))
                return snapshots[^1];
            var snapshot = await Build(db, ct);
            snapshots.Add(snapshot);
            return snapshot;
        }
        finally { gate.Release(); }
    }

    private sealed record Entry(Guid Id, string Row, string Detail, string Ballot);

    private async Task<Snapshot> Build(NpgsqlDataSource db, CancellationToken ct)
    {
        // Aggregate history once for the whole catalogue, in the same database snapshot.
        await using var query = db.CreateCommand($"""
            WITH plays AS MATERIALIZED (
                SELECT catalog_id, count(*) AS total, max(started_at) AS latest FROM gc.catalog_sessions
                WHERE metadata->>'status' IN ('running','completed') GROUP BY catalog_id
            )
            SELECT m.id, m.scenario_guid, m.scenario_path, m.name, m.description, m.tags,
                coalesce(m.metadata->'data'->>'previewResource',''), coalesce(p.total,0), p.latest,
                m.max_players, m.metadata->'data'->>'minPlayers', m.available, m.listed,
                coalesce(({MissionVoting.Eligible}) AND (NOT $3 OR lower(m.repository)=lower($4)),false),
                m.metadata->'data'->'requiredAddonIds', m.author, meta.data->>'missionType',
                labels.names, mods.names, player_range.min_players, player_range.max_players
            FROM gc.catalog_missions m LEFT JOIN plays p ON p.catalog_id=m.id
            {MissionCatalog.BrowseFields}
            {MissionCatalog.PlayerRangeFields}
            ORDER BY m.name,m.id
            """);
        MissionCatalog.AddBrowseParameters(query, []);
        query.Parameters.AddWithValue(localLauncher);
        query.Parameters.AddWithValue(MissionVoting.LocalRepository);
        var entries = new List<Entry>();
        await using var reader = await query.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var id = reader.GetGuid(0);
            var name = reader.GetString(3);
            var tags = string.Join(" · ", reader.GetFieldValue<string[]>(5));
            var available = reader.GetBoolean(11);
            var row = JsonSerializer.Serialize(new {
                id, name, maxPlayers = reader.IsDBNull(9) ? 0 : reader.GetInt32(9),
                minPlayers = !reader.IsDBNull(10) && int.TryParse(reader.GetString(10), out var min) ? min : 0,
                tags, available, listed = reader.GetBoolean(12)
            }, Wire);
            var detail = JsonSerializer.Serialize(new {
                id, name, description = reader.GetString(4), tags, available, thumbnail = reader.GetString(6),
                addons = reader.IsDBNull(14) ? "" : string.Join(", ", JsonSerializer.Deserialize<string[]>(reader.GetString(14)) ?? [])
            }, Wire);
            entries.Add(new(id, row, detail, reader.GetBoolean(13) ? MissionVoting.Card(reader) : ""));
        }

        var revision = Guid.NewGuid().ToString("N");
        var pages = new Dictionary<int, byte[]>();
        int offset = 0;
        do
        {
            int count = Math.Min(100, entries.Count - offset);
            while (true)
            {
                var batch = entries.GetRange(offset, count);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new {
                    version = 1, revision, rows = batch.Select(e => e.Row), details = batch.Select(e => e.Detail),
                    ballots = batch.Select(e => e.Ballot), nextOffset = offset + count < entries.Count ? offset + count : -1
                }, Wire);
                if (bytes.Length <= 524288)
                {
                    pages.Add(offset, bytes);
                    offset += count;
                    break;
                }
                if (count <= 1) throw new InvalidDataException("Mission exceeds snapshot transport limit");
                count /= 2;
            }
        } while (offset < entries.Count);
        return new(revision, clock.GetUtcNow(), pages,
            entries.Where(e => e.Ballot.Length > 0).OrderBy(e => e.Id).Select(e => e.Ballot).ToArray());
    }
}
