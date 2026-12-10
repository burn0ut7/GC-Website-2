using System.Text.Json;
using GC.Infrastructure;

// Use an empty disposable database with no worker attached.
var connection = new Npgsql.NpgsqlConnectionStringBuilder(args.Single());
if (connection.Host != "127.0.0.1" || connection.Database != "gc_vote_test") throw new ArgumentException();
await using var db = Database.Open(connection.ConnectionString);
await using (var create = db.CreateCommand("CREATE SCHEMA gc")) await create.ExecuteNonQueryAsync();
await Database.Migrate(db);
await using (var seed = db.CreateCommand("""
    INSERT INTO gc.catalog_sources(repository,branch) VALUES ('Global-Conflicts-ArmA/gc-reforger-missions','dev');
    INSERT INTO gc.catalog_missions(id,repository,scenario_guid,world_guid,scenario_path,name,author,description,tags,metadata,source_hash)
    SELECT gen_random_uuid(),repository,guid,'0123456789ABCDEF','Missions/Test.conf','Test','Test','',ARRAY[]::text[],
        '{"data":{"addonCoverage":"runtime"}}','fixture'
    FROM gc.catalog_sources CROSS JOIN (VALUES ('5C50C66D8367E646'),('A16'),('5C50C66D8367E64Z')) AS scenarios(guid);
    """)) await seed.ExecuteNonQueryAsync();
var page = JsonSerializer.SerializeToElement(await MissionVoting.Candidates(db, 0, default, localLauncher: true));
var rows = page.GetProperty("rows");
if (rows.GetArrayLength() != 1) throw new Exception($"Unexpected candidate count {rows.GetArrayLength()}");
var card = JsonSerializer.Deserialize<JsonElement>(rows[0].GetString()!);
if (card.GetProperty("scenario").GetString() != "{5C50C66D8367E646}Missions/Test.conf")
    throw new Exception($"Wrong ballot scenario {card.GetProperty("scenario")}");
var winner = new MissionSelection.VoteWinner(Guid.NewGuid(), card.GetProperty("id").GetGuid());
if (await MissionSelection.QueueVoteWinner(db, MissionLaunchQueue.LocalLobby, winner, default, true) != "queued")
    throw new Exception("Vote winner was not queued");
Console.WriteLine("Valid ballot and winner accepted, malformed scenario IDs excluded.");
