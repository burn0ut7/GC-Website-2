using Microsoft.AspNetCore.DataProtection;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using GC.Web;
using GC.Infrastructure;
using GC.Worker;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

internal static class WorkshopApiTest
{
    internal static async Task Run(NpgsqlDataSource db,string[] args)
    {
        if(!db.ConnectionString.Contains("Username=publisher_test"))throw new Exception("Use a disposable publisher_test database.");
        using var fixture=new ServerBuildFixture();
        var builder=WebApplication.CreateBuilder();
        builder.Configuration["ServerMods:ProfileDirectory"]=fixture.Profile;
        builder.Services.AddSingleton(new ServerModBandwidth(builder.Configuration));
        builder.Logging.ClearProviders();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddSingleton(db);
        builder.Services.AddAntiforgery(o=>o.HeaderName="X-CSRF-TOKEN");
        builder.Services.AddAuthorization(o=>o.AddPolicy(SiteNavigation.AdminPolicy,p=>p.RequireAuthenticatedUser()));
        await using var app=builder.Build();
        var subject=Guid.NewGuid();
        app.Use(async (http,next)=>{
            http.User=new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier,subject.ToString())],"test"));
            await next();
        });
        app.UseAuthorization();
        app.MapGet("/token",(IAntiforgery csrf,HttpContext http)=>Results.Text(csrf.GetAndStoreTokens(http).RequestToken!));
        WorkshopAdmin.Map(app,app.MapGroup("/api/admin").RequireAuthorization(SiteNavigation.AdminPolicy));
        ServerModDownloads.Map(app,ManualDownloads.Public);
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        using var client=new HttpClient{BaseAddress=new Uri(app.Urls.First())};
        const string path="/api/admin/workshop";
        Guid id=Guid.Empty;
        var sha=new string('a',40);
        async Task Post(string action,HttpStatusCode expected,bool website=false,string? steamUser=null,string mod="Workshop")
        {
            var result=await client.PostAsJsonAsync(path,new {id,mod,action,revision=sha,notes="Test release",website,steamUser});
            if(result.StatusCode!=expected)throw new Exception(action+" "+result.StatusCode+" "+await result.Content.ReadAsStringAsync());
        }
        await Post("prepare",HttpStatusCode.BadRequest);
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN",await client.GetStringAsync("/token"));
        if(args is ["--manual"])
        {
            const string url="/server-mods/manual";
            await Post("manual",HttpStatusCode.Conflict,true);
            await using var host=db.CreateCommand("INSERT INTO gc.game_host_status(checked_at) VALUES(now()) ON CONFLICT(singleton) DO UPDATE SET checked_at=now(),process_started_at=NULL");
            await host.ExecuteNonQueryAsync();
            await Post("build-install",HttpStatusCode.OK,true);
            await Post("build-install",HttpStatusCode.Conflict,true);
            Guid owner=default;
            await WorkshopDispatch.Tick(db,x=>owner=x,default);
            await using var started=db.CreateCommand("UPDATE gc.game_host_status SET process_started_at=now()");
            await started.ExecuteNonQueryAsync();
            var content=new byte[1024*1024+37];
            Random.Shared.NextBytes(content);
            await DesktopPublisher.Batch(db,owner,false,(_,_)=>Task.FromResult("Ready"),
                (_,_,_,_)=>throw new Exception("Workshop lookup"),_=>throw new Exception("Upload"),default,
                (run,_,token)=>ManualPackage.Save(db,run,WorkshopMod.All.ToDictionary(m=>m.Key,m=>sha),new MemoryStream(content),token));
            await WorkshopDispatch.Finish(db,owner,"Done");
            var buildStatus=(await client.GetFromJsonAsync<JsonElement>(path)).GetProperty("status");
            var channel=buildStatus.GetProperty("manual");
            var latest=buildStatus.GetProperty("lastBuild");
            if(latest.GetProperty("state").GetString()!="complete" || latest.GetProperty("manual_mods")[0].GetString()!="Workshop" ||
               latest.GetProperty("id").GetGuid()!=channel.GetProperty("packages")[0].GetProperty("id").GetGuid())
                throw new Exception("Missing build confirmation");
            id=channel.GetProperty("packages")[0].GetProperty("id").GetGuid();
            if((await client.GetAsync(url)).StatusCode!=HttpStatusCode.NoContent ||
               (await client.GetAsync(url+"/"+id)).StatusCode!=HttpStatusCode.NotFound ||
               !(await client.GetByteArrayAsync(path+"/manual/"+id)).SequenceEqual(content))throw new Exception("Private preview");
            await host.ExecuteNonQueryAsync();
            await Post("build-install",HttpStatusCode.OK,true);
            await WorkshopDispatch.Tick(db,x=>owner=x,default);
            await DesktopPublisher.Batch(db,owner,false,(_,_)=>Task.FromResult("Ready"),
                (_,_,_,_)=>throw new Exception("Workshop lookup"),_=>throw new Exception("Upload"),default,
                async (_,report,_)=>{
                    await report("Workshop validation");
                    throw new ManualPackage.BuildError("Dependency missing. Include Lobby.");
                });
            await WorkshopDispatch.Finish(db,owner,"Done");
            var failed=(await client.GetFromJsonAsync<JsonElement>(path)).GetProperty("status").GetProperty("lastBuild");
            if(failed.GetProperty("state").GetString()!="failed" || failed.GetProperty("id").GetGuid()==id ||
                !failed.GetProperty("detail").GetString()!.Contains("Include Lobby") ||
                !failed.GetProperty("activity").ToString().Contains("Workshop validation"))
                throw new Exception("Failed build did not retain its own reason and step");
            await Post("activate",HttpStatusCode.BadRequest);
            await using var online=db.CreateCommand("INSERT INTO gc.game_host_status(checked_at,process_started_at) VALUES(now(),now()) ON CONFLICT(singleton) DO UPDATE SET checked_at=now(),process_started_at=now()");
            await online.ExecuteNonQueryAsync();
            await Post("install",HttpStatusCode.Conflict);
            await Post("build-install",HttpStatusCode.Conflict,true);
            await using var offline=db.CreateCommand("UPDATE gc.game_host_status SET process_started_at=NULL");
            await offline.ExecuteNonQueryAsync();
            await Post("build-install",HttpStatusCode.OK,true);
            await WorkshopDispatch.Tick(db,x=>owner=x,default);
            await online.ExecuteNonQueryAsync();
            await DesktopPublisher.Batch(db,owner,false,(_,_)=>Task.FromResult("Ready"),
                (_,_,_,_)=>throw new Exception("Workshop lookup"),_=>throw new Exception("Upload"),default,
                (run,_,token)=>ManualPackage.Save(db,run,new(){{"Workshop",sha}},new MemoryStream(content),token));
            await WorkshopDispatch.Finish(db,owner,"Done");
            await using var state=db.CreateCommand("SELECT state FROM gc.server_addon_state");
            if((string?)await state.ExecuteScalarAsync()!="idle")throw new Exception("Queued after game started");
            await offline.ExecuteNonQueryAsync();
            using var output=fixture.Build();
            await Post("build-install",HttpStatusCode.OK,true,mod:string.Join(",",WorkshopMod.All.Select(m=>m.Key)));
            await WorkshopDispatch.Tick(db,x=>owner=x,default);
            await DesktopPublisher.Batch(db,owner,false,(_,_)=>Task.FromResult("Ready"),
                (_,_,_,_)=>throw new Exception("Workshop lookup"),_=>throw new Exception("Upload"),default,
                (run,_,token)=>ManualPackage.Save(db,run,WorkshopMod.All.ToDictionary(m=>m.Key,m=>sha),output,token));
            await WorkshopDispatch.Finish(db,owner,"Done");
            if((string?)await state.ExecuteScalarAsync()!="requested")throw new Exception("Build did not queue installation");
            await Post("install",HttpStatusCode.Conflict);
            await ServerAddonInstall.Tick(db,fixture.Root,default);
            await using var installed=db.CreateCommand("""
                SELECT p.build_number FROM gc.server_addon_state a JOIN gc.manual_packages p ON p.id=a.installed
                JOIN gc.workshop_runs r ON r.id=p.id WHERE a.state='idle' AND a.backup IS NOT NULL AND r.detail LIKE 'Server files installed%'
                """);
            if(await installed.ExecuteScalarAsync() is not int number)throw new Exception("Automatic installation failed");
            var pins=await ServerAddonInstall.LaunchBuild(db,default);
            if(pins.Count!=5 || WorkshopMod.All.Any(m=>pins[m.Id]!="0.0."+number))throw new Exception("Missing installed launch version");
            await fixture.Verify(client,"0.0."+number);
            if(OperatingSystem.IsWindows())await fixture.VerifyLaunch(pins);
            // Reproduce the live failure: four missing directories and Missions without ServerData.
            var folders=Directory.GetDirectories(fixture.Root);
            foreach(var dir in folders)
            {
                if(Path.GetFileName(dir).StartsWith("Missions_"))File.Delete(Path.Combine(dir,"ServerData.json"));
                else Directory.Move(dir,Path.Combine(fixture.Profile,Path.GetFileName(dir)));
            }
            await host.ExecuteNonQueryAsync();
            await Post("build-install",HttpStatusCode.OK,true,mod:string.Join(",",WorkshopMod.All.Select(m=>m.Key)));
            await WorkshopDispatch.Tick(db,x=>owner=x,default);
            await DesktopPublisher.Batch(db,owner,false,(_,_)=>Task.FromResult("Ready"),
                (_,_,_,_)=>throw new Exception("Workshop lookup"),_=>throw new Exception("Upload"),default,
                (run,_,token)=>ManualPackage.Save(db,run,WorkshopMod.All.ToDictionary(m=>m.Key,m=>sha),output,token));
            await WorkshopDispatch.Finish(db,owner,"Done");
            if((string?)await state.ExecuteScalarAsync()!="requested")throw new Exception("Build did not queue installation");
            await Post("install",HttpStatusCode.Conflict);
            await ServerAddonInstall.Tick(db,fixture.Root,default);
            if(await installed.ExecuteScalarAsync() is not int repaired || repaired==number)
                throw new Exception("Missing-folder repair failed");
            foreach(var dir in folders)
            {
                using var info=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir,"ServerData.json")));
                if(info.RootElement.GetProperty("revision").GetProperty("version").GetString()!="0.0."+repaired)
                    throw new Exception("Stale repair metadata");
            }
            foreach(var dir in folders)Directory.Move(dir,Path.Combine(fixture.Profile,"second-"+Path.GetFileName(dir)));
            await ServerAddonInstall.Retire(db,fixture.Root);
            if(Directory.Exists(Path.Combine(fixture.Profile,"gc-server-builds")))throw new Exception("Old build directories remain");
            if(folders.Any(dir=>File.ReadAllText(Path.Combine(dir,"data.pak"))!="original"))
                throw new Exception("Original backup lost after repair");
            Console.WriteLine("Recovered four absent folders and partial Missions, then restored all original Workshop files.");
            Console.WriteLine("Manual dispatch, Workshop isolation, private preview, stopped-server guard and duplicate prevention passed.");
            return;
        }
        if(args is ["--rehearse",var probe,var steam])
        {
            await using var register=db.CreateCommand("INSERT INTO gc.workshop_publisher VALUES(true,gen_random_uuid(),now(),false,true,true) RETURNING session_id");
            var testSession=(Guid)(await register.ExecuteScalarAsync())!;
            await Post("rehearse",HttpStatusCode.OK);
            var common=Path.Combine(steam,"steamapps","common");
            var wb=Path.Combine(common,"Arma Reforger Tools","Workbench","ArmaReforgerWorkbenchSteamDiag.exe");
            var addons=Path.Combine(common,"Arma Reforger","addons")+","+Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),"My Games","ArmaReforger","addons");
            await DesktopPublisher.Batch(db,testSession,false,async (_,ct)=>{
                var info=await new SteamUpdates(Path.GetFullPath(probe),"unused").Metadata(ct);
                if(new SteamUpdates(steam,"unused").Pending(info).Length!=0)throw new Exception("Update local Steam apps first");
                return "Game and Tools current";
            },ReleaseQueue.Compare,job=>{
                if(!job.Test)throw new Exception("Upload attempted");
                return DesktopPublisher.Execute(db,job,wb,addons,default,isolatedTest:true);
            },default);
            var result=(await client.GetFromJsonAsync<JsonElement>(path)).GetProperty("status");
            Console.WriteLine(result.GetProperty("run"));
            if(result.GetProperty("run").GetProperty("state").GetString()!="complete" ||
                result.GetProperty("jobs").EnumerateArray().Count(j=>j.GetProperty("state").GetString() is "current" or "draft")!=5)
                throw new Exception("Incomplete rehearsal");
            return;
        }
        await Post("prepare",HttpStatusCode.OK);
        await Post("prepare",HttpStatusCode.Conflict);
        var status=await client.GetFromJsonAsync<JsonElement>(path);
        id=status.GetProperty("status").GetProperty("jobs")[0].GetProperty("id").GetGuid();
        await ReleaseQueue.Tick(db,default);
        var row=(await client.GetFromJsonAsync<JsonElement>(path)).GetProperty("status").GetProperty("jobs")[0];
        Console.WriteLine(row);
        if(row.GetProperty("state").GetString()!="draft")throw new Exception("Missing draft");
        sha=row.GetProperty("revision").GetString()!;
        await Post("publish",HttpStatusCode.Conflict);
        await Post("test",HttpStatusCode.BadRequest,true,"not a login");
        await Post("test",HttpStatusCode.OK,true);
        Guid captured=Guid.Empty;
        await WorkshopDispatch.Tick(db,key=>captured=key,default);
        if(captured==Guid.Empty)throw new Exception("No website task");
        await WorkshopDispatch.Tick(db,_=>throw new Exception("Repeated task"),default);
        Environment.SetEnvironmentVariable("GC_PUBLISHER_STEAM_ROOT",Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString()));
        await DesktopPublisher.Website(db,"unused","unused",captured);
        var missing=(await client.GetFromJsonAsync<JsonElement>(path)).GetProperty("status");
        if(missing.GetProperty("dispatch").GetBoolean() ||
           !missing.GetProperty("jobs")[0].GetProperty("detail").GetString()!.Contains("SteamCMD was not found"))
            throw new Exception("Desktop startup error did not reach the website");
        await Post("publish",HttpStatusCode.OK,true);
        await WorkshopDispatch.Tick(db,_=>throw new IOException("Simulated missing Windows session"),default);
        await Post("cancel",HttpStatusCode.OK);
        await Post("rehearse",HttpStatusCode.OK,true,"sample_user");
        await Post("sync",HttpStatusCode.Conflict,true);
        await WorkshopDispatch.Tick(db,key=>captured=key,default);
        var session=captured;
        var operations=new List<string>();
        await RunBatch(false,rehearse:true);
        await WorkshopDispatch.Finish(db,session,"Completed");
        await Post("sync",HttpStatusCode.OK,true);
        await WorkshopDispatch.Tick(db,key=>session=key,default);
        await RunBatch(true);
        await WorkshopDispatch.Finish(db,session,"Completed");
        await Post("scan",HttpStatusCode.OK,true);
        await using(var stale=db.CreateCommand("UPDATE gc.workshop_dispatch SET created_at=now()-interval '3 minutes'"))
            await stale.ExecuteNonQueryAsync();
        await WorkshopDispatch.Tick(db,_=>throw new Exception("Expired dispatch started"),default);
        var timedOut=(await client.GetFromJsonAsync<JsonElement>(path)).GetProperty("status");
        if(timedOut.GetProperty("dispatch").GetBoolean() || timedOut.GetProperty("run").GetProperty("state").GetString()!="failed")
            throw new Exception("Stale dispatch not released");
        await Post("prepare",HttpStatusCode.OK);
        await ReleaseQueue.Tick(db,default);
        id=(await client.GetFromJsonAsync<JsonElement>(path)).GetProperty("status").GetProperty("jobs")[0].GetProperty("id").GetGuid();
        Console.WriteLine("Verified on-demand test, duplicate exclusion, single-job recovery and expired launch.");
        await using var insert=db.CreateCommand("INSERT INTO gc.workshop_publisher VALUES(true,gen_random_uuid(),now(),false,true,true) RETURNING session_id");
        session=(Guid)(await insert.ExecuteScalarAsync())!;
        await Post("publish",HttpStatusCode.Conflict);
        await Post("test",HttpStatusCode.OK);
        await Post("cancel",HttpStatusCode.OK);
        await Post("sync",HttpStatusCode.Conflict);
        await Post("scan",HttpStatusCode.OK);
        await Post("scan",HttpStatusCode.Conflict);
        if(!await DesktopPublisher.Batch(db,session,false,
            (_,_)=>throw new IOException("Simulated Steam failure"),
            (_,_,_,_)=>throw new Exception("Comparison attempted"),
            _=>throw new Exception("Publish attempted"),default))throw new Exception("No Steam test run");
        var failure=(await client.GetFromJsonAsync<JsonElement>(path)).GetProperty("status");
        if(failure.GetProperty("run").GetProperty("state").GetString()!="failed" ||
            failure.GetProperty("jobs").EnumerateArray().Count(j=>j.GetProperty("state").GetString()=="failed" &&
                j.GetProperty("run_id").GetGuid()==failure.GetProperty("run").GetProperty("id").GetGuid())!=5)
            throw new Exception("Steam failure left active jobs");
        Console.WriteLine("Simulated Steam failure released all reservations.");
        await Post("scan",HttpStatusCode.OK);
        async Task RunBatch(bool enabled,bool failFirst=false,bool rehearse=false)
        {
            operations.Clear();
            if(!await DesktopPublisher.Batch(db,session,enabled,
                async (report,ct)=>{operations.Add("Steam");await report("Checking");return "checked";},
                async (source,key,mod,ct)=>{
                    operations.Add(mod.Key);
                    await using var change=source.CreateCommand("""
                        UPDATE gc.workshop_releases SET state=$2,revision=$3,estimated=$4,notes='Update',version='1.0.0' WHERE id=$1
                        """);
                    change.Parameters.AddWithValue(key);
                    change.Parameters.AddWithValue(mod.Key is "Core" or "Workshop" || (failFirst && mod.Key=="Units")?"draft":"current");
                    change.Parameters.AddWithValue(sha);
                    change.Parameters.AddWithValue(mod.Key=="Workshop");
                    await change.ExecuteNonQueryAsync(ct);
                }, async job=>{
                    operations.Add((job.Test?"test:":"upload:")+job.Mod.Key);
                    await ReleaseQueue.Set(db,job.Id,job.Test?"draft":failFirst?"verify":"published","simulated",default,job.Test?null:"1.0.1");
                },default))throw new Exception("Run not claimed");
            var expected="Steam,Core,Lobby,Units,Missions,Workshop"+(rehearse?",test:Core,test:Lobby,test:Units,test:Missions,test:Workshop":enabled?",upload:Core":"");
            Console.WriteLine(string.Join(",",operations));
            if(string.Join(",",operations)!=expected)throw new Exception("Unexpected batch order");
            var data=(await client.GetFromJsonAsync<JsonElement>(path)).GetProperty("status");
            if(data.GetProperty("run").GetProperty("state").GetString()!=(failFirst?"failed":"complete"))throw new Exception(data.ToString());
            id=data.GetProperty("jobs").EnumerateArray().First(j=>j.GetProperty("mod").GetString()=="Workshop").GetProperty("id").GetGuid();
        }
        await RunBatch(false);
        await Post("rehearse",HttpStatusCode.OK);
        await RunBatch(false,rehearse:true);
        await Post("baseline",HttpStatusCode.OK);
        await using var enable=db.CreateCommand("UPDATE gc.workshop_publisher SET enabled=true,seen_at=now()");
        await enable.ExecuteNonQueryAsync();
        await Post("sync",HttpStatusCode.OK);
        await RunBatch(true);
        await Post("sync",HttpStatusCode.OK);
        await RunBatch(true,true);
        await Post("sync",HttpStatusCode.Conflict);
        Console.WriteLine("Unconfirmed Core upload stopped Units and blocked automatic retry.");
        async Task Timed(string mod,int seconds,bool test=false,bool late=false)
        {
            await using var create=db.CreateCommand("""
                INSERT INTO gc.workshop_releases(id,mod,requested_by,state,dry_run)
                VALUES(gen_random_uuid(),$1,gen_random_uuid(),'packing',$2) RETURNING id
                """);
            create.Parameters.AddWithValue(mod);
            create.Parameters.AddWithValue(test);
            var key=(Guid)(await create.ExecuteScalarAsync())!;
            await ReleaseQueue.BeginBuild(db,key,default);
            await using var backdate=db.CreateCommand("UPDATE gc.workshop_releases SET build_started_at=now()-$2*interval '1 second' WHERE id=$1");
            backdate.Parameters.AddWithValue(key);
            backdate.Parameters.AddWithValue(seconds);
            await backdate.ExecuteNonQueryAsync();
            if(test)
            {
                await ReleaseQueue.Set(db,key,"draft","Test passed",default);
                await ReleaseQueue.Set(db,key,"cancelled","Discarded draft",default);
                return;
            }
            await ReleaseQueue.Set(db,key,"uploading","Uploading…",default);
            if(late)await ReleaseQueue.Set(db,key,"verify","Delayed verification",default);
            await ReleaseQueue.Set(db,key,"published","Verified",default,"2.0.0",DateTimeOffset.UtcNow);
        }
        await using(var discard=db.CreateCommand("UPDATE gc.workshop_releases SET state='cancelled' WHERE state='draft'"))
            await discard.ExecuteNonQueryAsync();
        await Timed("Units",30);
        await Timed("Units",90);
        await Timed("Units",900,false,true);
        await Timed("Units",12,true);
        await Timed("Lobby",150);
        var report=(await client.GetFromJsonAsync<JsonElement>(path)).GetProperty("status");
        var stats=report.GetProperty("timings").GetProperty("Units");
        if(stats.GetProperty("samples").GetInt32()!=2 || Math.Abs(stats.GetProperty("average_seconds").GetDouble()-60)>2
            || Math.Abs(stats.GetProperty("last_seconds").GetDouble()-90)>2 || Math.Abs(stats.GetProperty("last_test").GetDouble()-12)>2
            || stats.GetProperty("last_published").ValueKind!=JsonValueKind.String
            || report.GetProperty("jobs")[0].GetProperty("activity").GetArrayLength()<3
            || report.GetProperty("run").GetProperty("activity").GetArrayLength()<3)
            throw new Exception(report.ToString());
        Console.WriteLine("Verified per-mod averages, late confirmation exclusion, test timing and activity history.");
        await app.StopAsync();
        Console.WriteLine("Verified CSRF, duplicate exclusion, GitHub preparation, offline & test-only gates, cancellation.");
    }
}
