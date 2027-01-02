using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GC.Infrastructure;
using GC.Web;
using GC.Worker;
using Npgsql;
using static GC.Worker.WorkshopUpload;

internal static class PublisherTests
{
    const string PathName="/api/admin/workshop";
    static readonly string Sha=new('a',40);
    static readonly WorkshopVersion Prior=new("1.0.0",DateTimeOffset.UtcNow,"Old version");
    static WorkshopVersion Live(DesktopPublisher.Job job)=>new("1.0.1",DateTimeOffset.UtcNow,ReleaseQueue.Marker(job.Id,job.Sha));
    static void Require(bool condition,string error)
    {
        if(!condition)throw new Exception(error);
    }

    internal static async Task Run(NpgsqlDataSource db,HttpClient client)
    {
        await ChangelogTests();
        await RetryTests();
        await ProcessTests();
        await using(var check=db.CreateCommand("""
            SELECT to_regclass('gc.server_addon_state') IS NULL AND to_regclass('gc.manual_chunks') IS NULL
              AND to_regclass('gc.manual_packages') IS NULL AND to_regclass('gc.manual_channel') IS NULL
            """))
            Require(await check.ExecuteScalarAsync() is true,"Retired storage still present");
        await using(var host=db.CreateCommand("""
            INSERT INTO gc.game_host_status(checked_at) VALUES(now())
            ON CONFLICT(singleton) DO UPDATE SET checked_at=now(),process_started_at=NULL
            """))await host.ExecuteNonQueryAsync();

        async Task Post(string action,HttpStatusCode expected=HttpStatusCode.OK,WorkshopAdmin.Reviewed[]? selection=null,
            string mod="all",Guid id=default)
        {
            using var response=await client.PostAsJsonAsync(PathName,new { mod,id,action,selection,website=true });
            Require(response.StatusCode==expected,action+" returned "+response.StatusCode+" "+await response.Content.ReadAsStringAsync());
        }
        async Task<JsonElement> Status()=>(await client.GetFromJsonAsync<JsonElement>(PathName)).GetProperty("status");
        async Task<Guid> Claim()
        {
            Guid session=default;
            await WorkshopDispatch.Tick(db,id=>session=id,default);
            Require(session!=Guid.Empty,"Missing dispatch");
            await WorkshopDispatch.Tick(db,_=>throw new Exception("Duplicate launch"),default);
            return session;
        }

        var root=Directory.CreateTempSubdirectory("publisher-test-");
        try
        {
            var packages=new List<string>();
            var attempts=new ConcurrentDictionary<string,int>();
            var logs=new ConcurrentDictionary<string,bool>();
            var count=0;
            var inFlight=0;
            var turns=new ConcurrentQueue<string>();
            var estimated=true;
            var comparisons=0;
            async Task Compare(NpgsqlDataSource source,Guid key,WorkshopMod mod,CancellationToken ct)
            {
                Interlocked.Increment(ref comparisons);
                await using var change=source.CreateCommand("""
                    UPDATE gc.workshop_releases SET state='draft',revision=$2,estimated=$3,notes='Update',version='1.0.0' WHERE id=$1
                    """);
                change.Parameters.AddWithValue(key);
                change.Parameters.AddWithValue(Sha);
                change.Parameters.AddWithValue(estimated);
                await change.ExecuteNonQueryAsync(ct);
            }
            async Task<DesktopPublisher.Package?> Prepare(DesktopPublisher.Job job)
            {
                packages.Add(job.Mod.Key);
                await ReleaseQueue.BeginBuild(db,job.Id,default);
                var folder=root.CreateSubdirectory(job.Mod.Key).FullName;
                if(job.Test)await ReleaseQueue.Set(db,job.Id,"draft","Test only",default);
                return new(job,Path.Combine(folder,"Workbench.exe"),Path.Combine(folder,"addon.gproj"),"addons",
                    Path.Combine(folder,"packed"),Path.Combine(folder,"notes.txt"));
            }
            async Task Send(DesktopPublisher.Package package)
            {
                var job=package.Job;
                var key=job.Mod.Key;
                var delivered=false;
                var services=new DesktopPublisher.UploadServices(
                    (_,_)=>Task.FromResult(delivered?Live(job):Prior),
                    (_,_)=>Task.FromResult(Sha),
                    async (command,limit,ct)=>{
                        var args=command.ArgumentList;
                        string Value(string flag)=>args[args.IndexOf(flag)+1];
                        var path=Value("-logsDir");
                        Require(Value("-publishAddonDir")==package.Packed && Value("-publishAddonVersion")=="1.0.1" &&
                            Value("-publishAddonChangeNoteFile")==package.Notes && !command.Environment.ContainsKey("ConnectionStrings__Gc") &&
                            limit==TimeSpan.FromMinutes(12) && logs.TryAdd(path,true),"Unsafe or duplicate upload command");
                        var attempt=attempts.AddOrUpdate(key,1,(_,n)=>n+1);
                        if(attempt==1)Interlocked.Increment(ref count);
                        turns.Enqueue(key);
                        Require(Interlocked.Increment(ref inFlight)==1,"Overlapping Workbench uploads");
                        try
                        {
                            await Task.Delay(55,ct);
                            if(key=="Core" && attempt==1)
                            {
                                var queued=(await Status()).GetProperty("jobs").EnumerateArray();
                                Require(queued.Count(x=>x.GetProperty("upload_phase").GetString()=="queued")==4,
                                    "Queued mods were not visible");
                            }
                        }
                        finally { Interlocked.Decrement(ref inFlight); }
                        if(key=="Lobby")
                        {
                            await File.WriteAllTextAsync(Path.Combine(path,"console.log"),"BACKEND (E): HTTP 403 forbidden secret-value",ct);
                            return (1,false);
                        }
                        if(key=="Workshop")
                        {
                            await Post("stop",mod:key,id:job.Id);
                            return (1,true);
                        }
                        if(key=="Core" && attempt==1)
                        {
                            // Multiple log directories used to throw after the watchdog fired.
                            foreach(var name in new[]{"a","b"})
                                await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(Path.Combine(path,name)).FullName,"console.log"),"");
                            return (-1,true);
                        }
                        delivered=true;
                        return key=="Missions"?(-1,true):(0,false);
                    },(_,_)=>Task.CompletedTask);
                await DesktopPublisher.Publish(db,package,default,services);
            }
            async Task Batch(bool enabled)
            {
                var session=await Claim();
                Require(await DesktopPublisher.Batch(db,session,enabled,
                    async (report,_)=>{await report("Steam checked");return "Tools current";},
                    Compare,Prepare,Send,default),"Run not claimed");
                await WorkshopDispatch.Finish(db,session,"Finished");
            }

            await Post("manual",HttpStatusCode.BadRequest,mod:"Core");
            await Post("rehearse");
            await Post("sync",HttpStatusCode.Conflict);
            await Batch(false);
            Require(packages.SequenceEqual(WorkshopMod.All.Select(m=>m.Key)) && attempts.IsEmpty,"Unsafe rehearsal or dependency order");
            packages.Clear();
            await Post("sync");
            await Batch(true);
            var scan=await Status();
            Require(attempts.IsEmpty && packages.Count==0 && comparisons==10 &&
                scan.GetProperty("run").GetProperty("detail").GetString()!.Contains("5 need review"),"Unknown baselines auto-published");
            var picks=scan.GetProperty("jobs").EnumerateArray().Where(j=>j.GetProperty("state").GetString()=="draft")
                .Select(j=>new WorkshopAdmin.Reviewed(j.GetProperty("id").GetGuid(),j.GetProperty("mod").GetString()!,Sha,"Reviewed notes")).ToArray();
            Require(picks.Length==5,"Five drafts missing");
            await Post("selected",HttpStatusCode.BadRequest,[picks[0],picks[0]]);
            var stale=picks.Select(x=>x.Mod=="Workshop"?x with {Revision=new string('b',40)}:x).ToArray();
            await Post("selected",HttpStatusCode.Conflict,stale);
            Require(!(await Status()).GetProperty("dispatch").GetBoolean(),"Stale selection kept its reservation");
            await Post("selected",selection:picks);
            await Post("selected",HttpStatusCode.Conflict,picks);
            await Batch(true);
            Require(comparisons==10 && count==5 && logs.Count==6 && attempts["Core"]==2 &&
                attempts.Where(p=>p.Key!="Core").All(p=>p.Value==1),"Uploads timed out or repeated incorrectly");
            Require(turns.SequenceEqual(new[]{"Core","Lobby","Units","Missions","Workshop","Core"}),
                "Incorrect retry order: "+string.Join(",",turns));
            var done=await Status();
            var jobs=done.GetProperty("jobs").EnumerateArray().Where(j=>picks.Any(p=>j.GetProperty("id").GetGuid()==p.Id))
                .ToDictionary(j=>j.GetProperty("mod").GetString()!);
            foreach(var (mod,job) in jobs)
            {
                var expected=mod switch {"Lobby"=>"failed","Workshop"=>"verify",_=>"published"};
                Require(job.GetProperty("state").GetString()==expected && job.GetProperty("notes").GetString()=="Reviewed notes" &&
                    job.GetProperty("upload_attempt").GetInt32()==attempts[mod] && job.GetProperty("retry_at").ValueKind==JsonValueKind.Null,
                    mod+" unexpected result "+job);
            }
            Require(jobs.Count==5 && jobs["Lobby"].GetProperty("detail").GetString()!.Contains("permissions") &&
                !done.ToString().Contains("secret-value") && done.GetProperty("run").GetProperty("detail").GetString()!.Contains("3 published"),
                "Missing independent results or unsafe status");
            Require(jobs["Lobby"].GetProperty("upload_evidence").GetString()!.Contains("HTTP 403"),"Missing access denial code");
            var lobby=picks.Single(p=>p.Mod=="Lobby");
            var recovered=root.CreateSubdirectory("Lobby").CreateSubdirectory(Guid.NewGuid().ToString("N"));
            await File.WriteAllTextAsync(Path.Combine(recovered.FullName,"changes.txt"),ReleaseQueue.Marker(lobby.Id,Sha));
            var snapshot=recovered.CreateSubdirectory("addon");
            await File.WriteAllTextAsync(Path.Combine(snapshot.FullName,"addon.gproj"),WorkshopMod.All.Single(m=>m.Key=="Lobby").Id);
            var captured=recovered.CreateSubdirectory("upload-1");
            await File.WriteAllTextAsync(Path.Combine(captured.FullName,"console.log"),"RESTAPI (E): HTTP 403 forbidden secret-value");
            await using(var clear=db.CreateCommand("UPDATE gc.workshop_releases SET upload_evidence='' WHERE id=$1"))
            {
                clear.Parameters.AddWithValue(lobby.Id);
                await clear.ExecuteNonQueryAsync();
            }
            await WorkshopLog.Recover(db,root.FullName,default);
            var proof=(await Status()).GetProperty("jobs").EnumerateArray().Single(x=>x.GetProperty("id").GetGuid()==lobby.Id);
            Require(proof.GetProperty("build_directory").GetString()==recovered.Name,"Incorrect Workbench project directory");
            Require(proof.GetProperty("upload_evidence").GetString()=="L1 Request HTTP 403, forbidden","Unsafe recovery");
            Console.WriteLine("Verified one Workbench sender, five queued releases, timeout moved to the back, lost reply, stop and sanitized access denial.");

            estimated=false;
            await Post("sync");
            var automatic=await Claim();
            var sent=new ConcurrentBag<string>();
            Require(await DesktopPublisher.Batch(db,automatic,true,(_,_)=>Task.FromResult("Current"),Compare,
                job=>job.Mod.Key=="Lobby"?throw new IOException("Mock validation failed"):Prepare(job),
                async package=>{
                    sent.Add(package.Job.Mod.Key);
                    await ReleaseQueue.Set(db,package.Job.Id,"published","Confirmed",default,"1.0.1");
                },default),"Missing automatic run");
            await WorkshopDispatch.Finish(db,automatic,"Finished");
            Require(sent.Order().SequenceEqual(new[]{"Core","Missions","Units"}),"Unverified or failed mod blocked siblings or was retried");
            Console.WriteLine("Verified a failed preparation does not block healthy releases and an ambiguous upload remains held.");

            async Task Recovery(string key,string version,int status)
            {
                var result=await WorkshopAdmin.ResumeTimeout(key,version,db,default);
                Require(result is Microsoft.AspNetCore.Http.IStatusCodeHttpResult response && response.StatusCode==status,
                    "Unexpected timeout recovery result for "+key);
            }
            await Recovery("Workshop","1.0.1",409); // stopped by an operator
            await Recovery("Lobby","1.0.1",409); // access error, not an upload timeout
            var timed=Guid.NewGuid();
            await using(var create=db.CreateCommand("""
                INSERT INTO gc.workshop_releases(id,mod,requested_by,approved_by,revision,version,notes,run_id,
                    state,detail,updated_at,upload_attempt,target_version,dry_run,upload_evidence,activity)
                SELECT $1,'Units',requested_by,requested_by,$2,'1.0.0','Same notes',id,'verify',
                    'Stopped while reading the Workbench upload log. Check Workshop for the release reference before retrying.',
                    now()-interval '2 minutes',1,'1.0.1',false,'No recognized upload error in the Workbench log.',
                    jsonb_build_array(jsonb_build_object('at',now()-interval '14 minutes','message','Attempt 1 · uploading v1.0.1 to Workshop.'))
                FROM gc.workshop_runs WHERE state='failed' AND publish ORDER BY created_at DESC LIMIT 1
                """))
            {
                create.Parameters.AddWithValue(timed);
                create.Parameters.AddWithValue(Sha);
                Require(await create.ExecuteNonQueryAsync()==1,"Missing recovery fixture");
            }
            await Recovery("Units","1.0.2",409);
            await Recovery("Units","1.0.1",200);
            await Recovery("Units","1.0.1",409);
            var resume=await Claim();
            var sends=0;
            var checks=0;
            Require(await DesktopPublisher.Batch(db,resume,true,(_,_)=>Task.FromResult("Ready"),
                (_,_,_,_)=>throw new Exception("Replacement comparison would discard the approval"),Prepare,async package=>{
                    var job=package.Job;
                    Require(job.Id==timed && job.PreviousAttempts==1 && job.Notes=="Same notes" && job.Sha==Sha,"Approval changed");
                    await DesktopPublisher.Publish(db,package,default,new(
                        (_,_)=>{checks++;return Task.FromResult(sends==0?Prior:Live(job));},
                        (_,_)=>Task.FromResult(Sha),
                        (cmd,_,_)=>{
                            Require(checks>=2 && cmd.ArgumentList.Contains("1.0.1") && cmd.ArgumentList.Any(a=>a.EndsWith("upload-2")),
                                "Resumed without verifying the live target");
                            sends++;
                            return Task.FromResult((0,false));
                        },(_,_)=>Task.CompletedTask));
                },default),"No resumed job");
            await WorkshopDispatch.Finish(db,resume,"Finished");
            var resolved=(await Status()).GetProperty("jobs").EnumerateArray().Single(x=>x.GetProperty("id").GetGuid()==timed);
            Require(sends==1 && resolved.GetProperty("upload_attempt").GetInt32()==2 && resolved.GetProperty("state").GetString()=="published",
                "Resumed upload did not finish");
            await Recovery("Units","1.0.1",409);
            Console.WriteLine("Verified approved timeout recovery, stable version, double Workshop check and duplicate exclusion.");

            // The older worker misclassified a backend timer as a hard failure.
            // Simulate a desktop process crash after that exact release is resumed.
            var pendingId=Guid.NewGuid();
            await using(var create=db.CreateCommand("""
                INSERT INTO gc.workshop_releases(id,mod,requested_by,approved_by,revision,version,notes,run_id,
                    state,detail,updated_at,upload_attempt,target_version,dry_run)
                SELECT $1,'Units',requested_by,requested_by,$2,'1.0.0','Pinned',id,'failed',
                    'Workshop was still processing a previous upload. No further attempts are running.',
                    now()-interval '2 minutes',1,'1.0.1',false
                FROM gc.workshop_runs WHERE state='failed' AND publish ORDER BY created_at DESC LIMIT 1
                """))
            {
                create.Parameters.AddWithValue(pendingId);
                create.Parameters.AddWithValue(Sha);
                Require(await create.ExecuteNonQueryAsync()==1,"Missing pending fixture");
            }
            var units=WorkshopMod.All.Single(x=>x.Key=="Units");
            var waiting="BACKEND (E): [RestApi] TYPE:[WorkshopApi/CreateAssetUpload] Error Code:400, "+
                "apiCode=\"workshopApi.assetVersionUploadPending\", message=\"Version 1.0.1 of asset "+units.Id+
                " is still being processed. Approximately 16 minute(s) remaining until the upload times out.\"";
            await WorkshopLog.Record(db,pendingId,1,waiting,default,job:new(pendingId,units,Sha,"1.0.0","Pinned",false));
            await Recovery("Units","1.0.1",200);
            var lost=await Claim();
            await using(var crash=db.CreateCommand("""
                UPDATE gc.workshop_dispatch SET connected=true,started_at=now()-interval '3 minutes';
                UPDATE gc.workshop_runs SET state='running' WHERE state='requested';
                UPDATE gc.workshop_releases SET state='uploading' WHERE state='draft' AND notes='Pinned';
                """))await crash.ExecuteNonQueryAsync();
            async Task Detect()=>await WorkshopDispatch.Tick(db,_=>throw new Exception("Immediate duplicate task"),default);
            await using(var lease=await db.OpenConnectionAsync())
            await using(var tx=await lease.BeginTransactionAsync())
            {
                await using var own=new NpgsqlCommand("SELECT pg_advisory_xact_lock(583104031)",lease,tx);
                await own.ExecuteNonQueryAsync();
                await Detect();
                await using var verifyLease=db.CreateCommand("SELECT restart_count FROM gc.workshop_dispatch");
                Require(await verifyLease.ExecuteScalarAsync() is 0,"Live desktop was interrupted");
            }
            await Detect();
            await Detect();
            await WorkshopDispatch.Finish(db,lost,"Late response from previous publisher");
            await using(var expedite=db.CreateCommand("""
                UPDATE gc.workshop_dispatch SET launch_after=now()-interval '1 second'
                WHERE NOT connected AND restart_count=1 AND launch_after>now()
                """))Require(await expedite.ExecuteNonQueryAsync()==1,"Missing relaunch delay");
            var replacement=await Claim();
            Require(replacement!=lost,"Lost session was reused");
            var attemptsAfterCrash=0;
            var waited=TimeSpan.Zero;
            Require(await DesktopPublisher.Batch(db,replacement,true,(_,_)=>Task.FromResult("Ready"),
                (_,_,_,_)=>throw new Exception("Restart compared new files"),Prepare,async package=>{
                    var job=package.Job;
                    Require(job.Id==pendingId && job.PreviousAttempts==1 && job.Sha==Sha && job.Notes=="Pinned" &&
                        job.PendingFor>TimeSpan.FromMinutes(14),"Lost approval, timer or attempt during recovery");
                    await DesktopPublisher.Publish(db,package,default,new(
                        (_,_)=>Task.FromResult(attemptsAfterCrash==2?Live(job):Prior),
                        (_,_)=>Task.FromResult(Sha),
                        (_,_,_)=>{
                            Require(waited>=job.PendingFor,"Tried again before the processing deadline");
                            if(++attemptsAfterCrash==1)throw new IOException("Workbench process died");
                            return Task.FromResult((0,false));
                        },(time,_)=>{waited+=time;return Task.CompletedTask;}));
                },default),"Restart lost batch");
            await WorkshopDispatch.Finish(db,replacement,"Finished");
            var restartedRelease=(await Status()).GetProperty("jobs").EnumerateArray().Single(x=>x.GetProperty("id").GetGuid()==pendingId);
            Require(attemptsAfterCrash==2 && restartedRelease.GetProperty("upload_attempt").GetInt32()==3 &&
                restartedRelease.GetProperty("state").GetString()=="published","Crash recovery failed");
            Console.WriteLine("Verified desktop crash recovery, single lease, delayed restart, retained processing deadline, Workbench relaunch and confirmed success.");
            var stoppedId=jobs["Workshop"].GetProperty("id").GetGuid();
            async Task ResumeByAdmin(string revision,HttpStatusCode code)
            {
                using var response=await client.PostAsJsonAsync(PathName,new {mod="Workshop",id=stoppedId,action="resume",revision,website=true});
                Require(response.StatusCode==code,"Unexpected administrator resume result "+response.StatusCode);
            }
            await ResumeByAdmin(new string('f',40),HttpStatusCode.Conflict);
            await ResumeByAdmin(Sha,HttpStatusCode.OK);
            await ResumeByAdmin(Sha,HttpStatusCode.Conflict);
            var signedSession=await Claim();
            Require(await DesktopPublisher.Batch(db,signedSession,true,(_,_)=>Task.FromResult("Ready"),Compare,Prepare,async package=>{
                Require(package.Job.Id==stoppedId && package.Job.PreviousAttempts==1,"Missing original release on resume");
                await DesktopPublisher.Publish(db,package,default,new(
                    (_,_)=>Task.FromResult(Live(package.Job)),(_,_)=>Task.FromResult(Sha),
                    (_,_,_)=>throw new Exception("Already published"),(_,_)=>Task.CompletedTask));
            },default),"Administrator resume did not run");
            await WorkshopDispatch.Finish(db,signedSession,"Finished");
            Require((await Status()).GetProperty("jobs").EnumerateArray().Single(x=>x.GetProperty("id").GetGuid()==stoppedId)
                .GetProperty("state").GetString()=="published","Late success after manual stop was lost");
            Console.WriteLine("Verified administrator resume, stale and duplicate rejection, and late publication without resending.");

            // A stopped upload can be reapproved via the signed website action only.
            var stoppedAt=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()-200);
            var project=Guid.NewGuid();
            var approved=Guid.NewGuid();
            await using(var seed=db.CreateCommand("""
                INSERT INTO gc.workshop_releases(id,mod,requested_by,approved_by,revision,version,notes,run_id,
                    state,detail,updated_at,upload_attempt,target_version,dry_run,stop_requested,processing_until,upload_evidence,build_directory)
                SELECT $1,'Lobby',requested_by,requested_by,$2,'1.0.0','Pinned Lobby',id,'verify',
                    'Further attempts stopped. Recheck Workshop for the last upload.',$3,1,'1.0.1',
                    false,true,now()-interval '1 minute','assetVersionUploadPending',$4
                FROM gc.workshop_runs WHERE state='failed' AND publish AND reviewed ORDER BY created_at DESC LIMIT 1
                """))
            {
                seed.Parameters.AddWithValue(approved);
                seed.Parameters.AddWithValue(Sha);
                seed.Parameters.AddWithValue(stoppedAt.UtcDateTime);
                seed.Parameters.AddWithValue(project);
                Require(await seed.ExecuteNonQueryAsync()==1,"Missing approved Lobby fixture");
            }
            async Task ResumeLobby(HttpStatusCode code)
            {
                using var response=await client.PostAsJsonAsync(PathName,new {mod="Lobby",id=approved,action="resume",revision=Sha,website=true});
                Require(response.StatusCode==code,"Unexpected signed Lobby resume response "+response.StatusCode);
            }
            await Recovery("Lobby","1.0.1",409);
            await ResumeLobby(HttpStatusCode.OK);
            await ResumeLobby(HttpStatusCode.Conflict);
            var first=await Claim();
            Require(DesktopPublisher.LobbyLimit==TimeSpan.FromMinutes(30) &&
                await DesktopPublisher.ArmLobby(db,first) is TimeSpan fullLimit && fullLimit>TimeSpan.FromMinutes(29),
                "Single Lobby deadline was not armed");
            await using(var receipt=db.CreateCommand("""
                UPDATE gc.workshop_releases SET recovery_mode='confirm',processing_until=NULL,upload_evidence='Files sent.',
                    attempt_deadline=now()+interval '90 seconds' WHERE id=$1
                """))
            {
                receipt.Parameters.AddWithValue(approved);
                await receipt.ExecuteNonQueryAsync();
            }
            Require(await DesktopPublisher.ArmLobby(db,first) is TimeSpan carried &&
                carried>TimeSpan.FromSeconds(60) && carried<=TimeSpan.FromSeconds(90),"A pause reset the original clock");
            await using(var history=db.CreateCommand("""
                UPDATE gc.workshop_releases SET attempt_deadline=NULL,activity=jsonb_build_array(
                    jsonb_build_object('at',now()-interval '35 minutes','message','Attempt 1 · uploading v1.0.1 to Workshop.'),
                    jsonb_build_object('at',now(),'message','Attempt 2 · uploading v1.0.1 to Workshop.'))
                WHERE id=$1
                """))
            {
                history.Parameters.AddWithValue(approved);
                await history.ExecuteNonQueryAsync();
            }
            Require(await DesktopPublisher.ArmLobby(db,first) is TimeSpan rebuilt && rebuilt>TimeSpan.FromMinutes(29),
                "Expired original transfer did not get a fresh build");
            Console.WriteLine("Verified a signed resume retains the original confirmation limit, including earlier attempts recorded only in history.");
            await using(var speed=db.CreateCommand("""
                WITH host AS (UPDATE gc.game_host_status SET checked_at=now(),process_started_at=NULL)
                UPDATE gc.workshop_releases SET attempt_deadline=now()-interval '1 second' WHERE id=$1
                """))
            {
                speed.Parameters.AddWithValue(approved);
                await speed.ExecuteNonQueryAsync();
            }
            var launched=0;
            var cycles=0;
            var readsForLobby=0;
            async Task LobbyBatch(Guid sessionId,CancellationToken token)
            {
                Require(await DesktopPublisher.Batch(db,sessionId,true,(_,_)=>Task.FromResult("Ready"),
                    (_,_,_,_)=>throw new Exception("Unexpected fresh approval"),Prepare,async package=>{
                        cycles++;
                        var job=package.Job;
                        Require(job.FullCycle && job.Sha==Sha && job.Id==approved && job.PreviousAttempts==cycles &&
                            job.Notes=="Pinned Lobby" && !job.ConfirmOnly,"Restart lost the exact approved release");
                        await DesktopPublisher.Publish(db,package,token,new(
                            (_,_)=>{readsForLobby++;return Task.FromResult(launched==2?Live(job):Prior);},
                            (_,_)=>Task.FromResult(Sha),
                            async (cmd,limit,ct)=>{
                                Require(limit==DesktopPublisher.LobbyLimit && readsForLobby>=2,"Missing Lobby limit or fresh rechecks");
                                launched++;
                                var args=cmd.ArgumentList;
                                var dir=args[args.IndexOf("-logsDir")+1];
                                await File.WriteAllTextAsync(Path.Combine(dir,"console.log"),"DEFAULT: Project uploaded successfully",ct);
                                return (0,false);
                            },
                            (_,ct)=>launched==1 && cycles==1?Task.Delay(-1,ct):Task.CompletedTask));
                    },token,true),"Missing single-mod cycle");
            }
            try
            {
                await DesktopPublisher.LobbyPass(token=>LobbyBatch(first,token),TimeSpan.FromSeconds(2));
                throw new Exception("The confirmation clock never expired");
            }
            catch(DesktopPublisher.RestartLobby retry) when(retry.Expired)
            {
                Require(launched==1,"Timeout preceded the test upload");
                // A prior Stop/Resume can leave the original transfer awaiting
                // confirmation with the same attempt number and packing state.
                await using var resumed=db.CreateCommand("""
                    UPDATE gc.workshop_releases SET state='packing'
                    WHERE id=$1 AND state='uploading' AND recovery_mode='confirm'
                      AND upload_phase='waiting' AND detail LIKE 'Waiting for Workshop to confirm v%'
                    """);
                resumed.Parameters.AddWithValue(approved);
                Require(await resumed.ExecuteNonQueryAsync()==1,"No confirmation-only pass");
                await WorkshopDispatch.Finish(db,first,retry.Message,retry.Expired);
                await using var legacy=db.CreateCommand("""
                    UPDATE gc.workshop_releases SET recovery_mode='confirm',activity=jsonb_build_array(
                        jsonb_build_object('at',now()-interval '31 minutes','message','Attempt 2 · uploading v1.0.1 to Workshop.'))
                    WHERE id=$1 AND state='queued' AND recovery_mode='' AND NOT stop_requested
                    """);
                legacy.Parameters.AddWithValue(approved);
                Require(await legacy.ExecuteNonQueryAsync()==1,"Timed-out confirmation stayed wedged");
            }
            await using(var speed=db.CreateCommand("""
                UPDATE gc.workshop_dispatch SET launch_after=now()-interval '1 second'
                WHERE restart_count=1 AND launch_after BETWEEN now() AND now()+interval '31 seconds'
                """))
                Require(await speed.ExecuteNonQueryAsync()==1,"Timed out pass was not rescheduled");
            var again=await Claim();
            Require(first!=again && await DesktopPublisher.ArmLobby(db,again) is TimeSpan,"No new deadline or session");
            await using(var healed=db.CreateCommand("""
                SELECT recovery_mode='' AND upload_attempt=2 AND target_version='1.0.1'
                FROM gc.workshop_releases WHERE id=$1 AND state='queued' AND NOT stop_requested
                """))
            {
                healed.Parameters.AddWithValue(approved);
                Require(await healed.ExecuteScalarAsync() is true,"Previous worker left a timed-out receipt stuck on confirmation");
            }
            Console.WriteLine("Verified Stop/Resume confirmation expiry and recovery from the previous worker without duplicating the approved release.");
            readsForLobby=0;
            await DesktopPublisher.LobbyPass(token=>LobbyBatch(again,token),TimeSpan.FromSeconds(8));
            await WorkshopDispatch.Finish(db,again,"Finished");
            await ResumeLobby(HttpStatusCode.Conflict);
            var finalLobby=(await Status()).GetProperty("jobs").EnumerateArray().Single(x=>x.GetProperty("id").GetGuid()==approved);
            Require(cycles==2 && launched==2 && finalLobby.GetProperty("state").GetString()=="published" &&
                finalLobby.GetProperty("upload_attempt").GetInt32()==3,"Lobby did not rebuild and confirm the same target");
            Console.WriteLine("Verified signed Lobby recovery, expired confirmation, 30-minute cap, fresh session, rebuild, duplicate rejection and publication.");
        }
        finally { root.Delete(true); }
    }

    sealed class HistoryHandler(WorkshopMod mod):HttpMessageHandler
    {
        public HashSet<string> Requests {get;}=[];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Require(request.RequestUri!.Query.StartsWith("?gc_check=") && Requests.Add(request.RequestUri.AbsoluteUri)
                && request.Headers.CacheControl is {NoCache:true,NoStore:true},"Reused cacheable Workshop check");
            var asset=new {id=mod.Id,currentVersionNumber="1.0.20",currentVersionId=2513380};
            var row=new {id=Requests.Count==2?"2484689":"2513380",approved=true,published=true,processing="SUCCESS",
                createdAt=DateTimeOffset.UtcNow,version="1.0.20",changelog="Confirmed"};
            var json=JsonSerializer.Serialize(new {props=new {pageProps=new {asset,changelogs=new {rows=new[]{row}}}}});
            var result=new HttpResponseMessage(HttpStatusCode.OK)
                {Content=new StringContent("<script id=\"__NEXT_DATA__\">"+json+"</script>")};
            if(Requests.Count==1)result.Headers.Age=TimeSpan.FromHours(22);
            return Task.FromResult(result);
        }
    }

    static async Task ChangelogTests()
    {
        var mod=WorkshopMod.All.Single(m=>m.Key=="Missions");
        var handler=new HistoryHandler(mod);
        using var client=new HttpClient(handler);
        try{await WorkshopVersion.Read(client,mod,default);throw new Exception("Stale response accepted");}
        catch(HttpRequestException e) when(Temporary(e)){}
        try{await WorkshopVersion.Read(client,mod,default);throw new Exception("Mismatched Workshop ID accepted");}
        catch(WorkshopPending){}
        var live=await WorkshopVersion.Read(client,mod,default);
        Require(live.Version=="1.0.20" && NextVersion(live.Version)=="1.0.21" && handler.Requests.Count==3,"Wrong live revision");
        Console.WriteLine("Verified fresh changelog checks and rejection of stale or inconsistent Workshop replies.");
    }

    static async Task ProcessTests()
    {
        var root=Directory.CreateTempSubdirectory("publisher-process-");
        try
        {
            Require(WorkshopLog.Stage("ENGINE: -publishAddonDir secret\nBACKEND: Logged in as secret\nBACKEND: Upload pending account secret")=="L3 Waiting for Workshop" &&
                WorkshopLog.Stage("ENGINE: -publishAddonDir secret")=="","Unsafe upload progress");
            Require(WorkshopLog.Summary("PUBLISH (E): Failed to open file, access denied secret").Contains("file access"),
                "File access misdiagnosed as account access");
            var processing=root.CreateSubdirectory("processing");
            var upload=new System.Diagnostics.ProcessStartInfo("test");
            foreach(var arg in new[]{"-publishAddon","-logsDir",processing.FullName})upload.ArgumentList.Add(arg);
            var source=Path.Combine(processing.FullName,"console.log");
            await File.WriteAllTextAsync(source,"DEFAULT: Project uploaded successfully\nChecking addon processing status...");
            Require(await DesktopPublisher.ProcessingAtLimit(upload,default),"Stopped healthy Workshop processing");
            await File.AppendAllTextAsync(source,"\nError Message: Asset processing took too long. Please retry the upload.");
            Require(!await DesktopPublisher.ProcessingAtLimit(upload,default),"Kept an expired processing request");
            await File.WriteAllTextAsync(source,"DEFAULT: Starting upload");
            Require(!await DesktopPublisher.ProcessingAtLimit(upload,default),"Extended a hung transfer");
            Console.WriteLine("Verified the watchdog distinguishes uploaded files, backend processing expiry and a stalled transfer.");
            var locked=root.CreateSubdirectory("locked");
            await using(var stream=File.Open(Path.Combine(locked.FullName,"console.log"),FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                var log=await WorkshopLog.Read(locked.FullName,default);
                Require(log=="" && Classify(-1,log,true).Outcome==Outcome.Retry,"Locked log swallowed the timeout");
            }
            Console.WriteLine("Verified a locked console log cannot prevent the watchdog retry.");
            // One stalled process must exit before the next Workbench job starts.
            var sent=new ConcurrentQueue<string>();
            var timeoutSeen=false;
            var active=0;
            var results=await Task.WhenAll(WorkshopMod.All.Select((mod,i)=>{
                var job=new DesktopPublisher.Job(Guid.NewGuid(),mod,Sha,Prior.Version,"test",false);
                var delivered=false;
                return WorkshopUpload.Run(job,_=>Task.FromResult(delivered?Live(job):Prior),async (n,ct)=>{
                    Require(Interlocked.Increment(ref active)==1,"Two upload processes overlapped");
                    sent.Enqueue(mod.Key);
                    try
                    {
                        var command=new System.Diagnostics.ProcessStartInfo("dotnet"){UseShellExecute=false,CreateNoWindow=true};
                        command.Environment.Remove("ConnectionStrings__Gc");
                        var hang=i==0 && n==1;
                        var child=hang?"0":(i+1).ToString();
                        foreach(var arg in new[]{typeof(PublisherTests).Assembly.Location,"--test-child",root.FullName,child})
                            command.ArgumentList.Add(arg);
                        if(!hang)File.WriteAllText(Path.Combine(root.FullName,"go"),"ready");
                        var exit=await DesktopPublisher.RunWorkbench(command,TimeSpan.FromSeconds(hang?4:15),ct);
                        Require(File.Exists(Path.Combine(root.FullName,child+".ready")) && exit.Timeout==hang,
                            "Unexpected child process exit");
                        if(hang)timeoutSeen=true;
                        else delivered=exit.Code==0;
                        return Classify(exit.Code,"",exit.Timeout);
                    }
                    finally {Interlocked.Decrement(ref active);}
                },_=>Task.CompletedTask,()=>Task.FromResult(false),(_,_)=>Task.CompletedTask,default);
            }));
            Require(timeoutSeen && results.All(r=>r.State=="published") &&
                sent.SequenceEqual(new[]{"Core","Lobby","Units","Missions","Workshop","Core"}),"Hung process starved the queue");
            Console.WriteLine("Verified serial Windows processes. Core timed out, four others completed, then Core succeeded.");
        }
        finally {root.Delete(true);}
    }

    static async Task PendingTests(DesktopPublisher.Job job)
    {
        const string start="BACKEND (E): [RestApi] TYPE:[WorkshopApi/CreateAssetUpload] ENV:[production] Error Code:400";
        var line=start+" - Bad Request, apiCode=\"workshopApi.assetVersionUploadPending\", uid=\"safe-test-id\", "+
            "message=\"Version 1.0.1 of asset "+job.Mod.Id+" is still being processed. Approximately 2 minute(s) remaining until the upload times out.\"";
        const string cleanup="BACKEND (E): [RestApi] TYPE:[WorkshopApi/CancelAssetUpload] Error Code:400, apiCode=\"ResourceNotFoundError\"";
        var expired="DEFAULT: Project uploaded successfully\nError Message: Asset processing took too long. Please retry the upload";
        Require(Classify(1,expired,false,job).Outcome==Outcome.Retry && WorkshopLog.Summary(expired).Contains("processing timed out") &&
                Classify(1,expired+"\nBACKEND (E): HTTP 403 forbidden",false,job).Outcome==Outcome.Rejected &&
                Classify(0,expired+"\nDEFAULT: Project uploaded successfully",false,job).Outcome==Outcome.Submitted,
                "Processing timeout confused with a completed transfer");
        var error=Classify(1,line+"\nDEFAULT (E): Uploading failed!\n"+cleanup,true,job);
        Require(error.Outcome==Outcome.Retry && error.PendingWindow==TimeSpan.FromMinutes(3),"Lost processing deadline");
        var previous="DEFAULT: Project uploaded successfully\nChecking addon processing status...\n"+line+"\nChecking addon processing status...";
        Require(Classify(1,previous,false,job).PendingWindow==TimeSpan.FromMinutes(3),"A progress banner hid a newer pending response");
        var startup="BACKEND: WorkshopApi/UploadPermissions request succeeded\nENGINE: C:\\build\\upload-1\\scripts loaded successfully\n";
        Require(Classify(1,startup+line,true,job).PendingWindow==TimeSpan.FromMinutes(3),"Startup mistaken for receipt");
        var evidence=WorkshopLog.Summary(line.Replace("2 minute","9 minute")+"\n"+line);
        Require(!evidence.Contains("9 min"),"Old countdown obscured the latest deadline");
        Require(evidence.Contains("assetVersionUploadPending") && evidence.Contains("2 min") &&
            !evidence.Contains(job.Mod.Id) && !evidence.Contains("safe-test-id"),"Unsafe Workshop reply");
        Require(Classify(1,line.Replace("1.0.1","1.0.2"),true,job).Outcome==Outcome.Unknown &&
            Classify(1,line.Replace(job.Mod.Id,"DEADBEEFDEADBEEF"),true,job).Outcome==Outcome.Unknown &&
            Classify(1,line.Replace("Approximately","Unknown"),true,job).Outcome==Outcome.Unknown,"Unverified pending version retried");
        Require(Classify(1,start,true,job).Outcome==Outcome.Rejected &&
            Classify(1,start.Replace("400","503")+"\n"+cleanup,true,job).Outcome==Outcome.Retry &&
            Classify(1,line+"\nBACKEND (E): HTTP 403 forbidden",true,job).Outcome==Outcome.Rejected &&
            Classify(1,line+"\nDEFAULT: Project uploaded successfully",true,job).Outcome==Outcome.Submitted,
            "Rejection, accepted submission or service outage hidden");
        var waits=0;
        var sends=0;
        var reads=0;
        async Task<Result> Trial(int confirmAfter,bool stop=false)
        {
            waits=sends=reads=0;
            return await WorkshopUpload.Run(job,_=>{
                reads++;
                return Task.FromResult(waits>=confirmAfter || sends==2?Live(job):Prior);
            },(attempt,_)=>{
                Require(++sends==attempt && (attempt==1 || waits==3),"Re-sent before Workshop timeout");
                return Task.FromResult(error);
            },p=>{
                if(p.Wait!=null)
                {
                    Require(p.Wait==TimeSpan.FromMinutes(1) && ++waits<=3,"Incorrect processing check interval");
                }
                return Task.CompletedTask;
            },()=>Task.FromResult(stop && waits==1),(_,_)=>Task.CompletedTask,default);
        }
        Require((await Trial(2)).State=="published" && sends==1 && reads==4,"Late success was not detected");
        Require((await Trial(4)).State=="published" && sends==2 && reads==6,"Missing check after timeout");
        Require((await Trial(4,true)).State=="verify" && sends==1,"Operator stop overridden during processing");
        Console.WriteLine("Verified Workshop 400 processing deadlines, approval and version match, late success, stop and error redaction.");
    }

    static async Task RetryTests()
    {
        Require(NextVersion("1.0.19")=="1.0.20" && NextVersion("2.3.4.5")=="2.3.4.6","Version calculation");
        Require(DesktopPublisher.BuildCrashed(unchecked((int)0xc0000005),false,"") &&
            DesktopPublisher.BuildCrashed(1,true,"") && DesktopPublisher.BuildCrashed(1,false,"Unhandled exception") &&
            !DesktopPublisher.BuildCrashed(1,false,"SCRIPT (E): missing type") &&
            !DesktopPublisher.BuildCrashed(1,false,"ENGINE (E): Required addon not found"),
            "Preparation crash and genuine content errors confused");
        Require(Classify(unchecked((int)0xc0000005),"",false).Outcome==Outcome.Retry,"Windows process crash must retry");
        foreach(var code in new[]{401,403,409,413,422})
            Require(Classify(1,"BACKEND (E): HTTP "+code,true).Outcome==Outcome.Rejected,"Must stop on "+code);
        foreach(var code in new[]{408,429,500,502,503,504})
            Require(Classify(1,"BACKEND (E): HTTP "+code,false).Outcome==Outcome.Retry,"Transient "+code);
        Require(Classify(0,"BACKEND (E): Timeout was reached",false).Outcome==Outcome.Retry,"Backend timeout with clean exit");
        Require(Classify(0,"WORKSHOP (E): Connection reset",false).Outcome==Outcome.Retry,"Dropped connection");
        Require(Classify(1,"PUBLISH: Unexpected error",false).Outcome==Outcome.Retry,"Unexpected exit must relaunch");
        var job=new DesktopPublisher.Job(Guid.NewGuid(),WorkshopMod.All[0],Sha,Prior.Version,"Update",false);
        await PendingTests(job);
        int sends=0;
        var rejected=await WorkshopUpload.Run(job,_=>sends==0?Task.FromResult(Prior):throw new HttpRequestException(),
            (_,_)=>{sends++;return Task.FromResult(Classify(1,"BACKEND (E): HTTP 403",false));},
            _=>Task.CompletedTask,()=>Task.FromResult(false),(_,_)=>throw new Exception("Retried denied upload"),default);
        Require(rejected.State=="failed" && rejected.Detail.Contains("permissions") && sends==1,"Rejected upload error hidden");
        sends=0;
        var waits=new List<double>();
        Task Report(Progress p){if(p.Wait!=null)waits.Add(p.Wait.Value.TotalSeconds);return Task.CompletedTask;}
        Task<bool> Never()=>Task.FromResult(false);
        Task Delay(TimeSpan _,CancellationToken __)=>Task.CompletedTask;
        Task<Attempt> Timeout(int i,CancellationToken _){sends++;return Task.FromResult(Classify(1,"",true));}
        var result=await WorkshopUpload.Run(job,_=>Task.FromResult(sends>=6?Live(job):Prior),Timeout,Report,Never,Delay,default);
        Require(result.State=="published" && sends==6 && waits.SequenceEqual(new double[]{60,120,240,300,300}),"Capped exponential retries");
        sends=0;
        var reads=0;
        var limited=job with {FullCycle=true,Mod=WorkshopMod.All.Single(m=>m.Key=="Lobby")};
        var slept=TimeSpan.Zero;
        result=await WorkshopUpload.Run(limited,_=>Task.FromResult(sends==2?Live(limited):Prior),
            (_,_)=>{sends++;return Task.FromResult(Classify(1,"BACKEND (E): HTTP 429",false));},
            Report,Never,(delay,_)=>{slept+=delay;return Task.CompletedTask;},default);
        Require(sends==2 && slept==TimeSpan.FromMinutes(5) && result.State=="published","Lobby ignored Workshop rate limit");
        sends=0;
        result=await WorkshopUpload.Run(job,_=>(++reads) switch {
            1=>Task.FromResult(Prior),2=>throw new WorkshopPending(),3=>throw new HttpRequestException(),
            4=>Task.FromResult(Prior),_=>Task.FromResult(Live(job))
        },Timeout,Report,Never,Delay,default);
        Require(result.State=="published" && sends==1,"Ambiguous Workshop status duplicated an upload");
        sends=0;
        reads=0;
        result=await WorkshopUpload.Run(job,_=>{
            reads++;
            if(reads>1 && reads<=66)throw new HttpRequestException("Outage",null,HttpStatusCode.ServiceUnavailable);
            return Task.FromResult(sends==2?Live(job):Prior);
        },(attempt,ct)=>{
            Require(attempt==1 || reads>67,"Attempt started without a healthy status check");
            return Timeout(attempt,ct);
        },Report,Never,Delay,default);
        Require(result.State=="published" && sends==2,"Long outage stopped retries or caused duplicate uploads");
        sends=0;
        reads=0;
        result=await WorkshopUpload.Run(job,_=>Task.FromResult(++reads>70?Live(job):Prior),
            (number,_)=>{
                Require(number==1 && ++sends<=2,"Deferred checks consumed an upload or repeated a submission");
                return Task.FromResult(sends==1?new Attempt(Outcome.Deferred,"Waiting for host"):new Attempt(Outcome.Submitted,"Sent"));
            },Report,Never,Delay,default);
        Require(result.State=="published" && sends==2 && reads==71,"Long confirmation stopped checking or resent");
        Console.WriteLine("Verified preflight retry without consuming an attempt and long confirmation without duplicate submission.");
        sends=0;
        result=await WorkshopUpload.Run(job,_=>Task.FromResult(Live(job) with {Notes="Another release"}),Timeout,Report,Never,Delay,default);
        Require(result.State=="failed" && sends==0,"Unexpected new Workshop version overwritten");
        result=await WorkshopUpload.Run(job,_=>Task.FromResult(Prior),Timeout,Report,()=>Task.FromResult(true),Delay,default);
        Require(result.State=="cancelled" && sends==0,"Pre-upload stop ignored");
        Console.WriteLine("Verified retry delays, pending review, outage handling, cancellation and version conflicts.");
    }
}
