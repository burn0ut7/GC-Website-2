using System.Diagnostics;
using System.Text.Json;
using GC.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace GC.Worker;

internal sealed class GameHostMonitor(NpgsqlDataSource database, IConfiguration config,
    ILogger<GameHostMonitor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        var profile=config["Delivery:ProfilePath"]!;
        DateTime? sampledStart=null;
        int? capacity=null;
        var logs=config["GameHost:LogsPath"] ?? Path.Combine(profile,"..","logs");
        var port=config.GetValue<int?>("GameHost:QueryPort");
        ServerSample? sample=null;
        try
        {
            do
            {
                try
                {
                    var started = ServerStart();
                    Guid? server = null;
                    string? live=null;
                    if (started!=sampledStart)
                    {
                        capacity=started is DateTime start ? ReadCapacity(profile,start) : null;
                        sample?.Dispose();
                        sample=started.HasValue ? new() : null;
                        sampledStart=started;
                    }
                    if (started is DateTime running && sample!=null)
                    {
                        try
                        {
                            server = await OutboxDelivery.ProfileServer(profile,
                                Guid.TryParse(config["Ingest:ServerId"],out var id) ? id : null,token);
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
                        { logger.LogWarning("Lobby identity unavailable ({Cause})",e.GetType().Name); }
                        (string? Mission,string? Phase,int? Count,string[]? Names) log=default;
                        try
                        {
                            log=sample.Read(logs,running);
                            if (config["GameHost:LogsPath"]==null && !sample.Attached)
                                log=sample.Read(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                                    "My Games","ArmaReforgerServer","logs"),running);
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                        { logger.LogWarning("Game log unavailable ({Cause})",e.GetType().Name); }
                        var query=await ServerSample.Query(port ?? sample.QueryPort ?? 17777,token);
                        var count=query.Count ?? log.Count;
                        if (count!=null)
                            live=JsonSerializer.Serialize(new { mission=log.Mission ?? query.Map, phase=log.Phase,
                                count, names=count==log.Count ? log.Names : null, capacity=query.Capacity ?? sample.Capacity,
                                source=sample.Source, config=sample.ConfigFound, a2s=query.Count!=null });
                    }
                    await using var command = database.CreateCommand("""
                        INSERT INTO gc.game_host_status(checked_at,process_started_at,server_id,max_players,launch_mods,live) VALUES(now(),$1,$2,$3,$4,$5)
                        ON CONFLICT(singleton) DO UPDATE SET checked_at=excluded.checked_at,
                            process_started_at=excluded.process_started_at,server_id=excluded.server_id,max_players=excluded.max_players,launch_mods=excluded.launch_mods,live=excluded.live
                        """);
                    command.Parameters.AddWithValue(NpgsqlDbType.TimestampTz,(object?)started ?? DBNull.Value);
                    command.Parameters.AddWithValue(NpgsqlDbType.Uuid,(object?)server ?? DBNull.Value);
                    command.Parameters.AddWithValue(NpgsqlDbType.Integer,(object?)capacity ?? DBNull.Value);
                    command.Parameters.AddWithValue(NpgsqlDbType.Jsonb,(object?)ReadLaunchMods(@"C:\steamCMD\steamapps\common\Arma Reforger Server\configs\new-modpack.json") ?? DBNull.Value);
                    command.Parameters.AddWithValue(NpgsqlDbType.Jsonb,(object?)live ?? DBNull.Value);
                    await command.ExecuteNonQueryAsync(token);
                }
                catch (Exception e) when (!token.IsCancellationRequested)
                {
                    logger.LogWarning("Game host status unavailable ({Cause})",e.GetType().Name);
                }
            } while (await timer.WaitForNextTickAsync(token));
        }
        finally { sample?.Dispose(); }
    }

    // The launcher writes the private config beside the capture profile just
    // before starting the server. Never publish its contents or reuse an old launch.
    internal static int? ReadCapacity(string profile,DateTime started)
    {
        try
        {
            var root=Directory.GetParent(Path.TrimEndingDirectorySeparator(profile));
            if (root==null || !File.Exists(Path.Combine(root.FullName,"gc-launch.active"))) return null;
            var file=new FileInfo(Path.Combine(root.FullName,"gc-launch.generated.json"));
            if (!file.Exists || file.Length>2*1024*1024 || file.LastWriteTimeUtc>started ||
                started-file.LastWriteTimeUtc>TimeSpan.FromMinutes(1)) return null;
            using var stream=file.OpenRead();
            using var json=JsonDocument.Parse(stream);
            if (json.RootElement.ValueKind==JsonValueKind.Object && json.RootElement.TryGetProperty("game",out var game)
                && game.ValueKind==JsonValueKind.Object && game.TryGetProperty("maxPlayers",out var limit)
                && limit.ValueKind==JsonValueKind.Number && limit.TryGetInt32(out var count) && count>0)
                return count;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return null;
    }

    internal static string? ReadLaunchMods(string path)
    {
        try
        {
            var file=new FileInfo(path);
            if(!file.Exists || file.Length>2*1024*1024) return null;
            using var stream=file.OpenRead();
            using var doc=JsonDocument.Parse(stream);
            var mods=new Dictionary<string,string>();
            foreach(var mod in doc.RootElement.GetProperty("game").GetProperty("mods").EnumerateArray())
            {
                if(mod.GetProperty("modId").GetString() is not {Length:16} id || !id.All(Uri.IsHexDigit)) continue;
                id=id.ToUpperInvariant();
                mods[id]=mod.TryGetProperty("name",out var label) && label.GetString() is {Length:>0 and <=128} name ? name : id;
            }
            return JsonSerializer.Serialize(mods);
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException)
        { return null; }
    }

    private static DateTime? ServerStart()
    {
        var servers = Process.GetProcessesByName("ArmaReforgerServer");
        try
        {
            // Ambiguous hosts must not associate a different process with this profile.
            return servers.SingleOrDefault()?.StartTime.ToUniversalTime();
        }
        finally { foreach (var process in servers) process.Dispose(); }
    }
}
