using System.Diagnostics;
using System.Text.Json;
using GC.Infrastructure;
using Npgsql;

namespace GC.Web;

// Authenticated release check. Exercise the same read models as the workspace without
// issuing an administrator cookie or exporting subjects, log lines or record IDs.
internal static class AdministrationDiagnostics
{
    // Exercise the same binding, reader and filters as an authenticated
    // report. Never return the contents, subjects, file names or archive paths.
    internal static async Task<(bool Ok,object Summary)> LogCheck(NpgsqlDataSource db,IConfiguration config,CancellationToken ct)
    {
        await using var command=db.CreateCommand("""
            SELECT jsonb_build_object(
                'worker',(SELECT log_archive FROM gc.game_host_status WHERE singleton),
                'launches',count(*),'available',count(*) FILTER(WHERE removed_at IS NULL AND expires_at>now()),
                'rawBytes',coalesce(sum(source_bytes) FILTER(WHERE removed_at IS NULL),0),
                'zipBytes',coalesce(sum(zip_bytes) FILTER(WHERE removed_at IS NULL),0),
                'crashLogs',count(*) FILTER(WHERE crash_log),
                'linkedSessions',(SELECT count(*) FROM gc.mission_log_links),
                'sharedSessions',(SELECT count(*) FROM gc.mission_log_links WHERE missions>1),
                'disconnects',(SELECT count(*) FROM gc.server_disconnects),
                'flagged',(SELECT count(*) FROM gc.server_disconnects WHERE flagged),
                'unknown',(SELECT count(*) FROM gc.server_disconnects WHERE reason_group IS NULL),
                'pendingReasons',count(*) FILTER(WHERE NOT reasons_indexed AND removed_at IS NULL AND expires_at>now()),
                'codes',(SELECT jsonb_agg(b) FROM (SELECT reason_group AS g,reason_code AS c,count(*) AS n
                    FROM gc.server_disconnects WHERE reason_group IS NOT NULL GROUP BY 1,2 ORDER BY 3 DESC LIMIT 12) b),
                'networkSamples',(SELECT count(*) FROM gc.server_resource_samples WHERE receive_mbps IS NOT NULL AND send_mbps IS NOT NULL)
            )::text FROM gc.server_log_sets
            """);
        var totals=JsonSerializer.Deserialize<JsonElement>((string)(await command.ExecuteScalarAsync(ct))!);
        var excluded=JsonSerializer.SerializeToElement(await AdminStatistics.Archive(db,"excluded","",0,ct)).GetProperty("sessions");
        var eligible=excluded.EnumerateArray().All(x=>!x.GetProperty("counted").GetBoolean());
        await using var sample=db.CreateCommand("""
            SELECT server_id,mission_id FROM gc.mission_log_links l WHERE available
             AND NOT EXISTS(SELECT FROM gc.deleted_sessions d WHERE d.server_id=l.server_id AND d.mission_id=l.mission_id)
            ORDER BY closed_at DESC,mission_id LIMIT 1
            """);
        await using var row=await sample.ExecuteReaderAsync(ct);
        bool? console=null,download=null;
        if(await row.ReadAsync(ct))
        {
            var server=row.GetGuid(0);var session=row.GetGuid(1);
            await row.CloseAsync();
            if(config["Ingest:ArchivePath"] is {Length:>0} root && await ServerLogs.Find(db,server,session,ct) is {} launch)
            {
                try
                {
                    await using var stream=ServerLogs.Open(root,server,launch);
                    using var zip=new System.IO.Compression.ZipArchive(stream,System.IO.Compression.ZipArchiveMode.Read,true);
                    download=zip.Entries.Any(e=>e.FullName.Equals("console.log",StringComparison.OrdinalIgnoreCase));
                    var preview=await ServerLogs.Read(root,server,launch,"focused",null,0,false,ct);
                    var departures=await ServerLogs.Disconnects(db,server,session,0,false,ct);
                    console=preview.Rows.Count<=100 && departures.Rows.Count<=50;
                }
                catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidDataException)
                {console=false;}
            }
            else download=false;
        }
        return (eligible && console!=false && download!=false,
            new {totals,console,download,excludedOnPage=excluded.GetArrayLength(),excludedFilter=eligible});
    }

    internal static async Task<JsonElement> Check(NpgsqlDataSource db,IConfiguration config,CancellationToken ct,
        DiscordRoleGateway? gateway=null,AccountRoles? roles=null)
    {
        var timer=Stopwatch.StartNew();
        var elapsed=new Dictionary<string,long>();
        void Mark(string step){elapsed[step]=timer.ElapsedMilliseconds;timer.Restart();}
        var overview=await AdminStatistics.Summary(db,7,ct);
        Mark("overview");
        var runs=overview.GetProperty("sessions").EnumerateArray().ToArray();
        var host=overview.GetProperty("host");
        var sampling=host.ValueKind==JsonValueKind.Object ? host.GetProperty("sampling") : default;
        // Only the following typed counters may cross the operations boundary.
        bool? Flag(string name)=>sampling.ValueKind==JsonValueKind.Object && sampling.TryGetProperty(name,out var value)
            && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;
        long? Count(string name)=>sampling.ValueKind==JsonValueKind.Object && sampling.TryGetProperty(name,out var value)
            && value.ValueKind==JsonValueKind.Number && value.TryGetInt64(out var n) ? n : null;
        var processSamples=0;
        var cpuSamples=0;
        var hourSessions=0;
        if(host.ValueKind==JsonValueKind.Object && host.GetProperty("server").ValueKind==JsonValueKind.String)
        {
            var active=host.GetProperty("server").GetGuid();
            var end=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var process=await AdminPerformance.Resources(db,active,end-3600,end,ct);
            processSamples=process.Count;
            cpuSamples=process.Count(p=>p.Cpu.HasValue);
            hourSessions=(await AdminStatistics.Overlapping(db,active,end-3600,end,ct)).GetArrayLength();
            Mark("hour");
        }
        var players=await AdminStatistics.Players(db,7,null,null,ct);
        Mark("players");
        // Check the published assets and all three private read models without
        // issuing a session, returning an account identifier or exporting results.
        var page=await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"Pages","player.html"),ct);
        var assets=page.Contains("/player.mjs") && page.Contains("id=\"sections\"") &&
            new[]{"admin-logs.mjs","player.mjs","player-panels.mjs","player-stats.mjs","player-tables.mjs","player-gm.mjs","player.css",
                "game-record.js","mission-panels.mjs","mission-report.css","combat-activity.mjs","hit-locations.mjs",
                "hit-silhouette.mjs","playback-unit-activity.mjs","leaderboard.mjs","leaderboard-stats.mjs","leaderboard-dialogs.mjs"}
                .All(name=>File.Exists(Path.Combine(AppContext.BaseDirectory,"dist",name)));
        // Exercise the guest and linked-reader views without minting a session or returning identifiers.
        var guest=await PlayerProfileRoutes.Page(page,db,false,false,null,ct);
        var publicDirectory=guest.Contains("data-public=\"true\"") && !guest.Contains("data-self=") && !guest.Contains("data-write=");
        bool? personalRank=null;
        await using(var sample=db.CreateCommand("""
            SELECT e.user_id,v.identity FROM gc.external_identities e
            JOIN gc.verified_game_identities v ON v.steam_id=e.subject
            WHERE e.provider='steam' LIMIT 1
            """))
        await using(var linked=await sample.ExecuteReaderAsync(ct))
        {
            if(await linked.ReadAsync(ct))
            {
                var user=linked.GetGuid(0);
                var identity=linked.GetGuid(1);
                await linked.CloseAsync();
                var view=await PlayerProfileRoutes.Page(page,db,false,false,user,ct);
                personalRank=view.Contains($"data-self=\"{identity:D}\"") && !view.Contains("data-write=");
            }
        }
        await using var probe=db.CreateCommand("""
            SELECT p.identity FROM gc.mission_players p
            JOIN gc.mission_batches b USING(server_id,mission_id,revision)
            WHERE b.stream='stats' AND p.identity<>''
              AND EXISTS (SELECT FROM gc.reported_missions d WHERE d.server_id=p.server_id AND d.mission_id=p.mission_id)
            ORDER BY p.longest_kill_metres DESC NULLS LAST LIMIT 1
            """);
        var subject=await probe.ExecuteScalarAsync(ct) as string;
        bool profile=false,history=false,breakdown=false,combatActivity=false,rangeAvailable=false,rangeVerified=false,fromLog=false;
        if(subject!=null)
        {
            var summary=await GameRecords.Player(db,subject,ct);
            var player=JsonSerializer.SerializeToElement(summary,JsonSerializerOptions.Web);
            profile=summary!=null && player.GetProperty("sessions").GetInt32()>0;
            var records=JsonSerializer.SerializeToElement(await GameRecords.PlayerSessions(db,subject,0,ct,compact:true,sort:"longestKillMetres"))
                .GetProperty("sessions");
            history=records.GetArrayLength() is >0 and <=50;
            if(history)
            {
                var detail=await GameRecords.Player(db,subject,ct,server:records[0].GetProperty("serverId").GetGuid(),
                    session:records[0].GetProperty("sessionId").GetGuid());
                var single=JsonSerializer.SerializeToElement(detail,JsonSerializerOptions.Web);
                breakdown=detail!=null && single.GetProperty("sessions").GetInt32()==1;
                var activity=await GameRecords.Activity(db,subject,ct,"outcomes",null,null);
                combatActivity=activity!=null && JsonSerializer.SerializeToElement(activity,JsonSerializerOptions.Web)
                    .GetProperty("events").GetArrayLength()<=25;
                if (profile && breakdown && records[0].GetProperty("longestKillMetres") is {ValueKind:JsonValueKind.Number} range)
                {
                    rangeAvailable=true;
                    var keys=new[]{"longestPlayerKillMetres","longestAIKillMetres"};
                    bool Matches(JsonElement data)=>keys.Any(key=>data.GetProperty("bests").TryGetProperty(key,out var best)
                        && best.GetProperty("value").GetDouble()==range.GetDouble());
                    rangeVerified=Matches(player) && Matches(single) &&
                        single.GetProperty("recent")[0].GetProperty("longest").GetDouble()==range.GetDouble();
                    fromLog=single.GetProperty("coverage").GetProperty("recovered").GetInt32()>0;
                }
            }
        }
        var guild=config["Discord:GuildId"]??"";
        Mark("profiles");
        bool? gmHistory=null;
        await using(var sample=db.CreateCommand("""
            SELECT e.actor FROM gc.session_events e
            WHERE e.event_type='admin' AND e.actor<>'' AND e.actor<>'00000000-0000-0000-0000-000000000000'
              AND gc.profile_gm_event(e.detail::jsonb)
              AND split_part(e.detail::json->>'detail',' | ',1) ~ '^(gm-[a-z0-9-]+|game-master)$'
              AND EXISTS (SELECT FROM gc.mission_batches b WHERE b.server_id=e.server_id
                  AND b.mission_id=e.mission_id AND b.stream='session')
              AND EXISTS (SELECT FROM gc.reported_missions d WHERE d.server_id=e.server_id AND d.mission_id=e.mission_id)
            LIMIT 1
            """))
        {
            if(await sample.ExecuteScalarAsync(ct) is string actor)
            {
                var sections=await GameRecords.Sections(db,actor,null,null,null,null,true,false,guild,ct);
                var summary=await GameRecords.GmEvents(db,actor,null,null,null,null,null,null,null,null,false,guild,ct);
                var audit=await GameRecords.GmEvents(db,actor,null,null,null,null,null,null,null,null,true,guild,ct);
                gmHistory=sections is {GmEvents:true,Records:false,MediaCreator:null} &&
                    summary is {Audit:false,Total:>0,Missions:>0,Events.Count:>0 and <=40} &&
                    summary.Events.All(e=>e.Discord==null) && audit is {Audit:true,Total:>0,Events.Count:>0 and <=40} &&
                    audit.Events.All(e=>e.Sequence>0 && e.Seconds>=0);
            }
        }
        Mark("gmHistory");
        // Verify the same scoped read as Participation without returning a player's time or roles.
        var participation=subject!=null && roles!=null ?
            await PlayerProfileRoutes.ParticipationPage(db,roles,guild,subject,ct) : null;
        var playerStats=new {assets,sampled=subject!=null,profile,history,breakdown,combatActivity,
            eligibleTime=participation?.Players is [{LifetimeEligible:>=0,VotingSeconds:>=0}],
            memberColor=participation?.RoleColors?.GetValueOrDefault("Member") is >0 and <=0xffffff,
            voterColor=participation?.RoleColors?.GetValueOrDefault("Voter") is >0 and <=0xffffff};
        await using var projection=db.CreateCommand("""
            SELECT (SELECT count(started_at) FROM gc.combat_backfill),
                count(*) FILTER (WHERE recorded_combat IS NOT NULL),
                count(*) FILTER (WHERE recorded_combat IS NOT NULL AND longest_kill_metres>0),
                count(*) FILTER (WHERE hit_regions IS NOT NULL)
            FROM gc.mission_players
            """);
        await using var progress=await projection.ExecuteReaderAsync(ct);
        await progress.ReadAsync(ct);
        var combatRecords=new {rangeAvailable,rangeVerified,fromLog,pendingMissions=progress.GetInt64(0),
            recoveredRows=progress.GetInt64(1),rowsWithRange=progress.GetInt64(2),rowsWithRegions=progress.GetInt64(3)};
        await progress.CloseAsync();
        Mark("playerStats");
        var platforms=players.EnumerateArray().GroupBy(p=>p.GetProperty("platform").GetString()!)
            .ToDictionary(group=>group.Key,group=>group.Count());
        // Exercise one real day and the calendar roster through the same queries as
        // Players. Export counts only, never identities, assignments or mission names.
        var busiest=runs.MaxBy(s=>s.GetProperty("players").ValueKind==JsonValueKind.Number?s.GetProperty("players").GetInt32():0);
        var today=DateTimeOffset.UtcNow.ToUnixTimeSeconds()/86400*86400;
        var day=runs.Length==0?today:busiest.GetProperty("start").GetInt64()/86400*86400;
        var calendar=await AdminStatistics.Players(db,7,null,null,ct,today-6*86400L);
        Mark("playerCalendar");
        var timeline=await AdminPlayerTimeline.Read(db,day,day+86400,ct);
        var intervalsByHost=timeline.Servers.SelectMany(s=>s.Segments).ToArray();
        var playerTimeline=new {
            calendarPlayers=calendar.GetArrayLength(),servers=timeline.Servers.Count,
            timedPlayers=calendar.EnumerateArray().Count(p=>p.GetProperty("periods").EnumerateArray()
                .Any(r=>r.EnumerateArray().Any(a=>a[2].GetInt64()>a[1].GetInt64()))),
            missions=timeline.Servers.Sum(s=>s.Missions.Count),
            linked=timeline.Servers.Sum(s=>s.Missions.Count(m=>m.MissionId.HasValue)),
            segments=intervalsByHost.Length,peak=intervalsByHost.Max(s=>(int?)s.Players),
            ordered=timeline.Servers.All(s=>s.Segments.All(p=>p.From>=day && p.Until<=timeline.ObservedUntil &&
                p.Until>p.From && p.Players>=0) && s.Segments.Zip(s.Segments.Skip(1)).All(p=>p.First.Until<=p.Second.From))
        };
        Mark("playerTimeline");
        var display=await RoleReconciliation.Catalog(db,guild,ct);
        // Compare the tiers against one catalog without disclosing role or account IDs.
        object? reportAccess=null;
        if(roles!=null && display is {Length:>0})
        {
            var readers=await roles.ReportReaderIds(ct,display);
            var writers=await roles.ReportWriterIds(false,ct,display);
            var admins=await roles.AdministratorIds(false,ct,display);
            reportAccess=new {
                readOnly=display.Count(r=>readers.Contains(r.Id)&&!writers.Contains(r.Id)),
                editors=display.Count(r=>writers.Contains(r.Id)&&!admins.Contains(r.Id)),
                infrastructure=display.Count(r=>admins.Contains(r.Id)),
                nested=admins.All(writers.Contains)&&writers.All(readers.Contains)
            };
        }
        await using var saved=db.CreateCommand("""
            SELECT count(*) FROM gc.discord_member_roles WHERE guild_id=$1 AND observed_at>now()-interval '1 day'
            """);
        saved.Parameters.AddWithValue(guild);
        var roleSnapshots=(long)(await saved.ExecuteScalarAsync(ct))!;
        Mark("roleDisplay");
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
        await reader.CloseAsync();
        await using var eventProbe=db.CreateCommand("""
            SELECT (SELECT count(*) FROM gc.community_events WHERE roster_mission IS NOT NULL),
                (SELECT count(*) FROM gc.event_photos),(SELECT count(claim_id) FROM gc.event_reservations),
                count(*) FILTER(WHERE metadata->>'indexVersion'='5'),
                count(*) FILTER(WHERE jsonb_path_exists(metadata,'$.snapshot.briefingLayers[*] ? (@.kind == "page")')),
                count(*) FILTER(WHERE jsonb_path_exists(metadata,'$.snapshot.briefingLayers[*] ? (@.kind == "marker")')),
                count(*) FILTER(WHERE jsonb_array_length(coalesce(nullif(metadata#>'{data,generated,playerSlots}','null'),'[]'))>0)
            FROM gc.catalog_missions WHERE listed AND available AND repository NOT LIKE 'local/%'
            """);
        await using var counts=await eventProbe.ExecuteReaderAsync(ct);
        await counts.ReadAsync(ct);
        var events=new {scheduledRosters=counts.GetInt64(0),photos=counts.GetInt64(1),reservations=counts.GetInt64(2),
            indexed=counts.GetInt64(3),withOrders=counts.GetInt64(4),withMarkers=counts.GetInt64(5),withSlots=counts.GetInt64(6)};
        await counts.CloseAsync();
        Mark("events");
        var missionAudit=await MissionReporting.Audit(db,ct);
        Mark("missionReporting");
        var (logCheck,engineLogs)=await LogCheck(db,config,ct);
        Mark("engineLogs");
        var admin=await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"Pages","admin.html"),ct);
        var missions=await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"dist","missions.html"),ct);
        var archive=admin.Contains("href=\"/missions/archive\"") && admin.Contains("id=\"workspace\"");
        var add=missions.Contains("id=\"addMission\"") && missions.Contains("id=\"manualDialog\"") &&
            missions.Contains("value=\"mode\"") && missions.Contains("value=\"pack\"");
        var verified=logCheck && archive && add && packs>0 && playerTimeline.ordered && (runs.Length==0 || inspected && log)
            && assets && publicDirectory && personalRank!=false && gmHistory!=false &&
            (subject==null || profile && history && breakdown && combatActivity) && (!rangeAvailable || rangeVerified);
        return JsonSerializer.SerializeToElement(new {
            verified,archive,add,packs,events,missionAudit,engineLogs,playerStats,publicDirectory,personalRank,gmHistory,combatRecords,playerTimeline,reportAccess,serverOnline,samplesLastTenMinutes=samples,longFrames,
            reviewCommand=gateway is { Connected:true, ReviewsRegistered:true },
            sampling=new {identified=Flag("identified"),resources=Flag("resources"),attached=Flag("attached"),
                caughtUp=Flag("caughtUp"),logStats=Flag("logStats"),candidates=Count("candidates"),
                parsed=Count("parsed"),invalidTime=Count("invalidTime"),processSamples,cpuSamples,hourSessions},
            sessions=runs.Length,linked=runs.Count(s=>s.GetProperty("mission").ValueKind==JsonValueKind.String),
            withFps=runs.Count(s=>s.GetProperty("fps").ValueKind==JsonValueKind.Number),
            roleGateway=gateway?.Connected??false,roleSnapshots,roleLabels=display?.Length??0,
            players=players.GetArrayLength(),newPlayers=overview.GetProperty("newPlayers").GetInt32(),platforms,reviewed,issuesOnPage=issues.Rows.Count,
            inspected,log,intervals,frames,milliseconds=elapsed
        });
    }
}
