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
    private sealed record Snapshot(Dictionary<Guid,Pack> Packs, Dictionary<Guid,MissionModpackSize> Sizes,bool Checked);
    private volatile Snapshot snapshot = new([], [],false);
    internal IReadOnlyDictionary<Guid,MissionModpackSize> CatalogSizes => snapshot.Sizes;
    internal bool Checked => snapshot.Checked;
    private readonly SemaphoreSlim sizesChanged = new(0,1);
    internal Task<bool> WaitForSizes(TimeSpan timeout,CancellationToken ct)=>sizesChanged.WaitAsync(timeout,ct);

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
                if(!initialized && await Restore(db,stoppingToken))
                {
                    // The on-disk inventory can take longer than the database.
                    // Make restored estimates available while the host is scanned.
                    Publish(await Packs(db,null,stoppingToken,localOnly:true));
                }
                var installed=catalog?.List();
                var nextServerRevision=installed==null ? null : string.Join(',',installed.Select(m=>m.Key));
                var changed=serverRevision!=nextServerRevision;
                if (!changed && nextRevision == revision && DateTimeOffset.UtcNow < refreshAt) continue;
                var retry=await Refresh(db,installed,changed,stoppingToken);
                serverRevision=nextServerRevision;
                revision = nextRevision;
                refreshAt = DateTimeOffset.UtcNow.AddMinutes(retry ? 5 : 10);
                if(nextExpiry<refreshAt)refreshAt=nextExpiry;
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(error, "Failed to refresh mission modpacks");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private Dictionary<string,string> installedKeys=[];
    private DateTimeOffset nextExpiry;
    private bool initialized;
    internal async Task<bool> Refresh(NpgsqlDataSource db,ServerModCatalog.Mod[]? installed,bool changed,CancellationToken ct)
    {
        if(changed && installed!=null)
        {
            // Invalidate only releases affected by this server update, including removals.
            var keys=installed.ToDictionary(m=>m.Id,m=>m.Key);
            if(installedKeys.Count>0)
                foreach(var id in keys.Keys.Union(installedKeys.Keys))
                    if(keys.GetValueOrDefault(id)!=installedKeys.GetValueOrDefault(id))cache.Remove(("mission-mod",id));
            installedKeys=keys;
            installedReleases=ReadInstalled(installed,logger);
        }
        if(!initialized)await Restore(db,ct);
        // Never wait for a complete core graph to publish known mission sizes.
        if(changed || snapshot.Packs.Count==0)
            Publish(await Packs(db,null,ct,localOnly:true));
        var packs=await Packs(db,null,ct,renew:true);
        Publish(packs,checkedWorkshop:true);
        nextExpiry=packs.Releases.Values.Where(r=>r.Complete && r.CheckedAt.HasValue)
            .Select(r=>new DateTimeOffset(r.CheckedAt!.Value.AddMinutes(8)))
            .DefaultIfEmpty(DateTimeOffset.MaxValue).Min();
        await Save(db,packs.Releases,ct);
        return packs.Core?.Complete!=true || packs.Packs.Values.Any(pack=>pack.Verified && !pack.Size.Complete);
    }

    private sealed record Release(Mod[] Mods, bool Complete, DateTime? CheckedAt=null)
    {
        // Only the first row is the add-on's own measurement. Store the parent release's
        // dependency sizes in the existing cache, but keep them out of verified inventory.
        internal Mod[] Dependencies { get; } = Mods.Skip(1)
            .Select(m => m.Bytes.HasValue ? m with { Bytes=null } : m).ToArray();
    }
    private volatile Dictionary<string,Release> installedReleases=[];
    private sealed record Resolved(Dictionary<Guid,Pack> Packs, Pack? Core, Dictionary<string,Release> Releases);

    // Keep the original expiry across restarts. Older observations can supply an
    // estimate during an outage, but cannot verify an installation or a launch.
    private void Remember(string id,Release release)
    {
        if(release.CheckedAt is not {} at || release.Mods[0].Bytes is null)return;
        cache.Set(("last-workshop",id),release,new DateTimeOffset(at.AddHours(24)));
    }

    private async Task<bool> Restore(NpgsqlDataSource db,CancellationToken ct)
    {
        var restored=false;
        try
        {
            await using var query=db.CreateCommand("""
                SELECT addon_id,checked_at,mods FROM gc.workshop_addon_cache
                WHERE checked_at BETWEEN now()-interval '24 hours' AND now()
                """);
            await using var row=await query.ExecuteReaderAsync(ct);
            while(await row.ReadAsync(ct))
            {
                var id=row.GetString(0);
                var at=row.GetDateTime(1);
                var mods=JsonSerializer.Deserialize<Mod[]>(row.GetString(2));
                if(mods is not {Length:>0} || mods[0].Id!=id || mods.Any(m=>!ValidId(m.Id)))continue;
                var release=new Release(mods,true,at);
                Remember(id,release);
                restored=true;
                if(at.AddMinutes(10)>DateTime.UtcNow)
                    cache.Set(("mission-mod",id),release,new DateTimeOffset(at.AddMinutes(10)));
            }
        }
        catch(Exception e) when(!ct.IsCancellationRequested && e is NpgsqlException or JsonException)
        {
            logger.LogWarning(e,"Could not restore Workshop metadata. Rebuilding from available releases.");
        }
        initialized=true;
        return restored;
    }

    private async Task Save(NpgsqlDataSource db,Dictionary<string,Release> releases,CancellationToken ct)
    {
        var rows=releases.Where(p=>p.Value is {Complete:true,CheckedAt:not null} && p.Value.Mods[0].Bytes!=null)
            .Select(p=>new {id=p.Key,at=p.Value.CheckedAt,mods=p.Value.Mods}).ToArray();
        try
        {
            await using var query=db.CreateCommand("""
                WITH expired AS (DELETE FROM gc.workshop_addon_cache WHERE checked_at<now()-interval '24 hours')
                INSERT INTO gc.workshop_addon_cache (addon_id,checked_at,mods)
                SELECT id,at,mods FROM jsonb_to_recordset($1) AS r(id text,at timestamptz,mods jsonb)
                ON CONFLICT (addon_id) DO UPDATE SET checked_at=excluded.checked_at,mods=excluded.mods
                WHERE gc.workshop_addon_cache.checked_at<excluded.checked_at
                """);
            query.Parameters.AddWithValue(NpgsqlDbType.Jsonb,JsonSerializer.Serialize(rows));
            await query.ExecuteNonQueryAsync(ct);
        }
        catch(NpgsqlException e) when(!ct.IsCancellationRequested)
        {
            logger.LogWarning(e,"Could not persist Workshop metadata");
        }
    }

    private void Publish(Resolved result,bool checkedWorkshop=false)
    {
        if(result.Core is {Complete:true} core)
            workshopCore=new(core.Mods.Select(m=>m.Id).ToHashSet(),true);
        else
            logger.LogWarning("Incomplete Workshop core dependency graph. Retaining the previous verified baseline if available.");
        var shared=Shared;
        var sizes=result.Packs.ToDictionary(pair=>pair.Key,pair=>pair.Value.Size with {
            BeyondCore=shared.BeyondCore(pair.Value.Complete ? pair.Value.Mods : null)
        });
        snapshot=new(result.Packs,sizes,checkedWorkshop);
        if(sizesChanged.CurrentCount==0)sizesChanged.Release();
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
        if (!snapshot.Packs.TryGetValue(mission,out var pack) &&
            !(await Packs(db,[mission],ct)).Packs.TryGetValue(mission,out pack)) return Results.NotFound();
        var shared = Shared;
        return Results.Ok(new { pack.Mods, pack.Complete, pack.Size, pack.Verified,
            missionSpecificIds=pack.Mods.Where(shared.Specific).Select(m=>m.Id).ToArray(),
            coreVerified=shared.Complete,
            beyondCore=shared.BeyondCore(pack.Complete ? pack.Mods : null) });
    }

    internal sealed record LaunchMenu(bool Standard, string[] Roots, string[] Locked, ModChoice[] Mods,
        string[]? Baseline, string[]? Installed, IReadOnlyDictionary<string,LaunchMods.Pack> Packs, ManualMissions.Profile? Profile,string? Revision,LaunchMods.SharedVersions SharedVersions);
    internal sealed record ModChoice(string Id,string Name,bool? Verified,string[] Dependencies);

    public async Task<IResult> LaunchOptions(NpgsqlDataSource db, Guid mission, Guid server, CancellationToken ct)
        => await Menu(db,mission,ct,server) is {} menu ? Results.Ok(menu) : Results.NotFound();

    internal async Task<LaunchMenu?> Menu(NpgsqlDataSource db,Guid mission,CancellationToken ct,Guid? server=null)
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
        labels.TryAdd("62D55563549DA97C","Global Conflicts Missions Dev");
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
        return new(standard,roots,locked,mods,baseline?.Keys.ToArray(),library.Installed?.Keys.ToArray(),library.Choices,profile,revision,
            await LaunchMods.SharedVersions.Read(conn,null,server ?? MissionLaunchQueue.LocalLobby,ct));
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

    private async Task<Resolved> Packs(NpgsqlDataSource db, Guid[]? missions, CancellationToken ct, bool localOnly=false,bool renew=false)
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
            var found = localOnly ? null : await Task.WhenAll(ids.Select(id => Resolve(id, renew, ct)));
            pending.Clear();
            for (var i = 0; i < ids.Length; i++)
            {
                var release=found?[i] ?? cache.Get<Release>(("mission-mod",ids[i]));
                if (release?.Complete!=true && local.TryGetValue(ids[i],out var fallback))release=fallback;
                if (release?.Complete!=true && cache.Get<Release>(("last-workshop",ids[i])) is {} prior)
                    release=prior with {Complete=false};
                if (release==null)continue;
                releases.Add(ids[i], release);
                foreach (var mod in release.Dependencies) pending.Add(mod.Id);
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
            var estimated = false;
            while (queue.TryDequeue(out var id))
            {
                if (!visited.Add(id) || Vanilla.Contains(id)) continue;
                if (!releases.TryGetValue(id, out var release))
                {
                    complete=false;
                    mods.TryAdd(id, new(id,input.Labels.GetValueOrDefault(id,id)));
                    continue;
                }
                complete &= release.Complete;
                estimated |= !release.Complete && release.CheckedAt.HasValue;
                var mod = release.Mods[0];
                if (mod.Name != id || mod.Bytes.HasValue || !mods.ContainsKey(id))
                    mods[id] = mod.Name == id && input.Labels.TryGetValue(id, out var name) ? mod with { Name = name } : mod;
                foreach (var dep in release.Dependencies)
                {
                    if (Vanilla.Contains(dep.Id)) continue;
                    mods.TryAdd(dep.Id, dep);
                    queue.Enqueue(dep.Id);
                }
            }
            var measured = mods.Values.All(mod => mod.Bytes.HasValue);
            var sizeComplete = complete && measured;
            long? bytes = sizeComplete || mods.Values.Any(mod => mod.Bytes.HasValue) ? mods.Values.Sum(mod => mod.Bytes) : null;
            if (!measured && EstimateMissing(mods,releases) is {} additional && additional <= long.MaxValue - (bytes ?? 0))
            {
                bytes=(bytes ?? 0)+additional;
                estimated=true;
            }
            return new(mods.Values.OrderBy(mod => mod.Name, StringComparer.OrdinalIgnoreCase).ToArray(), complete, new(bytes, sizeComplete,Estimated:estimated));
        }
        foreach (var (mission, input) in inputs) packs.Add(mission, BuildPack(input));
        return new(packs,missions==null ? BuildPack(([CorePackId],new())) : null,releases);
    }

    // Some published dependency pages return 404 even while their parent supplies
    // a version and size. Only estimate a total when every gap has one agreed size.
    private static long? EstimateMissing(Dictionary<string,Mod> mods, Dictionary<string,Release> releases)
    {
        var missing=mods.Values.Where(m=>m.Bytes is null).ToDictionary(m=>m.Id,_=>(long?)null);
        foreach (var id in mods.Keys)
        {
            if (!releases.TryGetValue(id,out var parent)) continue;
            foreach (var child in parent.Mods.Skip(1))
            {
                if (child.Bytes is not > 0 || !missing.TryGetValue(child.Id,out var previous)) continue;
                if (previous.HasValue && previous != child.Bytes) return null;
                missing[child.Id]=child.Bytes;
            }
        }
        long total=0;
        foreach (var size in missing.Values)
        {
            if (size is not {} amount || amount>long.MaxValue-total) return null;
            total+=amount;
        }
        return total;
    }

    private async Task<Release> Resolve(string id,bool renew,CancellationToken ct)
    {
        var key = ("mission-mod", id);
        // Allow one polling interval plus network time before a ten-minute
        // observation expires. Interactive requests never wait for early renewal.
        bool Current(Release? item)=>item!=null && (!renew || item.CheckedAt is not {} at ||
            at.AddMinutes(8)>DateTime.UtcNow);
        var cached=cache.Get<Release>(key);
        if (Current(cached)) return cached!;
        await downloads.WaitAsync(ct);
        try
        {
            cached=cache.Get<Release>(key);
            if (Current(cached)) return cached!;
            Release result;
            try
            {
                result = new(await Fetch(id, ct), true, DateTime.UtcNow);
                Remember(id,result);
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or IOException or JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException or TaskCanceledException)
            {
                logger.LogDebug(e,"Workshop lookup failed for {Addon}",id);
                // A failed early renewal must neither evict nor extend the old observation.
                if(cache.Get<Release>(key) is {Complete:true} valid)return valid;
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
        var children = new Dictionary<string,Mod>();
        foreach (var dep in deps.EnumerateArray())
        {
            var child = dep.GetProperty("asset");
            var guid = child.GetProperty("id").GetString()!;
            if (!ValidId(guid)) throw new InvalidDataException();
            guid=guid.ToUpperInvariant();
            var item=new Mod(guid,child.GetProperty("name").GetString()!,ReportedSize(dep));
            if (children.TryGetValue(guid,out var previous) && previous.Bytes!=item.Bytes)
                item=item with { Bytes=null };
            children[guid]=item;
        }
        result.AddRange(children.Values);
        return result.ToArray();
    }

    private static long? ReportedSize(JsonElement dep) =>
        dep.TryGetProperty("published",out var published) && published.ValueKind==JsonValueKind.True &&
        dep.TryGetProperty("private",out var hidden) && hidden.ValueKind==JsonValueKind.False &&
        dep.TryGetProperty("blocked",out var blocked) && blocked.ValueKind==JsonValueKind.False &&
        dep.TryGetProperty("version",out var version) && version.ValueKind==JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(version.GetString()) &&
        dep.TryGetProperty("totalFileSize",out var size) && size.ValueKind==JsonValueKind.Number &&
        size.TryGetInt64(out var bytes) && bytes>0 ? bytes : null;
}
