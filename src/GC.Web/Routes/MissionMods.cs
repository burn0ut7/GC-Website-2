using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;

namespace GC.Web;

internal sealed class MissionMods(IHttpClientFactory clients, IMemoryCache cache)
{
    internal sealed record Mod(string Id, string Name);
    private sealed record Release(Mod[] Mods, bool Complete);
    private readonly SemaphoreSlim downloads = new(4);
    private static readonly HashSet<string> Vanilla = ["5614BBCCBB55ED1C","58D0FB3206B6F859","6566A2D70498DA6B"];

    public async Task<IResult> List(NpgsqlDataSource db, Guid mission, CancellationToken ct)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var labels = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        await using (var query = db.CreateCommand("""
            SELECT metadata->'data'->'requiredAddonIds', metadata->'repositoryFacts'->>'ownerId',
                   metadata->'repositoryFacts'->'terrain'->>'addonId', repository,
                   CASE WHEN metadata->'data'->>'addonCoverage'='editorCapture'
                        THEN metadata->'data'->'capturedAddonIds' END,
                   metadata->'repositoryFacts'->'packDependencies',
                   metadata->'data'->'generated'->'loadedAddons'
            FROM gc.catalog_missions WHERE id=$1
            """))
        {
            query.Parameters.AddWithValue(mission);
            await using var row = await query.ExecuteReaderAsync(ct);
            if (!await row.ReadAsync(ct)) return Results.NotFound();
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
        }
        var releases = await Task.WhenAll(roots.Where(ValidId).Select(id => id.ToUpperInvariant())
            .Where(id => !Vanilla.Contains(id)).Select(id => Resolve(id, ct)));
        var mods = releases.SelectMany(r => r.Mods).Where(m => !Vanilla.Contains(m.Id))
            .GroupBy(m => m.Id).Select(g => g.FirstOrDefault(m => m.Name != m.Id) ?? g.First())
            .Select(m => m.Name == m.Id && labels.TryGetValue(m.Id, out var label) ? new Mod(m.Id,label) : m)
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase);
        return Results.Ok(new { mods, complete = releases.All(r => r.Complete) });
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
            return cache.Set(key, result, TimeSpan.FromMinutes(result.Complete ? 10 : 1));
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
        var result = new List<Mod> { new(id, asset.GetProperty("name").GetString()!) };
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
