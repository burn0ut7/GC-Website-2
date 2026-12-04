using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;
using NpgsqlTypes;
using GC.Infrastructure;

namespace GC.Web;

internal sealed class MissionMods(IHttpClientFactory clients, IMemoryCache cache, IServiceProvider services, ILogger<MissionMods> logger) : BackgroundService
{
    internal sealed record Mod(string Id, string Name, long? Bytes = null);
    private sealed record Pack(Mod[] Mods, bool Complete, MissionModpackSize Size);
    private sealed record Snapshot(Dictionary<Guid,Pack> Packs, Dictionary<Guid,MissionModpackSize> Sizes);
    private volatile Snapshot snapshot = new([], []);
    internal IReadOnlyDictionary<Guid,MissionModpackSize> CatalogSizes => snapshot.Sizes;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (services.GetService<NpgsqlDataSource>() is not {} db) return;
        string? revision = null;
        var refreshAt = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                var nextRevision = await MissionCatalog.BrowseRevision(db, stoppingToken);
                if (nextRevision == revision && DateTimeOffset.UtcNow < refreshAt) continue;
                var packs = await Packs(db, null, stoppingToken);
                var retry = packs.Values.Any(pack => !pack.Complete);
                if (nextRevision == revision)
                {
                    // Keep a previously verified pack available during a Workshop outage.
                    foreach (var (id, previous) in snapshot.Packs)
                        if (previous.Size.Complete && packs.TryGetValue(id, out var next) && !next.Size.Complete)
                            packs[id] = previous;
                }
                snapshot = new(packs, packs.ToDictionary(pair => pair.Key, pair => pair.Value.Size));
                revision = nextRevision;
                refreshAt = DateTimeOffset.UtcNow.AddMinutes(retry ? 5 : 60);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(error, "Failed to refresh mission modpacks");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private sealed record Release(Mod[] Mods, bool Complete);
    private readonly SemaphoreSlim downloads = new(4);
    private static readonly HashSet<string> Vanilla = ["5614BBCCBB55ED1C","58D0FB3206B6F859","6566A2D70498DA6B"];

    public async Task<IResult> List(NpgsqlDataSource db, Guid mission, CancellationToken ct)
    {
        if (snapshot.Packs.TryGetValue(mission, out var cached)) return Results.Ok(cached);
        var packs = await Packs(db, [mission], ct);
        return packs.TryGetValue(mission, out var pack) ? Results.Ok(pack) : Results.NotFound();
    }

    public async Task<IResult> Sizes(NpgsqlDataSource db, Guid[] missions, CancellationToken ct)
    {
        if (missions.Length is 0 or > 200) return Results.BadRequest();
        var cached = snapshot.Sizes;
        var ids = missions.Distinct().ToArray();
        var result = ids.Where(cached.ContainsKey).ToDictionary(id => id, id => cached[id]);
        var missing = ids.Except(result.Keys).ToArray();
        if (missing.Length > 0)
            foreach (var (id, pack) in await Packs(db, missing, ct)) result[id] = pack.Size;
        return Results.Ok(result);
    }

    private async Task<Dictionary<Guid, Pack>> Packs(NpgsqlDataSource db, Guid[]? missions, CancellationToken ct)
    {
        var inputs = new Dictionary<Guid, (HashSet<string> Roots, Dictionary<string,string> Labels)>();
        await using (var query = db.CreateCommand("""
            SELECT metadata->'data'->'requiredAddonIds', metadata->'repositoryFacts'->>'ownerId',
                   metadata->'repositoryFacts'->'terrain'->>'addonId', repository,
                   CASE WHEN metadata->'data'->>'addonCoverage'='editorCapture'
                        THEN metadata->'data'->'capturedAddonIds' END,
                   metadata->'repositoryFacts'->'packDependencies',
                   metadata->'data'->'generated'->'loadedAddons', id
            FROM gc.catalog_missions WHERE CASE WHEN $1::uuid[] IS NULL THEN listed ELSE id=ANY($1) END
            """))
        {
            query.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Uuid, (object?)missions ?? DBNull.Value);
            await using var row = await query.ExecuteReaderAsync(ct);
            while (await row.ReadAsync(ct))
            {
                var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var labels = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                if (!row.IsDBNull(0)) roots.UnionWith(JsonSerializer.Deserialize<string[]>(row.GetString(0)) ?? []);
                if (!row.IsDBNull(1)) roots.Add(row.GetString(1));
                else if (row.GetString(3).Equals("Global-Conflicts-ArmA/gc-reforger-missions", StringComparison.OrdinalIgnoreCase))
                    roots.Add("62D55563549DA97C");
                if (!row.IsDBNull(2)) roots.Add(row.GetString(2));
                if (!row.IsDBNull(4)) roots.UnionWith(JsonSerializer.Deserialize<string[]>(row.GetString(4)) ?? []);
                if (!row.IsDBNull(5)) roots.UnionWith(JsonSerializer.Deserialize<string[]>(row.GetString(5)) ?? []);
                if (!row.IsDBNull(6))
                {
                    using var addons = JsonDocument.Parse(row.GetString(6));
                    foreach (var addon in addons.RootElement.EnumerateArray())
                        if (addon.TryGetProperty("guid", out var guid) && guid.GetString() is string id &&
                            addon.TryGetProperty("title", out var title) && title.GetString() is { Length: > 0 } name)
                            labels[id] = name;
                }
                inputs.Add(row.GetGuid(7), (roots, labels));
            }
        }
        var releases = new Dictionary<string, Release>();
        var pending = inputs.Values.SelectMany(input => input.Roots).Where(ValidId)
            .Select(id => id.ToUpperInvariant()).ToHashSet();
        pending.ExceptWith(Vanilla);
        while (pending.Count > 0)
        {
            var ids = pending.ToArray();
            var found = await Task.WhenAll(ids.Select(id => Resolve(id, ct)));
            pending.Clear();
            for (var i = 0; i < ids.Length; i++)
            {
                releases.Add(ids[i], found[i]);
                foreach (var mod in found[i].Mods.Skip(1)) pending.Add(mod.Id);
            }
            pending.ExceptWith(releases.Keys);
            pending.ExceptWith(Vanilla);
        }

        var packs = new Dictionary<Guid,Pack>();
        foreach (var (mission, input) in inputs)
        {
            var mods = new Dictionary<string,Mod>();
            var visited = new HashSet<string>();
            var queue = new Queue<string>(input.Roots.Select(id => id.ToUpperInvariant()));
            var complete = true;
            while (queue.TryDequeue(out var id))
            {
                if (!visited.Add(id) || Vanilla.Contains(id)) continue;
                if (!releases.TryGetValue(id, out var release)) { complete = false; continue; }
                complete &= release.Complete;
                var mod = release.Mods[0];
                if (mod.Name != id || !mods.ContainsKey(id))
                    mods[id] = mod.Name == id && input.Labels.TryGetValue(id, out var name) ? mod with { Name = name } : mod;
                foreach (var dep in release.Mods.Skip(1))
                {
                    if (Vanilla.Contains(dep.Id)) continue;
                    mods.TryAdd(dep.Id, dep);
                    queue.Enqueue(dep.Id);
                }
            }
            var sizeComplete = complete && input.Roots.Count > 0 && mods.Values.All(mod => mod.Bytes.HasValue);
            long? bytes = sizeComplete || mods.Values.Any(mod => mod.Bytes.HasValue) ? mods.Values.Sum(mod => mod.Bytes) : null;
            packs.Add(mission, new(mods.Values.OrderBy(mod => mod.Name, StringComparer.OrdinalIgnoreCase).ToArray(), complete, new(bytes, sizeComplete)));
        }
        return packs;
    }

    private async Task<Release> Resolve(string id, CancellationToken ct)
    {
        var key = ("mission-mod", id);
        if (cache.TryGetValue(key, out Release? cached)) return cached!;
        await downloads.WaitAsync(ct);
        try
        {
            if (cache.TryGetValue(key, out cached)) return cached!;
            Release result;
            try { result = new(await Fetch(id, ct), true); }
            catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or IOException or JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException or TaskCanceledException)
            {
                result = new([new(id,id)], false);
            }
            return cache.Set(key, result, TimeSpan.FromMinutes(result.Complete ? 60 : 5));
        }
        finally { downloads.Release(); }
    }

    private static bool ValidId(string id) => id.Length == 16 && id.All(Uri.IsHexDigit);

    private async Task<Mod[]> Fetch(string id, CancellationToken ct)
    {
        using var client = clients.CreateClient("reforger-workshop");
        async Task<JsonElement> Page(string suffix)
        {
            var html = await client.GetStringAsync(id + suffix, ct);
            var script = Regex.Match(html, """<script id="__NEXT_DATA__"[^>]*>(.*?)</script>""", RegexOptions.Singleline);
            if (!script.Success) throw new InvalidDataException();
            using var json = JsonDocument.Parse(script.Groups[1].Value);
            var props = json.RootElement.GetProperty("props").GetProperty("pageProps");
            if (props.GetProperty("asset").GetProperty("id").GetString() != id) throw new InvalidDataException();
            return props.Clone();
        }
        var asset = (await Page("?check=" + DateTimeOffset.UtcNow.ToUnixTimeSeconds())).GetProperty("asset");
        var result = new List<Mod> { new(id, asset.GetProperty("name").GetString()!,
            asset.TryGetProperty("currentVersionSize", out var size) && size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out var bytes) && bytes >= 0 ? bytes : null) };
        var deps = asset.GetProperty("dependencies");
        var current = asset.GetProperty("currentVersionNumber").GetString();
        var release = asset.GetProperty("versions").EnumerateArray().Single(v => v.GetProperty("published").GetBoolean() && v.GetProperty("version").GetString() == current);
        if (deps.GetArrayLength() != release.GetProperty("dependenciesCount").GetInt32()) throw new InvalidDataException();
        var names = new Dictionary<string,string>();
        foreach (var dep in deps.EnumerateArray())
        {
            var child = dep.GetProperty("asset");
            var guid = child.GetProperty("id").GetString()!;
            if (!ValidId(guid)) throw new InvalidDataException();
            names[guid.ToUpperInvariant()] = child.GetProperty("name").GetString()!;
        }
        result.AddRange(names.Select(d => new Mod(d.Key,d.Value)));
        return result.ToArray();
    }
}
