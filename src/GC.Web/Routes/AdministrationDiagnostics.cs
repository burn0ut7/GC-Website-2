using System.Diagnostics;
using System.Text.Json;
using GC.Infrastructure;
using Npgsql;

namespace GC.Web;

// Authenticated release check. Exercise the same read models as the workspace without
// issuing an administrator cookie or exporting subjects, log lines or record IDs.
internal static class AdministrationDiagnostics
{
    internal static async Task<JsonElement> Check(NpgsqlDataSource db,IConfiguration config,CancellationToken ct)
    {
        var timer=Stopwatch.StartNew();
        var elapsed=new Dictionary<string,long>();
        void Mark(string step){elapsed[step]=timer.ElapsedMilliseconds;timer.Restart();}
        var overview=await AdminStatistics.Summary(db,7,ct);
        Mark("overview");
        var runs=overview.GetProperty("sessions").EnumerateArray().ToArray();
        var players=await AdminStatistics.Players(db,7,null,null,ct);
        Mark("players");
        var guild=config["Discord:GuildId"]??"";
        var reviewed=new Dictionary<string,int>();
        foreach(var section in new[]{"accounts","media","activity"})
        {
            reviewed[section]=(await AdminModeration.List(db,guild,section,null,null,null,0,ct)).Rows.Count;
            Mark(section);
        }
        var issues=await AdminWorkspace.Issues(db,7,0,ct);
        Mark("issues");
        int packs;
        await using(var connection=await db.OpenConnectionAsync(ct))
            packs=(await LaunchMods.AllPacks(connection,null,ct)).Count;
        Mark("packs");

        var inspected=false;
        var log=false;
        var intervals=0;
        var frames=0;
        if(runs.Length>0)
        {
            var sample=runs.FirstOrDefault(s=>s.GetProperty("frame").ValueKind==JsonValueKind.Number,
                runs.FirstOrDefault(s=>s.GetProperty("fps").ValueKind==JsonValueKind.Number,runs[0]));
            var server=sample.GetProperty("server").GetGuid();
            var session=sample.GetProperty("session").GetGuid();
            if(await AdminPerformance.Read(db,server,session,ct) is {} report)
            {
                inspected=true;
                intervals=report.History.Count;
                frames=report.Frames.Count;
                Mark("session");
                var time=report.Frames.MaxBy(f=>f.MaxMs)?.At??report.History.MinBy(h=>h.Fps)?.At??0;
                var from=Math.Clamp((int)time-30,0,int.MaxValue-60);
                log=await AdminPerformance.Window(server,session,from,from+60,null,null,false,db,ct)
                    is IStatusCodeHttpResult {StatusCode:200};
                Mark("log");
            }
        }
        await using var recent=db.CreateCommand("""
            SELECT count(*), count(*) FILTER(WHERE maximum_ms>=100),
                EXISTS(SELECT FROM gc.game_host_status WHERE checked_at>now()-interval '90 seconds' AND process_started_at IS NOT NULL)
            FROM gc.server_performance WHERE measured_at>now()-interval '10 minutes'
            """);
        await using var reader=await recent.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        var samples=reader.GetInt64(0);
        var longFrames=reader.GetInt64(1);
        var serverOnline=reader.GetBoolean(2);
        var admin=await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"Pages","admin.html"),ct);
        var missions=await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"dist","missions.html"),ct);
        var archive=admin.Contains("href=\"/missions/archive\"") && admin.Contains("id=\"workspace\"");
        var add=missions.Contains("id=\"addMission\"") && missions.Contains("id=\"manualDialog\"") &&
            missions.Contains("value=\"mode\"") && missions.Contains("value=\"pack\"");
        var verified=archive && add && packs>0 && (runs.Length==0 || inspected && log);
        return JsonSerializer.SerializeToElement(new {
            verified,archive,add,packs,serverOnline,samplesLastTenMinutes=samples,longFrames,
            sessions=runs.Length,linked=runs.Count(s=>s.GetProperty("mission").ValueKind==JsonValueKind.String),
            withFps=runs.Count(s=>s.GetProperty("fps").ValueKind==JsonValueKind.Number),
            players=players.GetArrayLength(),reviewed,issuesOnPage=issues.Rows.Count,
            inspected,log,intervals,frames,milliseconds=elapsed
        });
    }
}
