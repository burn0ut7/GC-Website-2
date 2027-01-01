using GC.Infrastructure;
using GC.Web;
using GC.Worker;
using Npgsql;
using Discord;

// Use a disposable, empty local database.
var configFile=Path.GetTempFileName();
try {
    File.WriteAllText(configFile,"""{"game":{"password":"secret","mods":[{"modId":"abcdef0123456789","name":"Kit","extra":"secret"},{"modId":"bad"}]}}""");
    if(GameHostMonitor.ReadLaunchMods(configFile)!="""{"ABCDEF0123456789":"Kit"}""")throw new Exception("Unsafe baseline projection");
} finally { File.Delete(configFile); }
var addons=Directory.CreateTempSubdirectory("gc-installed-mods-");
try
{
    var dev=addons.CreateSubdirectory("Dev_abcdef0123456789");
    File.WriteAllText(Path.Combine(dev.FullName,"dev.gproj"),"""
        GameProject {
         GUID "ABCDEF0123456789"
         TITLE "Dev Kit"
         Dependencies {
          "1111111111111111"
         }
        }
        """);
    addons.CreateSubdirectory("FolderOnly_1234567890ABCDEF");
    addons.CreateSubdirectory("saves");
    addons.CreateSubdirectory("Base_58D0FB3206B6F859");
    var local=addons.CreateSubdirectory("Local");
    File.WriteAllText(Path.Combine(local.FullName,"addon.gproj"),"GUID \"2222222222222222\"\nTITLE \"Custom\"");
    var mods=System.Text.Json.JsonSerializer.Deserialize<Dictionary<string,string>>(GameHostMonitor.ReadInstalledMods(addons.FullName)!)!;
    if(mods.Count!=3 || mods["ABCDEF0123456789"]!="Dev Kit" || mods["1234567890ABCDEF"]!="FolderOnly" ||
        mods["2222222222222222"]!="Custom")throw new Exception("Wrong installed mod inventory");
    File.WriteAllText(Path.Combine(dev.FullName,"ServerData.json"),"""
        {"name":"Custom game","id":"abcdef0123456789","private":"ignored","revision":{"scenarios":[
          {"name":"Town","ownerId":"ABCDEF0123456789","gameId":"{0123456789ABCDEF}Missions/Town.conf"},
          {"name":"Duplicate","gameId":"{0123456789ABCDEF}Missions/Duplicate.conf"},
          {"name":"Other","ownerId":"1111111111111111","gameId":"{1234567890ABCDEF}Missions/Other.conf"},
          {"name":"Bad","gameId":"{1234567890ABCDEF}../Other.conf"},
          {"name":"Hill","gameId":"{2222222222222222}Missions/Hill.conf"}
        ]}}
        """);
    File.WriteAllText(Path.Combine(local.FullName,"ServerData.json"),"{broken");
    var modes=new List<GameHostMonitor.WorkshopMode>();
    GameHostMonitor.ReadInstalledMods(addons.FullName,modes);
    if(modes.Count!=1 || modes[0].Name!="Custom game" || modes[0].Maps.Count!=2 ||
        modes[0].Maps[1].Label!="Hill" || System.Text.Json.JsonSerializer.Serialize(modes).Contains("ignored"))
        throw new Exception("Wrong Workshop mode inventory");
    Console.WriteLine("Installed mods and Workshop scenario filtering passed.");
}
finally { addons.Delete(true); }
var connection = new NpgsqlConnectionStringBuilder(args.Single());
if (connection.Host!="127.0.0.1" || connection.Database!="gc_presence_test") throw new ArgumentException();
await using var db=Database.Open(connection.ConnectionString);
async Task Sql(string sql)
{
    await using var command=db.CreateCommand(sql);
    await command.ExecuteNonQueryAsync();
}
async Task Check(GamePresence expected,Guid? active=null)
{
    var actual=await GamePresence.Read(db,default,active);
    if (actual!=expected) throw new Exception($"Expected {expected}, got {actual}");
    Console.WriteLine(actual.Text);
}
await Sql("CREATE SCHEMA gc");
await Database.Migrate(db);
var performanceStart=new DateTime(2026,2,1,23,59,56,DateTimeKind.Utc);
var frames=new EnginePerformance(performanceStart);
frames.Observe("23:59:56.100 ENGINE       : CLI Params: -password private -port 2001");
frames.Observe("23:59:57.101 SCRIPT    (W): warning with private fields");
frames.Observe("23:59:59.102 SCRIPT    (E): private error");
frames.Observe("23:59:59.110 SCRIPT       : text FPS: 1.2, frame time (avg: 1 ms, min: 1 ms, max: 1 ms)");
frames.Observe("00:00:01.125 DEFAULT      : FPS: 53.2, frame time (avg: 18.8 ms, min: 8.1 ms, max: 601.1 ms), Mem: 2223404 kB, Player: 32, AI: 85, Veh: 4 (61), unrelated private fields");
frames.Observe("00:00:06.125 DEFAULT      : FPS: 61, frame time (avg: 16.3 ms, min: 9 ms, max: 29.6 ms)");
if(frames.Pending.Count!=2 || frames.Pending.First() is not {max:601.1,players:32,ai:85,vehicles:4,warnings:1,errors:1}
    || frames.Pending.First().at!=performanceStart.AddSeconds(5.125) || frames.Pending.Last() is not {players:null,warnings:0,errors:0}
    || System.Text.Json.JsonSerializer.Serialize(frames.Pending).Contains("private"))throw new Exception("Engine sample projection");
var metricsServer=Guid.NewGuid();
if(frames.Parsed!=2 || frames.Candidates!=3)throw new Exception("Engine diagnostic counts");
var extended=new EnginePerformance(performanceStart);
extended.Observe("23:59:57.444 DEFAULT      : FPS: 60.0, frame time (avg: 16.7 ms, min: 10 ms, max: 120.7 ms, mean: 14 ms, median: 16 ms), Mem: 4130001 kB, Player: 24, AI: 103, AIChar: 57, Veh: 19 (28)");
extended.Observe("23:59:58.999 DEFAULT      : FPS: 60.0, frame time (avg: 16.7 ms, max: 80 ms, median: 15 ms), Player: 24");
extended.Observe("23:59:59.123 DEFAULT      : FPS: 44.4, frame time (max: 36.6 ms, min: 4.8 ms, avg: 22.5 ms), AIChar: 9, Player: 4, Veh: 7, AI: 22");
if(extended.Pending.Count!=2 || extended.Pending.First() is not {memory:4130001,players:24,ai:103,vehicles:19,max:120.7}
    || extended.Pending.Last() is not {fps:44.4,min:4.8,avg:22.5,ai:22,vehicles:7,players:4})
    throw new Exception("Extended or reordered engine frame fields");
var firstSample=new ServerResources(performanceStart,performanceStart,TimeSpan.Zero,3000000000L){Network=[new("edge",100,200)]};
var secondSample=firstSample with {Measured=performanceStart.AddSeconds(10),Cpu=TimeSpan.FromSeconds(20),Network=[new("edge",1250100,5000200)]};
if(secondSample.Rates(firstSample)!=(1d,4d) || secondSample.Rates(null)!=default ||
    secondSample.Rates(firstSample with {Network=[new("other",0,0)]})!=default ||
    secondSample.Rates(firstSample with {Network=[new("edge",2500000,0)]})!=default ||
    secondSample.Rates(firstSample with {Measured=performanceStart.AddMinutes(-1)})!=default ||
    secondSample.Rates(firstSample with {Started=performanceStart.AddHours(-2)})!=default)throw new Exception("Network deltas");
if(secondSample.CpuPercent(firstSample,8)!=25 || secondSample.CpuPercent(null,8)!=null ||
    secondSample.CpuPercent(firstSample with {Started=performanceStart.AddMinutes(-2)},8)!=null ||
    secondSample.CpuPercent(firstSample with {Measured=performanceStart.AddMinutes(-2)},8)!=null ||
    firstSample.CpuPercent(secondSample,8)!=null)throw new Exception("Process deltas");
await firstSample.Write(db,metricsServer,null,null,default);
await secondSample.Write(db,metricsServer,firstSample,17,default);
await secondSample.Write(db,metricsServer,firstSample,17,default);
await using(var verify=db.CreateCommand("""
    SELECT count(*)=2 AND count(cpu_percent)=1 AND max(working_set_bytes)=3000000000 AND max(players)=17
        AND count(receive_mbps)=1 AND max(receive_mbps)=1 AND max(send_mbps)=4
    FROM gc.server_resource_samples
    """))if(await verify.ExecuteScalarAsync() is not true)throw new Exception("Process sample persistence");
await frames.Flush(db,metricsServer,default);
frames.Observe("00:00:06.125 DEFAULT      : FPS: 61, frame time (avg: 16.3 ms, min: 9 ms, max: 29.6 ms)");
await frames.Flush(db,metricsServer,default);
await using(var verify=db.CreateCommand("SELECT count(*)=2 AND sum(warnings)=1 AND max(players)=32 FROM gc.server_performance"))
    if(await verify.ExecuteScalarAsync() is not true)throw new Exception("Stats replay must be idempotent");
await Check(GamePresence.Unknown);
await Sql("INSERT INTO gc.game_host_status(checked_at) VALUES(now())");
await Check(new(UserStatus.DoNotDisturb,"Server offline"));
var launchServer=Guid.NewGuid();
await Sql($$"""
    INSERT INTO gc.catalog_missions(id,repository,scenario_guid,world_guid,scenario_path,name,author,description,tags,metadata,source_hash)
    VALUES(gen_random_uuid(),'local/manual','0123456789ABCDEF','0123456789ABCDEF','Test.conf','Test','Test','',ARRAY[]::text[],'{}','fixture');
    INSERT INTO gc.mission_launch_requests(request_id,server_id,catalog_id,requester_identity,manifest)
    SELECT gen_random_uuid(),'{{launchServer}}',id,'website:'||gen_random_uuid(),'{}' FROM gc.catalog_missions LIMIT 1;
    """);
async Task Bot(string expected)
{
    var actual=await GamePresence.ForDiscord(db,launchServer,default);
    if(actual.Text!=expected) throw new Exception($"Expected {expected}, got {actual}");
}
await Bot("Mission launch queued");
await Sql("UPDATE gc.mission_launch_requests SET status='running',claimed_at=now()");
await Bot("Preparing mission");
await Sql("""UPDATE gc.mission_launch_requests SET outcome='{"progress":{"serverUpdate":{"state":"updating","percent":42}}}'""");
await Bot("Updating Arma Reforger Server · 42%");
await Sql("""UPDATE gc.mission_launch_requests SET outcome='{"progress":{"startup":{"phase":"Downloading","activeMod":"Kit","mods":[{"name":"Kit","percent":37},{"name":"Other"}]}}}'""");
await Bot("Downloading Kit · 37%");
await Check(GamePresence.Offline);
if(await GamePresence.ForDiscord(db,Guid.NewGuid(),default)!=GamePresence.Offline) throw new Exception("Wrong launch server");
foreach(var (phase,label) in new[] {
    ("Starting","Starting server"),("CheckingMods","Checking Workshop mods"),
    ("ModsReady","Workshop mods ready · Loading world"),("LoadingWorld","Loading mission world"),
    ("WorldLoaded","World loaded · Connecting server"),("Online","Server online · Waiting for mission confirmation"),
    ("Acknowledged","Server online · Verifying mission startup") })
{
    await Sql($$"""UPDATE gc.mission_launch_requests SET outcome='{"progress":{"startup":{"phase":"{{phase}}" } } }'""");
    await Bot(label);
}
await Sql("UPDATE gc.mission_launch_requests SET claimed_at=now()-interval '20 minutes'");
await Bot("Server offline");
await Sql("UPDATE gc.mission_launch_requests SET status='failed',finished_at=now()");
await Bot("Mission launch failed");
await Sql("UPDATE gc.mission_launch_requests SET status='completed'");
await Sql("""
    UPDATE gc.game_host_status SET server_id=gen_random_uuid(),process_started_at=now()-interval '1 minute';
    INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records)
    SELECT server_id,gen_random_uuid(),'history',0,'{"missionName":"Old","connectedPlayers":12}','',
        extract(epoch from now())::bigint-500,false,false,0 FROM gc.game_host_status;
    """);
await Check(new(UserStatus.Online,"Server starting"));
await Bot("Server online · Mission loaded");
await Sql("""
    INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records)
    SELECT server_id,'fa2bb39c-8c1b-4d6c-a056-6150d060a690','history',0,'{"missionName":"  Hill   72 ","connectedPlayers":1}','',
        extract(epoch from now())::bigint-10,false,false,0 FROM gc.game_host_status;
    INSERT INTO gc.ingest_receipts(server_id,stream,recording_id,revision,sha256,byte_count,archive_name)
    SELECT server_id,stream,mission_id,revision,'mock',1,'mock' FROM gc.mission_batches;
    """);
var session=Guid.Parse("fa2bb39c-8c1b-4d6c-a056-6150d060a690");
await Check(new(UserStatus.Online,"Hill 72 · 1 player",true,null,1,session));
await Bot("Hill 72 · 1 player");
await Check(GamePresence.Waiting,Guid.NewGuid());
await Sql($$"""
    INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records)
    SELECT server_id,'{{session}}','stats',1,'{"durationSeconds":60}','',
        extract(epoch from now())::bigint-60,false,false,0 FROM gc.game_host_status;
    INSERT INTO gc.ingest_receipts(server_id,stream,recording_id,revision,sha256,byte_count,archive_name)
    SELECT server_id,stream,mission_id,revision,'stats',1,'stats' FROM gc.mission_batches WHERE stream='stats';
    INSERT INTO gc.mission_players(server_id,mission_id,revision,identity,name,counters,details)
    SELECT server_id,'{{session}}',1,name,name,'{}',details::jsonb FROM gc.game_host_status CROSS JOIN
        (VALUES ('Present','{"assignments":[{"untilSeconds":4},{"untilSeconds":60}]}'),
                ('Left','{"assignments":[{"untilSeconds":42}]}')) AS players(name,details);
    """);
async Task CheckPlayers(string expected)
{
    var pages=await DiscordPlayers.Read(db,await GamePresence.Read(db,default),default);
    if (pages.Length!=1 || pages[0]!=expected) throw new Exception(string.Join("/",pages));
}
await CheckPlayers("**GC server · 1 player**\n`Present`");
await Sql("UPDATE gc.ingest_receipts SET received_at=now()-interval '5 minutes' WHERE stream='stats'");
await CheckPlayers(DiscordPlayers.Unavailable);
var names=Enumerable.Range(0,200).Select(i=>$"Player {i:D3} @everyone").ToList();
var pages=DiscordPlayers.Format(names,200);
if (pages.Length<2 || pages.Any(p=>p.Length>2000) || names.Any(n=>pages.Count(p=>p.Contains(n))!=1)
    || DiscordPlayers.Format(names,201).Single()!=DiscordPlayers.Unavailable)
    throw new Exception("Roster pagination or count mismatch");
await Sql("UPDATE gc.game_host_status SET max_players=100");
foreach (var (phase,label) in new[] { ("PREGAME","Preview"),("SLOTTING","Slotting"),("BRIEFING","Briefing"),
    ("GAME","Game"),("POSTGAME","Debrief"),("UNKNOWN",null) })
{
    await Sql($$"""
        UPDATE gc.mission_batches SET header='{"missionName":"Hill 72","connectedPlayers":1,
            "phases":[{"phase":"GAME"},{"phase":"{{phase}}"}]}'
        WHERE mission_id='{{session}}';
        """);
    var suffix=label==null ? "" : " · "+label;
    await Check(new(UserStatus.Online,"Hill 72 (1/100)"+suffix,true,label,1,session));
}
await Sql("UPDATE gc.ingest_receipts SET received_at=now()-interval '5 minutes'");
await Check(GamePresence.Waiting);
await Sql("""UPDATE gc.mission_batches SET header='{"missionName":"Hill 72","connectedPlayers":1,"phases":[{"phase":"POSTGAME"}]}'""");
await Check(GamePresence.Waiting);
await Check(new(UserStatus.Online,"Hill 72 (1/100) · Debrief",true,"Debrief",1,session),session);
await Sql("UPDATE gc.mission_batches SET header='{\"missionName\":\"Hill 72\",\"connectedPlayers\":0}'");
await Check(new(UserStatus.Online,"Hill 72 (0/100)",true,null,0,session));
await CheckPlayers("No players are on the GC server.");
await Sql("UPDATE gc.mission_batches SET finished=true");
await Check(new(UserStatus.Online,"Server online · Mission ended"));
await Sql("UPDATE gc.game_host_status SET process_started_at=null");
await Check(GamePresence.Offline);
await CheckPlayers("The GC server is offline.");
await Sql("UPDATE gc.game_host_status SET checked_at=now()-interval '1 minute'");
await Check(GamePresence.Unknown);
var text=GamePresence.Online(string.Concat(Enumerable.Repeat("😀",90)),45,"BRIEFING",capacity:80).Text;
if (text.Length>128 || !text.EndsWith("… (45/80) · Briefing") || text.Contains('�')) throw new Exception(text);
if (GamePresence.Online("GCTC (1-90) Proving Grounds",0,"PREGAME",capacity:100).Text
    !="GCTC Proving Grounds (0/100) · Preview") throw new Exception("Activity layout");
foreach (var (mission,expected) in new[] {
    ("TVT (30-60) Barn Busters","TVT Barn Busters"),
    ("CO-OP (8 – 16) Hill 72 (Night)","CO-OP Hill 72 (Night)"),
    ("TVT32 Bridge","TVT Bridge"),
    ("Operation (1940-1945)","Operation (1940-1945)"),
    ("TVT Hill 72","TVT Hill 72") })
{
    var activity=GamePresence.Online(mission,0,"POSTGAME",capacity:100).Text;
    if (activity!=expected+" (0/100) · Debrief") throw new Exception(activity);
    Console.WriteLine(activity);
}
if (GamePresence.Online("Hill",3,"GAME",capacity:2).Text!="Hill · 3 players · Game")
    throw new Exception("Invalid capacity");

var root=Directory.CreateTempSubdirectory("gc-presence-");
var profile=root.CreateSubdirectory("profile").FullName;
var config=Path.Combine(root.FullName,"gc-launch.generated.json");
var marker=Path.Combine(root.FullName,"gc-launch.active");
try
{
    File.WriteAllText(config,"""{"game":{"maxPlayers":96,"password":"unused"}}""");
    var start=File.GetLastWriteTimeUtc(config).AddSeconds(1);
    if (GameHostMonitor.ReadCapacity(profile,start)!=null) throw new Exception("Missing active launch");
    File.WriteAllText(marker,"Launch");
    if (GameHostMonitor.ReadCapacity(profile,start)!=96 || GameHostMonitor.ReadCapacity(profile,start.AddMinutes(2))!=null
        || GameHostMonitor.ReadCapacity(profile,start.AddSeconds(-2))!=null) throw new Exception("Launch association");
    foreach (var invalid in new[]{"{","{}","""{"game":{"maxPlayers":0}}""","""{"game":{"maxPlayers":"bad"}}"""})
    {
        File.WriteAllText(config,invalid);
        if (GameHostMonitor.ReadCapacity(profile,DateTime.UtcNow.AddSeconds(1))!=null) throw new Exception("Bad config");
    }
    Console.WriteLine("Server capacity, active launch, fallback and activity layout passed.");
}
finally
{
    File.Delete(config);
    File.Delete(marker);
    Directory.Delete(profile);
    root.Delete();
}

await Sql("""
    UPDATE gc.game_host_status SET checked_at=now(),process_started_at=now(),server_id=null,
      live='{"mission":"Prop Hunt","phase":"GAME","count":2,"capacity":64,"names":["Zed","Ana"]}'
    """);
await Check(GamePresence.Online("Prop Hunt",2,"GAME",capacity:64));
var live=await GamePresence.Snapshot(db,default);
var card=ViewerEmbed.Build(live,null);
if (!card.Fields.Last().Value.Contains("Ana\nZed") || card.Timestamp==null || card.Fields[3].Value!="2/64"
    || !(await DiscordPlayers.Read(db,live,default)).Single().Contains("Ana"))
    throw new Exception("Viewer data");
var large=ViewerEmbed.Build(live with { Presence=GamePresence.Online("Test",200),
    Names=Enumerable.Repeat(new string('x',90),200).ToArray() },null);
if (large.Length>6000 || large.Fields.Any(f=>f.Value.Length>1024) || !large.Fields.Last().Value.Contains("/players"))
    throw new Exception("Embed overflow");
await Sql("""UPDATE gc.game_host_status SET live='{"mission":"Other","count":1,"names":null}'""");
await Check(GamePresence.Online("Other",1,capacity:100));
await Sql("UPDATE gc.game_host_status SET process_started_at=null");
await Check(GamePresence.Offline);
byte[] info=[255,255,255,255,0x49,17,.."Server\0Test mission\0folder\0game\0"u8,0,0,3,64];
if (ServerSample.Parse(info)!=("Test mission",3,64) || ServerSample.Parse(info[..^1])!=default)
    throw new Exception("A2S");
foreach (var (resource,title) in new[]{("$TTT:Worlds/TTT_Everon","Trouble in Terrorist Town"),
    ("$GrayPropHunt:Worlds/PH_Eden","Prop Hunt"),("$Custom:Worlds/Another_Map","Another Map")})
{
    var folder=Directory.CreateTempSubdirectory("gc-log-");
    var log=Path.Combine(folder.CreateSubdirectory("logs_1").FullName,"console.log");
    File.WriteAllText(log,$"""
        21:09:55.270  WORLD        : WORLD        : Entities load '{resource}.ent'
        21:10:04.461   SCRIPT       : SCR_BaseGameMode::OnGameStateChanged = GAME
        21:10:34.818   NETWORK      : ### Updating player: PlayerId=2, Name=Sample, rplIdentity=0x00000001, IdentityId=private
        21:10:34.818   NETWORK      : Players connected: 1 / 1
        """ + "\n");
    using (var tracker=new ServerSample())
    {
        var start=File.GetCreationTimeUtc(log);
        if (tracker.Read(folder.FullName,start.AddMinutes(5))!=default) throw new Exception("Old log");
        var result=tracker.Read(folder.FullName,start);
        if (result.Mission?.StartsWith(title)!=true || result.Count!=1 || result.Names is not ["Sample"] || result.Phase!="GAME")
            throw new Exception("Log projection: "+result);
        File.AppendAllText(log,"22:40:28.285 NETWORK      : Player disconnected: connectionID=1\n22:40:28.286 NETWORK      : Total number of players: 0\n");
        if (tracker.Read(folder.FullName,start).Names is not []) throw new Exception("Disconnect");
    }
    folder.Delete(true);
}
Console.WriteLine("Host-only activity, roster, embed limits, A2S and engine log transitions passed.");

if (OperatingSystem.IsWindows())
{
    var folder=Directory.CreateTempSubdirectory("gc-host-");
    var log=Path.Combine(folder.CreateSubdirectory("logs_2").FullName,"console.log");
    var settings=Path.Combine(folder.FullName,"Test server.json");
    File.WriteAllText(settings,"""{"a2s":{"port":17800},"game":{"scenarioId":"{ABC}Missions/AnotherMission.conf","maxPlayers":80,"password":"private"}}""");
    File.WriteAllText(log,$"21:09:52.100 ENGINE       : CLI Params: -config \"{settings}\" -logStats 5000 -maxFPS 60\n21:09:55.270 DEFAULT      : Entered online game state.\n");
    using (var tracker=new ServerSample())
    {
        var result=tracker.Read(folder.FullName,File.GetCreationTimeUtc(log));
        if (result.Mission!="Another Mission" || tracker.QueryPort!=17800 || tracker.Capacity!=80)
            throw new Exception("Launch configuration fallback");
        var safe=tracker.Sampling(true,true);
        if(!tracker.CaughtUp || !safe.Contains("\"logStats\":true") || safe.Contains("Test server") || safe.Contains("private"))
            throw new Exception("Only aggregate sampler diagnostics are allowed");
        File.AppendAllText(log,"21:10:00.222 WORLD        : Entities load 'Worlds/TTT_Everon.ent'\n");
        if (tracker.Read(folder.FullName,File.GetCreationTimeUtc(log)).Mission!="Trouble in Terrorist Town Everon")
            throw new Exception("World without a resource prefix");
    }
    folder.Delete(true);
}

// Optional full log replay without printing player identities.
foreach (var path in (Environment.GetEnvironmentVariable("GC_VIEWER_REPLAY") ?? "").Split(';',StringSplitOptions.RemoveEmptyEntries))
{
    using var tracker=new ServerSample();
    var file=new FileInfo(path);
    for (int i=0;;i++)
    {
        var sample=tracker.Read(file.Directory!.Parent!.FullName,file.CreationTimeUtc);
        if (sample.Count is null && i<256) continue;
        Console.WriteLine($"Replay: {sample.Mission}, {sample.Phase}, {sample.Names?.Length}/{sample.Count} names");
        if (sample.Mission==null || sample.Names?.Length!=sample.Count) throw new Exception("Incomplete log projection");
        break;
    }
}
