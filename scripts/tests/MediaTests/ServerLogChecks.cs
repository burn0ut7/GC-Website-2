using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using GC.Infrastructure;
using Npgsql;

internal static class ServerLogChecks
{
    private static void Check(bool ok,string message)
    {
        if(!ok)throw new Exception(message);
    }

    internal static async Task Run(NpgsqlDataSource owner,NpgsqlDataSource web,NpgsqlDataSource worker,
        HttpClient guest,HttpClient staff,HttpClient gm,HttpClient admin,IConfiguration config)
    {
        var temp=Directory.CreateTempSubdirectory("gc-engine-check-");
        var original=config["Ingest:ArchivePath"];
        try
        {
            var root=temp.CreateSubdirectory("logs");
            var archive=temp.CreateSubdirectory("private").FullName;
            config["Ingest:ArchivePath"]=archive;
            var server=Guid.NewGuid();var first=Guid.NewGuid();var second=Guid.NewGuid();
            var opened=DateTime.UtcNow.Date.AddDays(-2).AddHours(23).AddMinutes(59).AddSeconds(40);
            var closed=opened.AddMinutes(2);
            var start=new DateTimeOffset(opened).ToUnixTimeSeconds();
            var folder=root.CreateSubdirectory("logs_"+opened.ToString("yyyy-MM-dd_HH-mm-ss"));
            var lines=new List<string>{
                "23:59:40.000 ENGINE       : CLI Params: -config server.json -password TEST-CREDENTIAL",
                "23:59:41.000 DEFAULT      : FPS: 60, frame time (avg: 16ms)",
                "23:59:42.000   NETWORK      : ### Updating player: PlayerId=7, Name=River, rplIdentity=0x0000000A, IdentityId=TEST-IDENTITY",
                "23:59:43.000 RPL          : ServerImpl event: disconnected (identity=0x0000000A), group=1, reason=2",
                "23:59:43.013 NETWORK      : Player disconnected: connectionID=10",
                "23:59:45.000 DEFAULT   (W): FPS: 4, frame time (avg: 250ms)",
                "23:59:47.000 WORLD        : First mission",
                "00:00:00.000 WORLD        : Second mission",
                "00:00:05.000 SCRIPT    (E): Example issue <img src=x onerror=alert(1)>",
                "00:00:05.010   NETWORK      : ### Updating player: PlayerId=7, Name=Stone, rplIdentity=0x0000000A, IdentityId=TEST-IDENTITY",
                "00:00:06.000 NETWORK      : Player disconnected: connectionID=10",
                "00:00:06.100 RPL          : Server event Disconnected (identity=0x0000000A, group=1, reason=4)",
                "00:00:07.000 RPL          : ServerImpl event: disconnected (identity=0x0000000B), group=99, reason=41",
                "00:00:08.000 NETWORK      : Player disconnected: connectionID=13",
                "00:00:08.100 RPL          : Server event Disconnected (identity=0x0000000E, group=1, reason=9)",
                "00:00:09.000 DEFAULT      : "+new string('x',24000)
            };
            lines.AddRange(Enumerable.Range(1,108).Select(n=>"00:00:10.000 SCRIPT       : Record "+n));
            var files=new Dictionary<string,byte[]>{
                ["console.log"]=Encoding.UTF8.GetBytes("\uFEFF"+string.Join("\r\n",lines)),
                ["error.log"]=[0,10,255,0,5],["script.log"]=Encoding.UTF8.GetBytes("Script only"),
                ["crash.log"]=[13,10,33],["dumps/crash.dmp"]=[0,255,120,72,12]
            };
            folder.CreateSubdirectory("dumps");
            foreach(var (name,bytes) in files)
            {
                var file=Path.Combine(folder.FullName,name);
                await File.WriteAllBytesAsync(file,bytes);
                File.SetCreationTimeUtc(file,opened);
                File.SetLastWriteTimeUtc(file,closed);
            }
            File.WriteAllText(Path.Combine(root.FullName,"outside.log"),"outside");
            // A simultaneous client in the same logs directory and a dedicated
            // launch without any mission evidence must both be ignored.
            foreach(var client in new[]{true,false})
            {
                var at=client?opened.AddSeconds(-10):opened.AddHours(-5);
                var unrelated=root.CreateSubdirectory("logs_"+at.ToString("yyyy-MM-dd_HH-mm-ss"));
                var file=Path.Combine(unrelated.FullName,"console.log");
                File.WriteAllText(file,"23:59:30.000 ENGINE       : CLI Params: "+(client?"-gproj tools":"-server unrelated"));
                File.SetCreationTimeUtc(file,at);
                File.SetLastWriteTimeUtc(file,at.AddMinutes(2));
            }
            await using(var q=owner.CreateCommand($$$"""
                INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records)
                    VALUES ('{{{server}}}','{{{first}}}','history',0,'{"missionName":"First","connectedPlayers":1}','Everon',{{{start+1}}},true,true,0),
                           ('{{{server}}}','{{{second}}}','history',0,'{"missionName":"Second","connectedPlayers":4,"phases":[{"phase":"GAME"}]}','Everon',{{{start+20}}},true,true,0);
                INSERT INTO gc.mission_players(server_id,mission_id,revision,identity,name,counters)
                    VALUES ('{{{server}}}','{{{second}}}',0,'retained','Stone','{"kills":8}');
                """))await q.ExecuteNonQueryAsync();
            Check((await ServerLogArchive.Collect(worker,archive,server,[root.FullName],opened,default)).Added==0,"Archived a running process");
            var result=await ServerLogArchive.Collect(worker,archive,server,[root.FullName],null,default);
            Check(result==(1,0) && (await ServerLogArchive.Collect(worker,archive,server,[root.FullName],null,default)).Added==0,"Missing or duplicate ZIP "+result);
            // Simulate a legacy archive where the NETWORK line was recognized
            // but its paired 1.9 RPL cause and an RPL-only event were missed.
            await using(var old=owner.CreateCommand($"""
                UPDATE gc.server_log_sets SET reasons_indexed=false WHERE server_id='{server}';
                UPDATE gc.server_disconnects SET line_number=11,reason_group=NULL,reason_code=NULL
                    WHERE server_id='{server}' AND line_number=12;
                DELETE FROM gc.server_disconnects WHERE server_id='{server}' AND line_number=15;
                """))await old.ExecuteNonQueryAsync();
            Check(await ServerLogArchive.RecoverReasons(worker,archive,server,default)==0 &&
                await ServerLogArchive.RecoverReasons(worker,archive,server,default)==0,"Archive re-read failed");
            await using(var verified=owner.CreateCommand($"""
                SELECT count(*)=5 AND count(*) FILTER(WHERE line_number=11 AND reason_code=4 AND flagged)=1
                    AND count(*) FILTER(WHERE line_number=15 AND reason_code=9 AND NOT flagged)=1
                FROM gc.server_disconnects WHERE server_id='{server}'
                """))Check(await verified.ExecuteScalarAsync() is true,"Missing or duplicate recovered RPL cause");
            var prefix=$"/api/admin/workspace/sessions/{server}/";
            var a=prefix+first;var b=prefix+second;
            foreach(var route in new[]{a+"/console",b+"/logs.zip"})
            {
                Check((await guest.GetAsync(route)).StatusCode==HttpStatusCode.Unauthorized,"Anonymous log access");
                foreach(var client in new[]{staff,gm})
                    Check((await client.GetAsync(route)).StatusCode==HttpStatusCode.Forbidden,"Report permission exposed engine logs");
            }
            async Task<JsonElement> Get(string url)
            {
                using var response=await admin.GetAsync(url);
                Check(response.IsSuccessStatusCode && response.Headers.CacheControl?.NoStore==true,"Engine report "+url+" "+response.StatusCode);
                return await response.Content.ReadFromJsonAsync<JsonElement>();
            }
            var summary=(await Get(b)).GetProperty("session");
            var logs=summary.GetProperty("logs");
            Check(!summary.GetProperty("counted").GetBoolean() && summary.GetProperty("reachedGame").GetBoolean() &&
                summary.GetProperty("peakPlayers").GetInt32()==4 && summary.GetProperty("launch").GetString()=="unmatched" &&
                logs.GetProperty("missions").GetInt32()==2 && logs.GetProperty("files").GetInt32()==files.Count &&
                logs.GetProperty("disconnects").GetInt32()==4 && logs.GetProperty("flagged").GetInt32()==3 &&
                logs.GetProperty("crash").GetBoolean() && logs.GetProperty("expires").GetDateTimeOffset().UtcDateTime==closed.AddDays(60) &&
                !(await Get(a)).GetProperty("session").GetProperty("logs").GetProperty("crash").GetBoolean(),"Launch or mission diagnostics "+summary);
            var index=await Get("/api/admin/workspace/sessions?filter=flagged&q="+server);
            Check(index.GetProperty("sessions").GetArrayLength()==1 &&
                index.GetProperty("sessions")[0].GetProperty("session").GetGuid()==second &&
                (await Get("/api/admin/workspace/sessions?filter=excluded&q="+server)).GetProperty("sessions").GetArrayLength()==2 &&
                (await Get("/api/admin/workspace/sessions?filter=counted&q="+server)).GetProperty("sessions").GetArrayLength()==0 &&
                (await Get("/api/admin/workspace/sessions?filter=solo&q="+server)).GetProperty("sessions").GetArrayLength()==1 &&
                (await Get("/api/admin/workspace/sessions?filter=logs&q="+server+"&offset=1")).GetProperty("sessions").GetArrayLength()==1 &&
                (await guest.GetAsync("/api/admin/workspace/sessions")).StatusCode==HttpStatusCode.Unauthorized,"All-dates audit or role boundary");
            var ordinary=(await Get(a+"/disconnects")).GetProperty("rows");
            Check(ordinary.GetArrayLength()==1 && ordinary[0].GetProperty("player").GetString()=="River" &&
                !ordinary[0].GetProperty("flagged").GetBoolean(),"Duplicate or misattributed ordinary drop");
            var alerts=(await Get(b+"/disconnects?flagged=true")).GetProperty("rows");
            Check(alerts.GetArrayLength()==3 && alerts[2].GetProperty("reason").GetString()=="Timeout" &&
                alerts[2].GetProperty("player").GetString()=="Stone" && alerts[1].GetProperty("code").GetInt32()==41 &&
                alerts[0].GetProperty("group").ValueKind==JsonValueKind.Null,"Missing reason or shutdown incorrectly flagged");
            var firstRows=await Get(a+"/console");
            Check(firstRows.GetProperty("rows").GetArrayLength()==5 && !firstRows.ToString().Contains("TEST-") &&
                !firstRows.ToString().Contains("Second mission") && firstRows.ToString().Contains("250ms"),"Noise suppression, issue handling, privacy or midnight boundary "+firstRows);
            var issues=await Get(b+"/console?filter=issues");
            Check(issues.GetProperty("rows").GetArrayLength()==1 && issues.ToString().Contains("Example issue"),"Issue selector");
            var all=await Get(b+"/console?filter=all&launch=true");
            Check(all.GetProperty("rows").GetArrayLength()==100 && all.GetProperty("next").GetInt32()==100 &&
                !all.ToString().Contains("TEST-") && !all.ToString().Contains("Script only") && all.ToString().Contains("FPS: 60") &&
                (await Get(b+"/console?filter=all&launch=true&after=100")).GetProperty("rows").GetArrayLength()==lines.Count-100,
                "Console page cursor or credential redaction");
            Check((await Get(b+"/console?q=ReCoRd%20108")).GetProperty("rows").GetArrayLength()==1 &&
                (await admin.GetAsync(b+"/console?filter=script")).StatusCode==HttpStatusCode.BadRequest &&
                (await admin.GetAsync(b+"/console?after=-1")).StatusCode==HttpStatusCode.BadRequest &&
                (await admin.GetAsync(prefix+Guid.NewGuid()+"/logs.zip")).StatusCode==HttpStatusCode.NotFound,
                "Search or authorization scope");
            using(var response=await admin.GetAsync(b+"/logs.zip"))
            {
                Check(response.IsSuccessStatusCode && response.Headers.CacheControl?.NoStore==true &&
                    response.Content.Headers.ContentType?.MediaType=="application/zip" &&
                    response.Content.Headers.ContentDisposition?.DispositionType=="attachment","Unsafe or missing ZIP");
                using var zip=new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync()),ZipArchiveMode.Read);
                Check(zip.Entries.Count==files.Count,"ZIP included unrelated files");
                foreach(var (name,expected) in files)
                {
                    await using var input=zip.GetEntry(name)!.Open();
                    using var bytes=new MemoryStream();
                    await input.CopyToAsync(bytes);
                    Check(bytes.ToArray().SequenceEqual(expected),"Modified source bytes "+name);
                }
            }
            var diagnostic=await GC.Web.AdministrationDiagnostics.LogCheck(web,config,default);
            var data=JsonSerializer.SerializeToElement(diagnostic.Summary);
            Check(diagnostic.Ok && data.GetProperty("console").GetBoolean() && data.GetProperty("download").GetBoolean()
                && !data.ToString().Contains("Stone") && !data.ToString().Contains("TEST-") &&
                !data.ToString().Contains(server.ToString()),"Diagnostic leaked subjects or could not open ZIP");
            var path=Directory.GetFiles(archive,"*.zip",SearchOption.AllDirectories).Single();
            Check((await ServerLogArchive.Expire(worker,archive,default)).Removed==0 && File.Exists(path),"Premature expiry");
            // Simulate expiry without changing the mission timestamps or the system clock.
            await using(var expire=owner.CreateCommand($"UPDATE gc.server_log_sets SET expires_at=now()-interval '1 hour' WHERE server_id='{server}'"))
                await expire.ExecuteNonQueryAsync();
            Check((await admin.GetAsync(a+"/logs.zip")).StatusCode==HttpStatusCode.NotFound &&
                (await admin.GetAsync(b+"/console")).StatusCode==HttpStatusCode.NotFound,"Expired content still accessible");
            var originalBytes=await File.ReadAllBytesAsync(path);
            await File.WriteAllBytesAsync(path,[1,2,3]);
            Check((await ServerLogArchive.Expire(worker,archive,default)).Deferred==1 && File.Exists(path),"Changed file deleted");
            await File.WriteAllBytesAsync(path,originalBytes);
            Check((await ServerLogArchive.Expire(worker,archive,default)).Removed==1 && !File.Exists(path) &&
                File.Exists(Path.Combine(folder.FullName,"console.log")) && File.Exists(Path.Combine(root.FullName,"outside.log")),
                "Archive retention escaped its scope");
            var retained=(await Get(b)).GetProperty("session");
            Check(retained.GetProperty("kills").GetInt32()==8 && !retained.GetProperty("logs").GetProperty("available").GetBoolean() &&
                (await Get(b+"/disconnects")).GetProperty("rows").GetArrayLength()==4 &&
                await ServerLogs.Find(web,server,second,default)==null,"Logs owned durable data");
            Console.WriteLine("PASS scoped engine logs, reason attribution, exact ZIP, restricted console, independent 60-day expiry and retained stats");
        }
        finally
        {
            config["Ingest:ArchivePath"]=original;
            temp.Delete(true);
        }
    }
}
