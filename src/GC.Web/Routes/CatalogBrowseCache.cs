using System.Security.Cryptography;
using System.Text.Json;
using GC.Infrastructure;
using Microsoft.Net.Http.Headers;
using Npgsql;

namespace GC.Web;

internal sealed class CatalogBrowseCache(IServiceProvider services, IConfiguration configuration,
    IWebHostEnvironment environment, MissionMods mods, ILogger<CatalogBrowseCache> logger) : BackgroundService
{
    internal sealed record Snapshot(byte[] Json, EntityTagHeaderValue Tag, DateTimeOffset BuiltAt,
        IReadOnlyList<MissionCatalog.MediaMission> Media)
    {
        public bool IsStale => DateTimeOffset.UtcNow - BuiltAt >= TimeSpan.FromMinutes(2);
    }
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PlayStatsInterval = TimeSpan.FromMinutes(1);
    private readonly TaskCompletionSource initial = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Snapshot? current;

    public Snapshot? Current => Volatile.Read(ref current);

    internal async Task<Snapshot?> WaitForInitialSnapshot(CancellationToken ct)
    {
        if (Current is null) await initial.Task.WaitAsync(ct);
        return Current;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (services.GetService<NpgsqlDataSource>() is not {} db)
        {
            initial.TrySetResult();
            return;
        }

        var lastSizes = mods.CatalogSizes;
        string? lastRevision = null;
        var rebuiltAt = DateTimeOffset.MinValue;
        // Give the local database/disk pass a head start, never wait for Workshop.
        if(lastSizes.Count==0)await mods.WaitForSizes(TimeSpan.FromMilliseconds(600),stoppingToken);
        do
        {
            try
            {
                var revision = await MissionCatalog.BrowseRevision(db, stoppingToken);
                var sizes = mods.CatalogSizes;
                if (sizes != lastSizes || revision != lastRevision || DateTimeOffset.UtcNow - rebuiltAt >= PlayStatsInterval)
                {
                    List<MissionCatalog.MediaMission> media=[];
                    var data = await MissionCatalog.Browse(db, CatalogRoutes.CatalogMaps(configuration, environment), stoppingToken, sizes, media);
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(data, Json);
                    var tag = new EntityTagHeaderValue("\"" + Convert.ToHexString(SHA256.HashData(bytes)) + "\"", isWeak: true);
                    rebuiltAt = DateTimeOffset.UtcNow;
                    Volatile.Write(ref current, new Snapshot(bytes, tag, rebuiltAt, media));
                    lastRevision = revision;
                    lastSizes = sizes;
                }
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(error, "Failed to refresh the public mission catalog");
            }
            finally
            {
                initial.TrySetResult();
            }
            await mods.WaitForSizes(Current is null ? TimeSpan.FromSeconds(3) : PollInterval,stoppingToken);
        } while (!stoppingToken.IsCancellationRequested);
    }
}

