using GC.Infrastructure;
using Npgsql;
using Quartz;
namespace GC.Worker;

[DisallowConcurrentExecution]
public sealed class CatalogJob(NpgsqlDataSource database,IConfiguration configuration,ILogger<CatalogJob> logger):IJob
{
    private static readonly CatalogSource[] CommunitySources = [
        new("Global-Conflicts-ArmA/gc-reforger-missions", "master"),
        new("Global-Conflicts-ArmA/gc-reforger-training", "master")
    ];

    internal static async Task Refresh(NpgsqlDataSource database, IConfiguration configuration, ILogger logger, CancellationToken token)
    {
        if (configuration["Catalog:Mode"] == "local")
        {
            await RefreshLocal(database, configuration, token);
            return;
        }
        var sources = configuration.GetSection("Catalog:Sources").Get<CatalogSource[]>();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var sync = new CatalogSync(http);
        var failed = new List<string>();
        foreach (var source in sources is { Length: > 0 } ? sources : CommunitySources)
        {
            try { await sync.Sync(database, source, token); }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                failed.Add(source.Repository);
                logger.LogWarning(error, "Mission catalogue update failed for {Repository}", source.Repository);
            }
        }
        if (failed.Count == 0)
        {
            await using var hideTests = database.CreateCommand("UPDATE gc.catalog_missions SET listed=false WHERE listed AND repository LIKE 'local/%'");
            await hideTests.ExecuteNonQueryAsync(token);
        }
        if (failed.Count > 0) throw new InvalidOperationException("Mission sources failed: " + string.Join(", ", failed));
    }

    private static async Task RefreshLocal(NpgsqlDataSource database, IConfiguration configuration, CancellationToken token)
    {
        if (configuration["Catalog:LocalMission:Manifest"] is not { Length: > 0 } manifest) return;
        var header = configuration["Catalog:LocalMission:Header"] ?? throw new InvalidDataException("Missing local mission header");
        var json = await LocalMissionImport.WithHeaderFile(await File.ReadAllTextAsync(manifest, token), header, token);
        await LocalMissionImport.Import(database, json, false, token);
    }

    public async ValueTask Execute(IJobExecutionContext context,CancellationToken token)
        => await Refresh(database, configuration, logger, token);
}
