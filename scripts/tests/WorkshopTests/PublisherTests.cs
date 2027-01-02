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
            var allSending=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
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
                        if(attempt==1 && Interlocked.Increment(ref count)==5)allSending.TrySetResult();
                        await allSending.Task.WaitAsync(TimeSpan.FromSeconds(10),ct);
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
                        if(key=="Core" && attempt==1)return (-1,true);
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
                attempts.Where(p=>p.Key!="Core").All(p=>p.Value==1),"Uploads did not overlap, timed out, or repeated incorrectly");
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
            Console.WriteLine("Verified five simultaneous sends, timeout retry, lost response, stop, denied access, reviewed snapshots and no uploads in test mode.");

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
            // Real Windows processes exercise the same wait, timeout, termination and ownership path.
            var tasks=Enumerable.Range(0,5).Select(i=>{
                var command=new System.Diagnostics.ProcessStartInfo("dotnet"){UseShellExecute=false,CreateNoWindow=true};
                command.Environment.Remove("ConnectionStrings__Gc");
                foreach(var arg in new[]{typeof(PublisherTests).Assembly.Location,"--test-child",root.FullName,i.ToString()})
                    command.ArgumentList.Add(arg);
                return DesktopPublisher.RunWorkbench(command,TimeSpan.FromSeconds(i==0?6:16),default);
            }).ToArray();
            using var wait=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while(root.GetFiles("*.ready").Length!=5)await Task.Delay(20,wait.Token);
            Require(tasks.All(t=>!t.IsCompleted),"Child processes did not overlap");
            File.WriteAllText(Path.Combine(root.FullName,"go"),"ready");
            var results=await Task.WhenAll(tasks);
            Require(results[0].Timeout && results.Skip(1).All(r=>!r.Timeout && r.Code==0),"A stalled process affected its siblings");
            Console.WriteLine("All five independent test processes overlapped. One hung process was stopped, four completed.");
        }
        finally {root.Delete(true);}
    }

    static async Task RetryTests()
    {
        Require(NextVersion("1.0.19")=="1.0.20" && NextVersion("2.3.4.5")=="2.3.4.6","Version calculation");
        foreach(var code in new[]{401,403,409,413,422})
            Require(Classify(1,"BACKEND (E): HTTP "+code,true).Outcome==Outcome.Rejected,"Must stop on "+code);
        foreach(var code in new[]{408,429,500,502,503,504})
            Require(Classify(1,"BACKEND (E): HTTP "+code,false).Outcome==Outcome.Retry,"Transient "+code);
        Require(Classify(0,"BACKEND (E): Timeout was reached",false).Outcome==Outcome.Retry,"Backend timeout with clean exit");
        Require(Classify(0,"WORKSHOP (E): Connection reset",false).Outcome==Outcome.Retry,"Dropped connection");
        Require(Classify(1,"PUBLISH: Unexpected error",false).Outcome==Outcome.Unknown,"Unhandled error must stop");
        var job=new DesktopPublisher.Job(Guid.NewGuid(),WorkshopMod.All[0],Sha,Prior.Version,"Update",false);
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
        result=await WorkshopUpload.Run(job,_=>Task.FromResult(Live(job) with {Notes="Another release"}),Timeout,Report,Never,Delay,default);
        Require(result.State=="failed" && sends==0,"Unexpected new Workshop version overwritten");
        result=await WorkshopUpload.Run(job,_=>Task.FromResult(Prior),Timeout,Report,()=>Task.FromResult(true),Delay,default);
        Require(result.State=="cancelled" && sends==0,"Pre-upload stop ignored");
        Console.WriteLine("Verified retry delays, pending review, outage handling, cancellation and version conflicts.");
    }
}
