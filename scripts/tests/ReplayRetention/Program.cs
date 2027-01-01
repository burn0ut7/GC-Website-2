using System.Text.Json;
using GC.Infrastructure;
using Npgsql;

// Run only against a disposable local cluster. Refuse a database with an existing GC schema.
var port = int.Parse(args[0]);
await using var db = Database.Open($"Host=127.0.0.1;Port={port};Database=postgres;Username=postgres");
async Task<object?> Sql(string sql) => await db.CreateCommand(sql).ExecuteScalarAsync();
if (await Sql("SELECT EXISTS(SELECT FROM pg_namespace WHERE nspname='gc')") is true)
    throw new Exception("Expected empty test database");
await Sql("CREATE ROLE gc_worker");
await Database.Migrate(db);
var root = Directory.CreateTempSubdirectory("replay-retention-").FullName;
var archive = Directory.CreateDirectory(Path.Combine(root, "archive")).FullName;
var profile = Directory.CreateDirectory(Path.Combine(root, "profile")).FullName;
var telemetry = Directory.CreateDirectory(Path.Combine(profile, "Lobby2Telemetry")).FullName;
var server = Guid.NewGuid();
var old = Guid.NewGuid();
var active = Guid.NewGuid();
var pending = Guid.NewGuid();
var other = Guid.NewGuid();
File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(profile,"Lobby2History")).FullName,"server-id.txt"),server.ToString());
async Task<string> Seed(Guid host, Guid id, int revision, int days, string stream="telemetry", string status="projected")
{
    byte[] bytes = [1,2,3,(byte)revision];
    await Intake.Receive(db,archive,host,stream,id,revision,bytes,default);
    await Sql($"""
        UPDATE gc.ingest_receipts SET received_at=now()-interval '{days} days',status='{status}'
        WHERE server_id='{host}' AND stream='{stream}' AND recording_id='{id}' AND revision={revision}
        """);
    if (stream=="telemetry" && status=="projected")
        await Sql($"INSERT INTO gc.telemetry_batches VALUES ('{host}','{id}',{revision},'{{}}',0,1,0,1,false,0,'{{}}','{{}}','{old}')");
    var file = Path.Combine(Directory.CreateDirectory(Path.Combine(profile,OutboxDelivery.Folders[stream])).FullName,
        $"{id:D}-{stream}-{revision}."+(stream=="telemetry"?"l2t":"json"));
    if (host==server) File.WriteAllBytes(file,bytes);
    return file;
}
var first = await Seed(server,old,0,61);
var last = await Seed(server,old,1,60);
await Seed(other,old,0,1);
await Seed(server,active,0,65);
await Seed(server,active,1,59);
await Seed(server,pending,0,90,"telemetry","received_unvalidated");
var permanent = new List<string>();
foreach (var stream in new[]{"session","stats","history"})
    permanent.Add(await Seed(server,old,0,90,stream));
await Sql($"INSERT INTO gc.session_events VALUES ('{server}','{old}',1,10,'kill','a','b','kill event')");
await Sql($"INSERT INTO gc.mission_batches VALUES ('{server}','{old}','stats',0,'{{}}','world',0,true,true,0,null,null,null,null)");
const string player="player-retention";
await Sql($$$"""
    UPDATE gc.telemetry_batches SET record_count=1 WHERE recording_id='{{{old}}}';
    UPDATE gc.mission_batches SET hit_locations='{"2":"upperTorso"}' WHERE mission_id='{{{old}}}' AND stream='stats';
    INSERT INTO gc.session_events VALUES ('{{{server}}}','{{{old}}}',2,15,'kill','{{{player}}}','other','{"targetKind":"player"}');
    INSERT INTO gc.mission_players(server_id,mission_id,revision,identity,name,counters,recorded_combat,longest_kill_metres)
    VALUES ('{{{server}}}','{{{old}}}',0,'archive-player','Early player','{"aiKills":1}',
        '{"totals":{"longestAIKillMetres":385,"enemyAIKills":1}}',385);
    INSERT INTO gc.mission_players(server_id,mission_id,revision,identity,name,counters,hit_regions,details)
    VALUES ('{{{server}}}','{{{old}}}',0,'{{{player}}}','Player','{"kills":3}','{"upperTorso":{"dealt":1,"kills":1}}',
        '{"assignments":[{"service":{"version":3,"enemyPlayerKills":2,"longestPlayerKillMetres":425}}]}');
    """);
await Sql(ReportedFixtures.Posted(server));
async Task VerifyProfile(bool replay)
{
    var records=JsonSerializer.SerializeToElement(await GameRecords.PlayerSessions(db,player,0,default,compact:true));
    var row=records.GetProperty("sessions").EnumerateArray().Single();
    var profile=JsonSerializer.SerializeToElement(await GameRecords.Player(db,player,default));
    var activity=JsonSerializer.SerializeToElement(await GameRecords.Activity(db,player,default,"outcomes",null,null));
    if(profile.GetProperty("regions").GetProperty("upperTorso").GetProperty("Kills").GetInt32()!=1 ||
        activity.GetProperty("events")[0].GetProperty("region").GetString()!="upperTorso")
        throw new Exception("Replay expiry changed the recorded hit locations");
    var archived=JsonSerializer.SerializeToElement(await GameRecords.Player(db,"archive-player",default));
    var recovered=archived.GetProperty("bests").GetProperty("longestAIKillMetres");
    if(!recovered.GetProperty("FromLog").GetBoolean() || recovered.GetProperty("Value").GetDouble()!=385)
        throw new Exception("Recovered impact range was lost");
    if(row.GetProperty("sessionId").GetGuid()!=old || row.GetProperty("recordings").EnumerateArray().Any(r=>r.GetGuid()==old)!=replay ||
       profile.GetProperty("bests").GetProperty("longestPlayerKillMetres").GetProperty("Value").GetDouble()!=425 ||
       profile.GetProperty("service").GetProperty("enemyPlayerKills").GetInt32()!=2)
        throw new Exception("Replay availability must be independent of the player record");
}
await VerifyProfile(true);
await Sql("GRANT USAGE ON SCHEMA gc TO gc_worker; GRANT SELECT ON gc.ingest_receipts TO gc_worker");
await using var worker = Database.Open($"Host=127.0.0.1;Port={port};Database=postgres;Username=postgres;Options=-c role=gc_worker");
async Task Run(long retired,int cleared,int deferred)
{
    var result=await ReplayRetention.Run(worker,archive,profile,server,default);
    if(result!=(retired,cleared,deferred)) throw new Exception($"Unexpected cleanup {result}");
}
await Run(2,0,0);
await VerifyProfile(false);
if (!File.Exists(first) || await Sql("SELECT count(*) FROM gc.telemetry_batches") is not 3L) throw new Exception("Grace period or recording isolation");
File.WriteAllText(first+".ready","ready");
File.WriteAllText(last,"changed");
await Sql("UPDATE gc.expired_replay_files SET remove_after=now()");
await Run(0,0,2);
if(!File.Exists(first)||!File.Exists(last)) throw new Exception("Unsafe removal");
File.Delete(first+".ready");
File.WriteAllBytes(last,[1,2,3,1]);
await Sql("UPDATE gc.expired_replay_files SET remove_after=now()");
await Run(0,2,0);
await Run(0,0,0);
if (File.Exists(first)||File.Exists(last)||permanent.Any(path=>!File.Exists(path))||
    Directory.GetFiles(archive).Length!=7 || await Sql("SELECT count(*) FROM gc.ingest_receipts") is not 7L ||
    await Sql("SELECT detail FROM gc.session_events WHERE sequence=1") is not "kill event" ||
    await Sql("SELECT stream FROM gc.mission_batches") is not "stats")
    throw new Exception("Retention boundary failed");
await VerifyProfile(false);
var reimported = await Seed(server,old,0,61);
await Run(1,0,0);
await Seed(server,old,0,0);
await Sql("UPDATE gc.expired_replay_files SET remove_after=now()");
await Run(0,1,0);
if(!File.Exists(reimported) || Directory.GetFiles(archive).Length!=8) throw new Exception("Reimport was lost");
Console.WriteLine("Passed replay expiry, server isolation, incomplete delivery, retries, reimport, stats, history and kill preservation.");
await PlaybackBatches.Check(db, archive);
