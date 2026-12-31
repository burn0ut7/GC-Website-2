using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    private const int Format = 1;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PlayStatsInterval = TimeSpan.FromMinutes(1);
    private readonly TaskCompletionSource initial = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Snapshot? current;

    public Snapshot? Current => Volatile.Read(ref current);

    // A local-only pass is useful on a cold install. On a rolling update it
    // would replace fresh, revision-matched sizes with an unfinished graph.
    internal static bool KeepRestored(Snapshot? saved,string? savedRevision,string revision,bool checkedWorkshop) =>
        saved is {IsStale:false} && savedRevision==revision && !checkedWorkshop;

    internal async Task<Snapshot?> WaitForInitialSnapshot(CancellationToken ct)
    {
        if (Current is null) await initial.Task.WaitAsync(ct);
        return Current;
    }

    internal static Snapshot Create(byte[] bytes,DateTimeOffset builtAt,IReadOnlyList<MissionCatalog.MediaMission> media) =>
        new(bytes,new EntityTagHeaderValue("\"" + Convert.ToHexString(SHA256.HashData(bytes)) + "\"",isWeak:true),builtAt,media);

    internal static async Task<Snapshot?> Restore(NpgsqlDataSource db,string revision,CancellationToken ct)
    {
        await using var query=db.CreateCommand("""
            SELECT body,built_at,media FROM gc.catalog_browse_cache
            WHERE format=$1 AND revision=$2 AND built_at BETWEEN now()-interval '10 minutes' AND now()
            """);
        query.Parameters.AddWithValue(Format);
        query.Parameters.AddWithValue(revision);
        await using var row=await query.ExecuteReaderAsync(ct);
        if(!await row.ReadAsync(ct))return null;
        var bytes=row.GetFieldValue<byte[]>(0);
        // This JSON is also embedded inside a script element. The normal web
        // serializer escapes every '<'. Reject raw markup in a restored entry.
        if(bytes.AsSpan().Contains((byte)'<'))return null;
        using var document=JsonDocument.Parse(bytes);
        var media=JsonSerializer.Deserialize<MissionCatalog.MediaMission[]>(row.GetString(2),Json);
        if(media==null || !document.RootElement.TryGetProperty("missions",out var missions) ||
            missions.GetArrayLength()!=media.Length)return null;
        return Create(bytes,row.GetDateTime(1),media);
    }

    internal static async Task Save(NpgsqlDataSource db,string revision,Snapshot value,CancellationToken ct)
    {
        await using var command=db.CreateCommand("""
            INSERT INTO gc.catalog_browse_cache AS c (format,revision,built_at,body,media)
            VALUES ($1,$2,$3,$4,$5)
            ON CONFLICT (singleton) DO UPDATE SET format=excluded.format,revision=excluded.revision,
                built_at=excluded.built_at,body=excluded.body,media=excluded.media
            WHERE c.built_at<=excluded.built_at
            """);
        command.Parameters.AddWithValue(Format);
        command.Parameters.AddWithValue(revision);
        command.Parameters.AddWithValue(value.BuiltAt);
        command.Parameters.AddWithValue(value.Json);
        command.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Jsonb,JsonSerializer.Serialize(value.Media,Json));
        await command.ExecuteNonQueryAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (services.GetService<NpgsqlDataSource>() is not {} db)
        {
            initial.TrySetResult();
            return;
        }

        var lastSizes = mods.CatalogSizes;
        string? lastRevision = null,restoredRevision=null;
        var rebuiltAt = DateTimeOffset.MinValue;
        try
        {
            var revision=await MissionCatalog.BrowseRevision(db,stoppingToken);
            if(await Restore(db,revision,stoppingToken) is {} saved)
            {
                restoredRevision=revision;
                Volatile.Write(ref current,saved);
                initial.TrySetResult();
            }
        }
        catch(Exception error) when(!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(error,"Could not restore the public mission catalog, rebuilding");
        }
        Snapshot? persisted=Current;
        do
        {
            try
            {
                var revision = await MissionCatalog.BrowseRevision(db, stoppingToken);
                var previous=Current;
                if(KeepRestored(previous,restoredRevision,revision,mods.Checked))
                {
                    await mods.WaitForSizes(TimeSpan.FromSeconds(3),stoppingToken);
                    continue;
                }
                restoredRevision=null;
                var rebuild=previous is null || revision!=lastRevision || DateTimeOffset.UtcNow-rebuiltAt>=PlayStatsInterval;
                if (rebuild || mods.CatalogSizes!=lastSizes)
                {
                    IReadOnlyList<MissionCatalog.MediaMission> media;
                    JsonNode data;
                    if(rebuild)
                    {
                        List<MissionCatalog.MediaMission> choices=[];
                        var result=await MissionCatalog.Browse(db,CatalogRoutes.CatalogMaps(configuration,environment),stoppingToken,media:choices);
                        data=JsonSerializer.SerializeToNode(result,Json)!;
                        media=choices;
                        rebuiltAt=DateTimeOffset.UtcNow;
                    }
                    else
                    {
                        // A size update needs no history query. Preserve the age of the play statistics.
                        data=JsonNode.Parse(previous!.Json)!;
                        media=previous.Media;
                    }
                    if(mods.CatalogSizes.Count==0)
                        await mods.WaitForSizes(TimeSpan.FromMilliseconds(500),stoppingToken);
                    var sizes=mods.CatalogSizes;
                    foreach(var mission in data["missions"]!.AsArray())
                    {
                        var id=mission!["id"]!.GetValue<Guid>();
                        mission["modpackSize"]=JsonSerializer.SerializeToNode(sizes.GetValueOrDefault(id),Json);
                    }
                    var next=Create(JsonSerializer.SerializeToUtf8Bytes(data,Json),rebuiltAt,media);
                    Volatile.Write(ref current,next);
                    initial.TrySetResult();
                    lastRevision = revision;
                    lastSizes = sizes;
                    if(sizes.Count>0 && (persisted is null || !persisted.Tag.Equals(next.Tag) ||
                        next.BuiltAt-persisted.BuiltAt>=TimeSpan.FromMinutes(1)))
                    {
                        await Save(db,revision,next,stoppingToken);
                        persisted=next;
                    }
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

