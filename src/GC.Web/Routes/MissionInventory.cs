using GC.Infrastructure;
using Npgsql;

namespace GC.Web;

internal sealed class MissionInventory(IServiceProvider services, IConfiguration configuration, ServerModCatalog catalog,
    MissionMods mods, ILogger<MissionInventory> logger) : BackgroundService
{
    private sealed record Snapshot(DateTime CheckedAt,string Version,
        List<ScenarioInventory.Observation> Missions, HashSet<string> Addons, HashSet<string> Recent);
    private volatile Snapshot? current;
    private volatile bool failed;
    public object Report()
    {
        var snapshot=current;
        if (snapshot is null) return new { available=false };
        // Share one name table across missions, including transitive Workshop dependencies.
        var names=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        int Index(MissionMods.Mod mod)
        {
            if (!names.TryGetValue(mod.Name,out var index)) names.Add(mod.Name,index=names.Count);
            return index;
        }
        var shared=mods.Shared;
        var missions=snapshot.Missions.Select(m=>{
            var dependencies=mods.VerifiedDependencies(m.CatalogId);
            var missing=dependencies?.Where(mod=>!snapshot.Addons.Contains(mod.Id)).ToArray();
            return new {
                id=m.CatalogId, m.Installed, m.AddedAt, m.ReturnedAt, m.IdentityChanged,
                mods=dependencies?.Where(shared.Specific).Select(Index).ToArray(),
                newMods=dependencies?.Where(mod=>snapshot.Recent.Contains(mod.Id)).Select(Index).ToArray(),
                beyondCore=shared.BeyondCore(dependencies),
                missingSize=MissionMods.Estimate(missing),
                missingAddons=missing?.Select(mod=>mod.Name).ToArray()
            };
        }).ToArray();
        return new {
            available=true, stale=failed || snapshot.CheckedAt<DateTime.UtcNow.AddMinutes(-3),
            snapshot.CheckedAt,snapshot.Version, missions, modNames=names.OrderBy(pair=>pair.Value).Select(pair=>pair.Key).ToArray()
        };
    }

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        if (services.GetService<NpgsqlDataSource>() is not {} db) return;
        var server=Integrations.GameServer(configuration);
        if (server==Guid.Empty) return;
        using var timer=new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                var all=catalog.List();
                if (all?.SingleOrDefault(m=>m.Id==ScenarioInventory.Addon) is not {} pack)
                {
                    failed=true;
                    continue;
                }
                var file=pack.Files.Single(f=>f.Name.Equals("resourceDatabase.rdb", StringComparison.OrdinalIgnoreCase));
                if (file.Size is <48 or >5_000_000) throw new InvalidDataException("Invalid mission index size");
                var bytes=await File.ReadAllBytesAsync(file.Source.FullName,token);
                var resources=ScenarioInventory.ReadIndex(bytes);
                if (catalog.Find(pack.Key) is null) throw new InvalidDataException("Mission pack changed during scan");
                var observations=await ScenarioInventory.Observe(db,server,resources,token);
                var addons=all.Select(m=>m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var recent=await ScenarioInventory.RecentMods(db,server,addons.ToArray(),token);
                current=new(DateTime.UtcNow,pack.Version,observations,addons,recent);
                failed=false;
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                if (!failed) logger.LogWarning("Retaining prior mission inventory after a failed scan ({Cause})",e.GetType().Name);
                failed=true;
            }
        } while (await timer.WaitForNextTickAsync(token));
    }
}
