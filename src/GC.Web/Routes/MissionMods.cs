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
    private sealed record Pack(Mod[] Mods, bool Complete, MissionModpackSize Size, bool Verified = true);
    private sealed record Snapshot(Dictionary<Guid,Pack> Packs, Dictionary<Guid,MissionModpackSize> Sizes);
    private volatile Snapshot snapshot = new([], []);
    internal IReadOnlyDictionary<Guid,MissionModpackSize> CatalogSizes => snapshot.Sizes;

    internal const string CorePackId = "6B8E05204D634FA9";
    private volatile HashSet<string> configured = [];
    private sealed record WorkshopCore(HashSet<string> Ids, bool Complete);
    private volatile WorkshopCore workshopCore = new([], false);
    internal static MissionDownload? Estimate(Mod[]? mods) => mods == null ? null :
        new(mods.Length, mods.All(m=>m.Bytes.HasValue) ? mods.Sum(m=>m.Bytes) : null);

    internal sealed record Baseline(HashSet<string> Core, bool Complete, HashSet<string> Configured)
    {
        internal bool Specific(Mod m) => !Configured.Contains(m.Id) && !Core.Contains(m.Id);
        // Configured mods can still require a download for players with only the Workshop pack.
        internal MissionDownload? BeyondCore(Mod[]? mods) => !Complete ? null :
            Estimate(mods?.Where(m=>!Core.Contains(m.Id)).ToArray());
    }
    internal Baseline Shared
    {
        get { var core=workshopCore; return new(core.Ids,core.Complete,configured); }
    }

    internal Mod[]? VerifiedDependencies(Guid mission) =>
        snapshot.Packs.TryGetValue(mission, out var pack) && pack.Verified && pack.Complete ? pack.Mods : null;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (services.GetService<NpgsqlDataSource>() is not {} db) return;
        var catalog=services.GetService<ServerModCatalog>();
        string? revision = null, serverRevision = null;
        var refreshAt = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                await using (var query = db.CreateCommand("SELECT launch_mods FROM gc.game_host_status WHERE checked_at>now()-interval '2 minutes'"))
                    if (await query.ExecuteScalarAsync(stoppingToken) is string json)
                        configured = JsonSerializer.Deserialize<Dictionary<string,string>>(json)?.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
                var nextRevision = await MissionCatalog.BrowseRevision(db, stoppingToken);
                var installed=catalog?.List();
                var nextServerRevision=installed==null ? null : string.Join(',',installed.Select(m=>m.Key));
                var changed=serverRevision!=nextServerRevision;
                if (!changed && nextRevision == revision && DateTimeOffset.UtcNow < refreshAt) continue;
                var retry=await Refresh(db,installed,changed,stoppingToken);
                serverRevision=nextServerRevision;
                revision = nextRevision;
                refreshAt = DateTimeOffset.UtcNow.AddMinutes(retry ? 5 : 10);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(error, "Failed to refresh mission modpacks");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private Dictionary<string,string> installedKeys=[];
    internal async Task<bool> Refresh(NpgsqlDataSource db,ServerModCatalog.Mod[]? installed,bool changed,CancellationToken ct)
    {
        if(changed && installed!=null)
        {
            // Invalidate only releases affected by this server update, including removals.
            var keys=installed.ToDictionary(m=>m.Id,m=>m.Key);
            foreach(var id in keys.Keys.Union(installedKeys.Keys))
                if(keys.GetValueOrDefault(id)!=installedKeys.GetValueOrDefault(id))cache.Remove(("mission-mod",id));
            installedKeys=keys;
            installedReleases=ReadInstalled(installed,logger);
            // A deployment starts with an empty HTTP cache. Serve the validated server
            // release immediately while the latest Workshop versions are checked.
            var warm=await Packs(db,null,ct,localOnly:true);
            if(warm.Core?.Complete==true)Publish(warm);
        }
        var packs=await Packs(db,null,ct);
        Publish(packs);
        return packs.Core?.Complete!=true || packs.Packs.Values.Any(pack=>pack.Verified && !pack.Complete);
    }

    private sealed record Release(Mod[] Mods, bool Complete);
    private volatile Dictionary<string,Release> installedReleases=[];
    private sealed record Resolved(Dictionary<Guid,Pack> Packs, Pack? Core);

    private void Publish(Resolved result)
    {
        if(result.Core is {Complete:true} core)
            workshopCore=new(core.Mods.Select(m=>m.Id).ToHashSet(),true);
        else
            logger.LogWarning("Incomplete Workshop core dependency graph. Retaining the previous verified baseline if available.");
        var shared=Shared;
        var sizes=result.Packs.ToDictionary(pair=>pair.Key,pair=>pair.Value.Size with {
            BeyondCore=shared.BeyondCore(pair.Value.Complete ? pair.Value.Mods : null)
        });
        snapshot=new(result.Packs,sizes);
    }

    // Only read projects from the catalog's validated, selected release. Its package
    // payload excludes installer manifests, meta and ServerData.json.
    private static Dictionary<string,Release> ReadInstalled(ServerModCatalog.Mod[] installed, ILogger logger)
    {
        var result=new Dictionary<string,Release>();
        foreach(var mod in installed)
        {
            try
            {
                var project=mod.Files.Single(f=>f.Name.EndsWith(".gproj",StringComparison.OrdinalIgnoreCase));
                if(project.Size>2*1024*1024)continue;
                var text=File.ReadAllText(project.Source.FullName);
                var block=Regex.Match(text,@"(?m)^\s*Dependencies\s*\{([^{}]*)\}");
                if(!block.Success || !Regex.IsMatch(text,$@"(?im)^\s*GUID\s+""{mod.Id}"""))continue;
                const string entry=@"""([0-9a-fA-F]{16})?""";
                var list=block.Groups[1].Value;
                if(!string.IsNullOrWhiteSpace(Regex.Replace(list,entry,"")))continue;
                var bytes=mod.Files.Where(f=>f.Name!="meta" && !f.Name.EndsWith(".json",StringComparison.OrdinalIgnoreCase)).Sum(f=>f.Size);
                var children=Regex.Matches(list,entry).Where(m=>m.Groups[1].Success)
                    .Select(m=>m.Groups[1].Value.ToUpperInvariant()).Distinct().Select(id=>new Mod(id,id));
                result[mod.Id]=new([new(mod.Id,mod.Name,bytes),..children],true);
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                logger.LogDebug(e,"Could not read installed release {Addon}",mod.Id);
            }
        }
        return result;
    }
    private readonly SemaphoreSlim downloads = new(4);
    private static readonly HashSet<string> Vanilla = ["5614BBCCBB55ED1C","58D0FB3206B6F859","6566A2D70498DA6B"];

    public async Task<IResult> List(NpgsqlDataSource db, Guid mission, CancellationToken ct)
    {
        var packs = await Packs(db, [mission], ct);
        if (!packs.Packs.TryGetValue(mission, out var pack)) return Results.NotFound();
        var shared = Shared;
        return Results.Ok(new { pack.Mods, pack.Complete, pack.Size, pack.Verified,
            missionSpecificIds=pack.Mods.Where(shared.Specific).Select(m=>m.Id).ToArray(),
            coreVerified=shared.Complete,
            beyondCore=shared.BeyondCore(pack.Complete ? pack.Mods : null) });
    }

    internal sealed record LaunchMenu(bool Standard, string[] Roots, string[] Locked, ModChoice[] Mods,
        string[]? Baseline, string[]? Installed, IReadOnlyDictionary<string,LaunchMods.Pack> Packs, ManualMissions.Profile? Profile,string? Revision);
    internal sealed record ModChoice(string Id,string Name,bool? Verified,string[] Dependencies);

    public async Task<IResult> LaunchOptions(NpgsqlDataSource db, Guid mission, CancellationToken ct)
        => await Menu(db,mission,ct) is {} menu ? Results.Ok(menu) : Results.NotFound();

    internal async Task<LaunchMenu?> Menu(NpgsqlDataSource db,Guid mission,CancellationToken ct)
    {
        await using var conn=await db.OpenConnectionAsync(ct);
        await using var cmd=new NpgsqlCommand($"""
            SELECT lower(repository)='global-conflicts-arma/gc-reforger-missions',
                {MissionCatalog.AddonRootsSql},metadata->'repositoryFacts'->>'ownerId',
                metadata->'repositoryFacts'->'terrain'->>'addonId', metadata->'repositoryFacts'->'packDependencies',
                repository,metadata->'data'->'profile',source_hash
            FROM gc.catalog_missions m WHERE id=$1 AND available
            """,conn);
        cmd.Parameters.AddWithValue(mission);
        bool standard;
        string[] roots, locked;
        ManualMissions.Profile? profile=null;
        string? revision=null;
        await using(var row=await cmd.ExecuteReaderAsync(ct))
        {
            if(!await row.ReadAsync(ct)) return null;
            standard=row.GetBoolean(0);
            roots=row.GetFieldValue<string[]>(1);
            if(row.GetString(5)=="local/manual" && !row.IsDBNull(6))
                profile=JsonSerializer.Deserialize<ManualMissions.Profile>(row.GetString(6),ManualMissions.Json);
            if(profile!=null) revision=row.GetString(7);
            locked=profile!=null ? roots : LaunchMods.Protected(standard,row.IsDBNull(2)?null:row.GetString(2),row.IsDBNull(3)?null:row.GetString(3),
                row.IsDBNull(4)?[]:JsonSerializer.Deserialize<string[]>(row.GetString(4))??[]);
        }
        var library=await LaunchMods.Library(conn,null,ct);
        var baseline=library.Baseline;
        var labels=LaunchMods.Packs.Values.SelectMany(pack=>pack.Mods).ToDictionary(x=>x.Key,x=>x.Value);
        if(baseline!=null) foreach(var (id,name) in baseline) labels.TryAdd(id,name);
        foreach(var mod in snapshot.Packs.Values.SelectMany(pack=>pack.Mods))
            if(mod.Name!=mod.Id) labels.TryAdd(mod.Id,mod.Name);
        if(library.Installed!=null) foreach(var (id,name) in library.Installed)
            if(!labels.TryGetValue(id,out var label)||label==id)labels[id]=name;
        var mods=library.Ids.Concat(roots).Concat(locked).Distinct().Select(id=>{
            cache.TryGetValue(("mission-mod",id),out Release? release);
            return new ModChoice(id,labels.GetValueOrDefault(id,id),release?.Complete,
                release?.Mods.Skip(1).Select(mod=>mod.Id).ToArray() ?? []);
        }).ToArray();
        return new(standard,roots,locked,mods,baseline?.Keys.ToArray(),library.Installed?.Keys.ToArray(),library.Choices,profile,revision);
    }

    public async Task<IResult> Sizes(NpgsqlDataSource db, Guid[] missions, CancellationToken ct)
    {
        if (missions.Length is 0 or > 200) return Results.BadRequest();
        var cached = snapshot.Sizes;
        var ids = missions.Distinct().ToArray();
        var result = ids.Where(cached.ContainsKey).ToDictionary(id => id, id => cached[id]);
        var missing = ids.Except(result.Keys).ToArray();
        if (missing.Length > 0)
            foreach (var (id, pack) in (await Packs(db, missing, ct)).Packs) result[id] = pack.Size;
        return Results.Ok(result);
    }

    private async Task<Resolved> Packs(NpgsqlDataSource db, Guid[]? missions, CancellationToken ct, bool localOnly=false)
    {
        var inputs = new Dictionary<Guid, (string[] Roots, Dictionary<string,string> Labels)>();
        var packs = new Dictionary<Guid,Pack>();
        await using (var query = db.CreateCommand($"""
            SELECT id, {MissionCatalog.AddonRootsSql},
                   lower(m.repository)<>'global-conflicts-arma/gc-reforger-missions' OR {MissionCatalog.VerifiedRuntimeSql},
                   metadata->'data'->'generated'->'loadedAddons'
            FROM gc.catalog_missions m WHERE CASE WHEN $1::uuid[] IS NULL THEN listed ELSE id=ANY($1) END
            """))
        {
            query.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Uuid, (object?)missions ?? DBNull.Value);
            await using var row = await query.ExecuteReaderAsync(ct);
            while (await row.ReadAsync(ct))
            {
                if (!row.GetBoolean(2))
                {
                    packs.Add(row.GetGuid(0), new([], false, new(null, false), false));
                    continue;
                }
                var roots = row.GetFieldValue<string[]>(1);
                var labels = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                if (!row.IsDBNull(3))
                {
                    using var addons = JsonDocument.Parse(row.GetString(3));
                    foreach (var addon in addons.RootElement.EnumerateArray())
                        if (addon.TryGetProperty("guid", out var guid) && guid.GetString() is string id &&
                            addon.TryGetProperty("title", out var title) && title.GetString() is { Length: > 0 } name)
                            labels[id] = name;
                }
                inputs.Add(row.GetGuid(0), (roots, labels));
            }
        }
        var local=installedReleases;
        var releases = new Dictionary<string, Release>();
        var pending = inputs.Values.SelectMany(input => input.Roots).Where(ValidId)
            .Select(id => id.ToUpperInvariant()).ToHashSet();
        if (missions == null) pending.Add(CorePackId);
        pending.ExceptWith(Vanilla);
        while (pending.Count > 0)
        {
            var ids = pending.ToArray();
            var found = localOnly ? null : await Task.WhenAll(ids.Select(id => Resolve(id, ct)));
            pending.Clear();
            for (var i = 0; i < ids.Length; i++)
            {
                var release=found?[i];
                if (release?.Complete!=true && local.TryGetValue(ids[i],out var fallback))release=fallback;
                if (release==null)continue;
                releases.Add(ids[i], release);
                foreach (var mod in release.Mods.Skip(1)) pending.Add(mod.Id);
            }
            pending.ExceptWith(releases.Keys);
            pending.ExceptWith(Vanilla);
        }

        Pack BuildPack((string[] Roots, Dictionary<string,string> Labels) input)
        {
            var mods = new Dictionary<string,Mod>();
            var visited = new HashSet<string>();
            var queue = new Queue<string>(input.Roots);
            var complete = true;
            while (queue.TryDequeue(out var id))
            {
                if (!visited.Add(id) || Vanilla.Contains(id)) continue;
                if (!releases.TryGetValue(id, out var release)) { complete = false; continue; }
                complete &= release.Complete;
                var mod = release.Mods[0];
                if (mod.Name != id || mod.Bytes.HasValue || !mods.ContainsKey(id))
                    mods[id] = mod.Name == id && input.Labels.TryGetValue(id, out var name) ? mod with { Name = name } : mod;
                foreach (var dep in release.Mods.Skip(1))
                {
                    if (Vanilla.Contains(dep.Id)) continue;
                    mods.TryAdd(dep.Id, dep);
                    queue.Enqueue(dep.Id);
                }
            }
            var sizeComplete = complete && mods.Values.All(mod => mod.Bytes.HasValue);
            long? bytes = sizeComplete || mods.Values.Any(mod => mod.Bytes.HasValue) ? mods.Values.Sum(mod => mod.Bytes) : null;
            return new(mods.Values.OrderBy(mod => mod.Name, StringComparer.OrdinalIgnoreCase).ToArray(), complete, new(bytes, sizeComplete));
        }
        foreach (var (mission, input) in inputs) packs.Add(mission, BuildPack(input));
        return new(packs,missions==null ? BuildPack(([CorePackId],new())) : null);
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
                logger.LogDebug(e,"Workshop lookup failed for {Addon}",id);
                result = new([new(id,id)], false);
            }
            return cache.Set(key, result, TimeSpan.FromMinutes(result.Complete ? 10 : 5));
        }
        finally { downloads.Release(); }
    }

    private static bool ValidId(string id) => id.Length == 16 && id.All(Uri.IsHexDigit);

    private async Task<JsonElement> WorkshopAsset(string id,CancellationToken ct)
    {
        using var client=clients.CreateClient("reforger-workshop");
        var html=await client.GetStringAsync(id+"?check="+DateTimeOffset.UtcNow.ToUnixTimeSeconds(),ct);
        var script=Regex.Match(html, """<script id="__NEXT_DATA__"[^>]*>(.*?)</script>""",RegexOptions.Singleline);
        if(!script.Success)throw new InvalidDataException();
        using var json=JsonDocument.Parse(script.Groups[1].Value);
        var asset=json.RootElement.GetProperty("props").GetProperty("pageProps").GetProperty("asset");
        if(asset.GetProperty("id").GetString()!=id)throw new InvalidDataException();
        return asset.Clone();
    }

    internal async Task<IResult> LookupMode(string id,CancellationToken ct)
    {
        if(!LaunchMods.Valid(id))return Results.BadRequest();
        id=id.ToUpperInvariant();
        var key=("workshop-scenarios",id);
        if(cache.TryGetValue(key,out object? existing))return Results.Ok(existing);
        await downloads.WaitAsync(ct);
        try
        {
            var asset=await WorkshopAsset(id,ct);
            var name=asset.GetProperty("name").GetString();
            if(string.IsNullOrWhiteSpace(name) || name.Length>200 || name.Any(char.IsControl))name=id;
            var maps=asset.TryGetProperty("scenarios",out var list) && list.ValueKind==JsonValueKind.Array
                ? ManualMissions.WorkshopMaps(id,list) : [];
            return Results.Ok(cache.Set(key,new {id,name,maps},TimeSpan.FromMinutes(5)));
        }
        catch(Exception e) when(!ct.IsCancellationRequested && e is HttpRequestException or IOException or JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException or TaskCanceledException)
        {
            return Results.StatusCode(502);
        }
        finally { downloads.Release(); }
    }

    private async Task<Mod[]> Fetch(string id, CancellationToken ct)
    {
        var asset=await WorkshopAsset(id,ct);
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
