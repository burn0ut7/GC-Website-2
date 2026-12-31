using GC.Infrastructure;
using Npgsql;
using System.Text.Json;

internal static class PlatformChecks
{
    internal static async Task Run(NpgsqlDataSource db,NpgsqlDataSource worker)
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
    }
}
