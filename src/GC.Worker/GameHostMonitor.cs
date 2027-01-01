using System.Text.Json;
using GC.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace GC.Worker;

internal sealed class GameHostMonitor(NpgsqlDataSource database, IConfiguration config,
    ILogger<GameHostMonitor> logger) : BackgroundService
{
    internal static string[] LogRoots(IConfiguration config,string profile) =>
        config["GameHost:LogsPath"] is {Length:>0} path ? [Path.GetFullPath(path)] :
            [Path.GetFullPath(Path.Combine(profile,"..","logs")),
             Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),"My Games","ArmaReforgerServer","logs")];

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        var profile=config["Delivery:ProfilePath"]!;
        DateTime? sampledStart=null;
        int? capacity=null;
        var logs=LogRoots(config,profile);
        var addons=config["GameHost:AddonsPath"] ?? Path.GetFullPath(Path.Combine(profile,"..","addons"));
        string? installed=null,scenarios=null;
        var nextScan=DateTime.MinValue;
        var nextPrune=DateTime.MinValue;
        var port=config.GetValue<int?>("GameHost:QueryPort");
        ServerSample? sample=null;
        ServerResources? previous=null;
        try
        {
            do
            {
                try
                {
                    var (started,resources)=ServerResources.Read();
                    Guid? server = null;
                    string? live=null;
                    int? count=null;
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
                            foreach(var root in logs)
                            {
                                log=sample.Read(root,running);
                                if(sample.Attached)break;
                            }
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                        { logger.LogWarning("Game log unavailable ({Cause})",e.GetType().Name); }
                        var query=await ServerSample.Query(port ?? sample.QueryPort ?? 17777,token);
                        count=query.Count ?? log.Count;
                        if (count!=null)
                            live=JsonSerializer.Serialize(new { mission=log.Mission ?? query.Map, phase=log.Phase,
                                count, names=count==log.Count ? log.Names : null, capacity=query.Capacity ?? sample.Capacity,
                                source=sample.Source, config=sample.ConfigFound, a2s=query.Count!=null });
                    }
                    if(DateTime.UtcNow>=nextScan)
                    {
                        var modes=new List<WorkshopMode>();
                        installed=ReadInstalledMods(addons,modes);
                        scenarios=installed==null ? null : JsonSerializer.Serialize(modes,ManualMissions.Json);
                        nextScan=DateTime.UtcNow.AddSeconds(30);
                    }
                    await using var command = database.CreateCommand("""
                        INSERT INTO gc.game_host_status(checked_at,process_started_at,server_id,max_players,launch_mods,live,installed_mods,workshop_scenarios,sampling)
                        VALUES(now(),$1,$2,$3,$4,$5,$6,$7,$8)
                        ON CONFLICT(singleton) DO UPDATE SET checked_at=excluded.checked_at,
                            process_started_at=excluded.process_started_at,server_id=excluded.server_id,max_players=excluded.max_players,
                            launch_mods=excluded.launch_mods,live=excluded.live,installed_mods=excluded.installed_mods,
                            workshop_scenarios=excluded.workshop_scenarios,sampling=excluded.sampling
                        """);
                    command.Parameters.AddWithValue(NpgsqlDbType.TimestampTz,(object?)started ?? DBNull.Value);
                    command.Parameters.AddWithValue(NpgsqlDbType.Uuid,(object?)server ?? DBNull.Value);
                    command.Parameters.AddWithValue(NpgsqlDbType.Integer,(object?)capacity ?? DBNull.Value);
                    command.Parameters.AddWithValue(NpgsqlDbType.Jsonb,(object?)ReadLaunchMods(@"C:\steamCMD\steamapps\common\Arma Reforger Server\configs\new-modpack.json") ?? DBNull.Value);
                    command.Parameters.AddWithValue(NpgsqlDbType.Jsonb,(object?)live ?? DBNull.Value);
                    command.Parameters.AddWithValue(NpgsqlDbType.Jsonb,(object?)installed ?? DBNull.Value);
                    command.Parameters.AddWithValue(NpgsqlDbType.Jsonb,(object?)scenarios ?? DBNull.Value);
                    command.Parameters.AddWithValue(NpgsqlDbType.Jsonb,(object?)sample?.Sampling(server.HasValue,resources!=null) ?? DBNull.Value);
                    await command.ExecuteNonQueryAsync(token);
                    if(server is Guid host && resources!=null)
                        await resources.Write(database,host,previous,count,token);
                    previous=resources;
                    if (server is Guid active && sample?.Performance is {} performance)
                        await performance.Flush(database,active,token);
                    if (DateTime.UtcNow>=nextPrune)
                    {
                        await using var prune=database.CreateCommand("""
                            DELETE FROM gc.server_performance WHERE ctid IN
                                (SELECT ctid FROM gc.server_performance WHERE measured_at<now()-interval '90 days' LIMIT 10000);
                            DELETE FROM gc.server_resource_samples WHERE ctid IN
                                (SELECT ctid FROM gc.server_resource_samples WHERE measured_at<now()-interval '90 days' LIMIT 10000)
                            """);
                        prune.CommandTimeout=5;
                        nextPrune=DateTime.UtcNow.AddMinutes(10);
                        await prune.ExecuteNonQueryAsync(token);
                    }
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

    // Workshop projects may use dev.gproj or another name. A folder suffix also
    // identifies a mod while its project file is being replaced during an update.
    internal static string? ReadInstalledMods(string root,List<WorkshopMode>? modes=null)
    {
        var mods=new Dictionary<string,string>();
        try
        {
            foreach(var folder in new DirectoryInfo(root).EnumerateDirectories())
            {
                if((folder.Attributes&FileAttributes.ReparsePoint)!=0)continue;
                var split=folder.Name.LastIndexOf('_');
                var suffix=folder.Name[(split+1)..].ToUpperInvariant();
                string? id=LaunchMods.Valid(suffix)?suffix:null;
                string? title=null;
                try
                {
                    foreach(var file in folder.EnumerateFiles("*.gproj"))
                    {
                        if((file.Attributes&FileAttributes.ReparsePoint)!=0)continue;
                        using var reader=file.OpenText();
                        var header=new char[8192];
                        var text=new string(header,0,reader.ReadBlock(header,0,header.Length));
                        string? project=null,label=null;
                        foreach(var line in text.Split('\n'))
                        {
                            var field=line.Trim().Split([' ','\t'],2,StringSplitOptions.RemoveEmptyEntries);
                            if(field.Length!=2)continue;
                            var value=field[1].Trim('"');
                            if(field[0]=="GUID" && LaunchMods.Valid(value))project=value.ToUpperInvariant();
                            if(field[0]=="TITLE" && value.Length is >0 and <=128 && !value.Any(char.IsControl))label=value;
                            if(field[0]=="Dependencies")break;
                        }
                        if(project==null || (id!=null && project!=id))continue;
                        id=project;
                        title=label;
                        break;
                    }
                }
                catch(Exception e) when(e is IOException or UnauthorizedAccessException) { }
                if(id==null)continue;
                var name=split is >0 and <=128 && suffix==id ? folder.Name[..split] : id;
                if(title!=null)mods[id]=title;
                else mods.TryAdd(id,name);
                if(modes!=null && modes.Count<512 && ReadMode(folder,id,mods[id]) is {} mode)modes.Add(mode);
            }
            return JsonSerializer.Serialize(mods);
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException) { return null; }
    }

    internal sealed record WorkshopMode(string Id,string Name,List<ManualMissions.Map> Maps);

    // Publish only validated resource IDs and labels from each addon's Workshop manifest.
    private static WorkshopMode? ReadMode(DirectoryInfo folder,string id,string fallback)
    {
        static string? Field(JsonElement item,string key) =>
            item.ValueKind==JsonValueKind.Object && item.TryGetProperty(key,out var field) &&
            field.ValueKind==JsonValueKind.String ? field.GetString()?.Trim() : null;
        try
        {
            var file=new FileInfo(Path.Combine(folder.FullName,"ServerData.json"));
            if(!file.Exists || file.Length>2*1024*1024 || (file.Attributes&FileAttributes.ReparsePoint)!=0)return null;
            using var stream=file.OpenRead();
            using var doc=JsonDocument.Parse(stream);
            var root=doc.RootElement;
            if(Field(root,"id")?.ToUpperInvariant()!=id || !root.TryGetProperty("revision",out var revision) ||
                revision.ValueKind!=JsonValueKind.Object || !revision.TryGetProperty("scenarios",out var list) ||
                list.ValueKind!=JsonValueKind.Array)return null;
            var maps=ManualMissions.WorkshopMaps(id,list);
            var name=Field(root,"name");
            if(string.IsNullOrEmpty(name) || name.Length>128 || name.Any(char.IsControl))name=fallback;
            return maps.Count==0 ? null : new(id,name,maps);
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

}
