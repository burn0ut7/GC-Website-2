using GC.Infrastructure;
using Npgsql;
using System.Text.Json;

internal static class PlatformChecks
{
    internal static async Task Run(NpgsqlDataSource db,NpgsqlDataSource worker,NpgsqlDataSource owner)
    {
        // Verify the pinned capture contract as well as projection with the runtime grants.
        var server=Guid.NewGuid();
        var archive=Path.GetFullPath(Path.Combine(".local","platform-fixture",server.ToString("N")));
        foreach(var trusted in new[]{true,false})
        {
            var mission=Guid.NewGuid();
            var players=new[]{"psn","xbox","steam","unrecognised",""}.Select((platform,i)=>new
            {
                identity=Guid.NewGuid(),name="Test "+i,platform,
                steamId=i==2?"76561198000000251":"",
                playSeconds=0,walkMetres=0,driveMetres=0,pilotMetres=0,radioSecondsClientReported=0,
                shots=0,grenades=0,bandagesOthers=0,kills=0,aiKills=0,deathsByPlayers=0,deathsByAI=0,
                teamKills=0,deaths=0,commanderMissions=0,leaderMissions=0,assignments=Array.Empty<object>(),roles=Array.Empty<object>()
            }).ToArray();
            var bytes=JsonSerializer.SerializeToUtf8Bytes(new {
                schemaVersion=3,missionId=mission,world="Everon",startedAt=DateTimeOffset.UtcNow.ToUnixTimeSeconds()-5,
                revision=1,final=true,complete=true,durationSeconds=1,playtimeBasis="connectedDuringGame",
                population=new[]{new {fromSeconds=0,players=players.Length}},players,deaths=Array.Empty<object>()
            });
            using(var batch=LobbyBatch.Read(bytes))
                if(batch.Stream!="stats")throw new Exception("Not a stats payload");
            await Intake.Receive(db,archive,server,"stats",mission,1,bytes,default,trusted);
            await MissionProjection.ProjectNext(worker,archive,default);
            var rows=await AdminStatistics.Players(db,1,server,mission,default);
            var platforms=rows.EnumerateArray().OrderBy(r=>r.GetProperty("name").GetString())
                .Select(r=>r.GetProperty("platform").GetString()).ToArray();
            if(!(trusted?platforms is ["psn","xbox","steam","unknown","unknown"]:platforms.All(p=>p=="unknown")&&platforms.Length==5))
                throw new Exception("Unexpected platform projection "+string.Join(",",platforms));
        }
        Console.WriteLine("PASS dedicated platform stats through intake and projection, unknown and untrusted records");
        await Snapshots(db,worker,archive,server,owner);
    }

    private static async Task Snapshots(NpgsqlDataSource db,NpgsqlDataSource worker,string archive,Guid server,NpgsqlDataSource owner)
    {
        var mission=Guid.NewGuid();
        var startedAt=DateTimeOffset.UtcNow.ToUnixTimeSeconds()-120;
        var ids=Enumerable.Range(0,130).Select(_=>Guid.NewGuid()).ToArray();
        async Task Import(int revision,bool invalid=false)
        {
            var players=ids.Select((identity,i)=>new {
                identity,name="Fixture "+i,platform="steam",
                steamId=invalid && i==ids.Length-1?"76561197150000001":(76561198100001000L+i).ToString(),
                playSeconds=60,walkMetres=0,driveMetres=0,pilotMetres=0,radioSecondsClientReported=0,
                shots=revision,grenades=0,bandagesOthers=0,kills=0,aiKills=0,deathsByPlayers=0,deathsByAI=0,
                teamKills=0,deaths=0,commanderMissions=0,leaderMissions=0,roles=Array.Empty<object>(),
                assignments=new[]{new {
                    faction="US",groupId="",groupName="",leader="",role="",slotId=-1,fromSeconds=0,untilSeconds=60,
                    playSeconds=60,walkMetres=0,driveMetres=0,pilotMetres=0,radioSecondsClientReported=0,
                    shots=revision,grenades=0,bandagesOthers=0,kills=0,aiKills=0,deathsByPlayers=0,deathsByAI=0,
                    teamKills=0,deaths=0,commanderMissions=0,leaderMissions=0,ammo=Array.Empty<object>(),
                    service=new {version=3,matchShots=revision,adsSeconds=12}
                }}
            }).ToArray();
            var bytes=JsonSerializer.SerializeToUtf8Bytes(new {
                schemaVersion=3,missionId=mission,world="Everon",startedAt,revision,final=revision==4,
                complete=true,durationSeconds=60,playtimeBasis="connectedDuringGame",
                population=new[]{new {fromSeconds=0,players=players.Length}},players,deaths=Array.Empty<object>()
            });
            using var payload=LobbyBatch.Read(bytes);
            if(!await Intake.Receive(db,archive,server,"stats",mission,revision,bytes,default,true) ||
                !await MissionProjection.ProjectNext(worker,archive,default)) throw new Exception("Stats receipt was not processed");
        }

        async Task Verify(int revision)
        {
            await using var check=db.CreateCommand("""
                SELECT count(*),min(revision),max(revision) FROM gc.mission_players WHERE server_id=$1 AND mission_id=$2
                """);
            check.Parameters.AddWithValue(server);
            check.Parameters.AddWithValue(mission);
            await using var rows=await check.ExecuteReaderAsync();
            await rows.ReadAsync();
            if(rows.GetInt64(0)!=ids.Length || rows.GetInt32(1)!=revision || rows.GetInt32(2)!=revision)
                throw new Exception("Partial or stale stats snapshot");
            await rows.CloseAsync();
            var profile=JsonSerializer.SerializeToElement(await GameRecords.Player(db,ids[0].ToString(),default));
            if(profile.GetProperty("sessions").GetInt32()!=1 ||
               profile.GetProperty("service").GetProperty("matchShots").GetInt32()!=revision ||
               profile.GetProperty("service").GetProperty("adsSeconds").GetInt32()!=12)
                throw new Exception("Projected service counters lost or double counted");
        }

        await Import(2);
        if(await GameRecords.Player(db,ids[0].ToString(),default) !=null)throw new Exception("Unreported stats exposed");
        await using(var posted=owner.CreateCommand(ReportedFixtures.Posted(server)))await posted.ExecuteNonQueryAsync();
        await Verify(2);
        // The invalid observation comes after two flushed batches. The old
        // complete roster and its counters must survive the failed replacement.
        await Import(3,invalid:true);
        await Verify(2);
        await Import(4);
        await Import(1);
        await Verify(4);
        Console.WriteLine("PASS batched service projection, transaction rollback and out-of-order checkpoints");
    }
}
