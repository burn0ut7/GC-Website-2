using GC.Infrastructure;
using GC.Web;
using Npgsql;
using Discord;

// Use a disposable, empty local database.
var connection = new NpgsqlConnectionStringBuilder(args.Single());
if (connection.Host!="127.0.0.1" || connection.Database!="gc_presence_test") throw new ArgumentException();
await using var db=Database.Open(connection.ConnectionString);
async Task Sql(string sql)
{
    await using var command=db.CreateCommand(sql);
    await command.ExecuteNonQueryAsync();
}
async Task Check(GamePresence expected)
{
    var actual=await GamePresence.Read(db,default);
    if (actual!=expected) throw new Exception($"Expected {expected}, got {actual}");
    Console.WriteLine(actual.Text);
}
await Sql("CREATE SCHEMA gc");
await Database.Migrate(db);
await Check(GamePresence.Unknown);
await Sql("INSERT INTO gc.game_host_status(checked_at) VALUES(now())");
await Check(GamePresence.Offline);
await Sql("""
    UPDATE gc.game_host_status SET server_id=gen_random_uuid(),process_started_at=now()-interval '1 minute';
    INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records)
    SELECT server_id,gen_random_uuid(),'history',0,'{"missionName":"Old","connectedPlayers":12}','',
        extract(epoch from now())::bigint-500,false,false,0 FROM gc.game_host_status;
    """);
await Check(new(UserStatus.Idle,"Server starting"));
await Sql("""
    INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records)
    SELECT server_id,gen_random_uuid(),'history',0,'{"missionName":"  Hill   72 ","connectedPlayers":1}','',
        extract(epoch from now())::bigint-10,false,false,0 FROM gc.game_host_status;
    INSERT INTO gc.ingest_receipts(server_id,stream,recording_id,revision,sha256,byte_count,archive_name)
    SELECT server_id,stream,mission_id,revision,'mock',1,'mock' FROM gc.mission_batches;
    """);
await Check(new(UserStatus.Online,"Hill 72 · 1 player",true));
await Sql("UPDATE gc.ingest_receipts SET received_at=now()-interval '5 minutes'");
await Check(GamePresence.Unknown);
await Sql("UPDATE gc.mission_batches SET header='{\"missionName\":\"Hill 72\",\"connectedPlayers\":0}'");
await Check(new(UserStatus.Online,"Hill 72 · 0 players",true));
await Sql("UPDATE gc.mission_batches SET finished=true");
await Check(new(UserStatus.Idle,"Mission ended"));
await Sql("UPDATE gc.game_host_status SET process_started_at=null");
await Check(GamePresence.Offline);
await Sql("UPDATE gc.game_host_status SET checked_at=now()-interval '1 minute'");
await Check(GamePresence.Unknown);
var text=GamePresence.Online(string.Concat(Enumerable.Repeat("😀",90)),45).Text;
if (text.Length>128 || !text.EndsWith("… · 45 players") || text.Contains('�')) throw new Exception(text);
