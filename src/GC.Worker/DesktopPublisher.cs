using System.Diagnostics;
using GC.Infrastructure;
using Npgsql;

namespace GC.Worker;

internal static partial class DesktopPublisher
{
    internal record Job(Guid Id,WorkshopMod Mod,string Sha,string Version,string Notes,bool Test);
    internal static async Task Website(NpgsqlDataSource db,string wb,string addons,Guid session)
    {
        await using var request=db.CreateCommand("""
            UPDATE gc.workshop_dispatch SET connected=true
            WHERE session_id=$1 AND NOT connected AND started_at>now()-interval '2 minutes'
            RETURNING publish,steam_user
            """);
        request.Parameters.AddWithValue(session);
        bool publish;
        await using(var row=await request.ExecuteReaderAsync())
        {
            if(!await row.ReadAsync())return;
            publish=row.GetBoolean(0);
            if(row.GetString(1).Length>0)Environment.SetEnvironmentVariable("GC_PUBLISHER_STEAM_USER",row.GetString(1));
        }
        var reason="Publisher stopped before completing the request.";
        try
        {
            if(publish && WorkbenchOpen())reason="Workbench is already open. Close the editor before publishing.";
            else if(!File.Exists(Path.Combine(Environment.GetEnvironmentVariable("GC_PUBLISHER_STEAM_ROOT")??"","steamcmd.exe")))
                reason="SteamCMD was not found in the configured Steam library.";
            else await Run(db,wb,addons,publish,session);
        }
        finally {await WorkshopDispatch.Finish(db,session,reason);}
    }

    public static async Task Run(NpgsqlDataSource db,string wb,string addons,bool enabled,Guid? website=null)
    {
        var isolated=website.HasValue && !enabled;
        var steam=SteamUpdates.FromEnvironment(website.HasValue,isolated);
        if(!OperatingSystem.IsWindows() || !Environment.UserInteractive || Process.GetCurrentProcess().SessionId==0 ||
           Path.GetFileName(wb)!="ArmaReforgerWorkbenchSteamDiag.exe" ||
           (steam==null && (!File.Exists(wb) || addons.Split(',').Any(dir=>!Directory.Exists(dir)))))
            throw new InvalidOperationException("Start from an interactive Windows session with stable Tools and downloaded addons.");
        Directory.CreateDirectory(ReleaseSource.Root);
        using var exclusive=File.Open(Path.Combine(ReleaseSource.Root,"publisher.lock"),FileMode.OpenOrCreate,FileAccess.Write,FileShare.None);
        var session=website??Guid.NewGuid();
        using var stop=new CancellationTokenSource();
        Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;stop.Cancel();};
        var ct=stop.Token;
        Console.WriteLine(enabled?"Publishing enabled for new website approvals.":"Test only. Uploads disabled.");
        if(website==null)Console.WriteLine("Leave this window open. Ctrl+C disconnects the publisher.");
        await using var lease=await db.OpenConnectionAsync(ct);
        await using var acquire=new NpgsqlCommand("SELECT pg_try_advisory_lock(583104031)",lease);
        if(await acquire.ExecuteScalarAsync(ct) is not true)throw new InvalidOperationException("Another publisher is online.");
        if(!isolated && WorkbenchOpen())throw new InvalidOperationException("Close Workbench before starting the publisher.");
        await using var recover=db.CreateCommand("""
            UPDATE gc.workshop_runs SET state='failed',detail='Publisher session ended. Start a new scan.',updated_at=now()
              WHERE state IN ('requested','running');
            UPDATE gc.workshop_releases SET state='failed',detail='Interrupted scan.',updated_at=now()
              WHERE state='comparing' AND run_id IS NOT NULL;
            UPDATE gc.workshop_releases SET state='failed',detail='Packing was interrupted. Prepare again.' WHERE state='packing';
            UPDATE gc.workshop_releases SET state='verify',detail='Interrupted during upload. Verify Workshop before retrying.' WHERE state='uploading';
            UPDATE gc.workshop_releases SET state='draft',detail='New publisher session. Review again.' WHERE state='queued'
            """);
        if(website==null)
        {
            await using var guard=db.CreateCommand("SELECT EXISTS(SELECT FROM gc.workshop_dispatch)");
            if(await guard.ExecuteScalarAsync(ct) is true)throw new InvalidOperationException("Website request pending.");
            await recover.ExecuteNonQueryAsync(ct);
        }
        try
        {
            while(!ct.IsCancellationRequested)
            {
                await using var beat=new NpgsqlCommand("""
                    INSERT INTO gc.workshop_publisher(session_id,seen_at,enabled,steamcmd,full_test) VALUES($1,now(),$2,$3,true)
                    ON CONFLICT(singleton) DO UPDATE SET session_id=$1,seen_at=now(),enabled=$2,steamcmd=$3,full_test=true
                    """,lease);
                beat.Parameters.AddWithValue(session);
                beat.Parameters.AddWithValue(enabled);
                beat.Parameters.AddWithValue(steam!=null);
                if(website==null)await beat.ExecuteNonQueryAsync(ct);
                var batchAddons=addons;
                if(steam!=null && await Batch(db,session,enabled,steam.Ensure,ReleaseQueue.Compare,
                    job=>Execute(db,job,wb,batchAddons,ct,isolated,verified:path=>batchAddons=path+","+batchAddons),ct,
                    (id,report,token)=>ManualPackage.Build(db,id,wb,addons,report,token)))
                {
                    if(website!=null)return;
                    continue;
                }
                await using var take=db.CreateCommand("""
                    UPDATE gc.workshop_releases SET state='packing',updated_at=now(),detail='Checking revision and building package…'
                    WHERE id=(SELECT id FROM gc.workshop_releases WHERE state='queued' AND session_id=$1 AND (dry_run OR $2)
                      AND updated_at>now()-interval '30 minutes' ORDER BY updated_at LIMIT 1 FOR UPDATE SKIP LOCKED)
                    RETURNING id,mod,revision,version,notes,dry_run
                    """);
                take.Parameters.AddWithValue(session);
                take.Parameters.AddWithValue(enabled);
                Job? job=null;
                await using(var r=await take.ExecuteReaderAsync(ct))
                    if(await r.ReadAsync(ct))job=new(r.GetGuid(0),WorkshopMod.All.Single(m=>m.Key==r.GetString(1)),
                        r.GetString(2),r.GetString(3),r.GetString(4),r.GetBoolean(5));
                if(job!=null)
                {
                    // Advertise no new work while this session owns a release.
                    await using var busy=db.CreateCommand("UPDATE gc.workshop_publisher SET seen_at='-infinity' WHERE session_id=$1");
                    busy.Parameters.AddWithValue(session);
                    await busy.ExecuteNonQueryAsync(ct);
                    if(steam!=null)
                    {
                        try {await steam.Ensure(message=>ReleaseQueue.Set(db,job.Id,"packing",message,ct),ct);}
                        catch(Exception e)
                        {
                            Console.Error.WriteLine(e);
                            await ReleaseQueue.Set(db,job.Id,"failed",SteamUpdates.Failure(e),CancellationToken.None);
                            if(website!=null)return;
                            continue;
                        }
                    }
                    await Execute(db,job,wb,addons,ct,isolated);
                }
                if(website!=null)return;
                if(job==null)await Task.Delay(3000,ct);
            }
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){}
        finally
        {
            await using var offline=db.CreateCommand("UPDATE gc.workshop_publisher SET seen_at='-infinity' WHERE session_id=$1");
            offline.Parameters.AddWithValue(session);
            await offline.ExecuteNonQueryAsync();
        }
    }

    static bool WorkbenchOpen()=>Process.GetProcessesByName("ArmaReforgerWorkbenchSteamDiag").Length!=0;

    internal static async Task Execute(NpgsqlDataSource db,Job job,string wb,string addons,CancellationToken token,bool isolatedTest=false,
        Func<string,Task>? report=null,Action<string>? collect=null,Action<string>? verified=null)
    {
        var upload=false;
        var phase="checking the GitHub revision";
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(60));
        var ct=timeout.Token;
        var root=Path.Combine(ReleaseSource.Root,job.Mod.Key,Guid.NewGuid().ToString("N"));
        Console.WriteLine($"{job.Mod.Key} {job.Sha} | {root}");
        try
        {
            Task Progress(string message)=>report!=null?report(message):ReleaseQueue.Set(db,job.Id,"packing",message,ct);
            if(collect==null)await ReleaseQueue.BeginBuild(db,job.Id,ct);
            var source=ReleaseSource.For(job.Mod);
            if(await source.Fetch(job.Mod,ct)!=job.Sha)throw new InvalidOperationException("GitHub changed. Prepare again.");
            phase="staging the approved files";
            await Progress("Extracting approved files from GitHub…");
            var project=await ReleasePackage.Stage(source,job.Mod,job.Sha,root,ct);
            var packed=Path.Combine(root,"packed");
            var notes=Path.Combine(root,"changes.txt");
            var marker=ReleaseQueue.Marker(job.Id,job.Sha);
            await File.WriteAllTextAsync(notes,job.Notes+"\n\n"+marker,ct);
            async Task Workbench(params string[] args)
            {
                if(!(isolatedTest && job.Test) && WorkbenchOpen())throw new InvalidOperationException("Another Workbench is open.");
                var p=new ProcessStartInfo(wb){WorkingDirectory=Path.GetDirectoryName(wb)!,UseShellExecute=false,
                    WindowStyle=ProcessWindowStyle.Normal};
                // Allow DirectX software rendering when the host has no compatible hardware adapter.
                foreach(var arg in new[]{"-enableWARP","-gproj",project,"-addonsDir",addons})p.ArgumentList.Add(arg);
                // Keep test and pack logs isolated. Only the upload uses the linked operator profile.
                var profile=Path.Combine(root,args.Contains("-validate")?"validation":"packing");
                if(!upload)
                {
                    Directory.CreateDirectory(profile);
                    foreach(var arg in new[]{"-profile",profile,"-forceSettings",Path.Combine(root,"settings.ini")})p.ArgumentList.Add(arg);
                }
                foreach(var arg in args)p.ArgumentList.Add(arg);
                ct.ThrowIfCancellationRequested();
                using var child=Process.Start(p)??throw new IOException("Could not start Workbench.");
                await child.WaitForExitAsync(ct);
                if(collect!=null && child.ExitCode!=0)
                {
                    var path=Directory.EnumerateFiles(profile,"console.log",SearchOption.AllDirectories).FirstOrDefault();
                    if(path!=null && args.Contains("-validate"))
                        throw new ManualPackage.BuildError(ManualPackage.ValidationFailure(job.Mod.Key,await File.ReadAllTextAsync(path,ct)));
                    throw new ManualPackage.BuildError($"{job.Mod.Key} stopped while {phase}. Workbench exit code {child.ExitCode}. Check the Workbench log.");
                }
                if(child.ExitCode!=0)throw new IOException("Workbench exit "+child.ExitCode);
                if(!upload)
                {
                    var log=await File.ReadAllTextAsync(Directory.GetFiles(profile,"console.log",SearchOption.AllDirectories).Single(),ct);
                    if((args.Contains("-validate") && !log.Contains("Script validation successful.")) ||
                        System.Text.RegularExpressions.Regex.IsMatch(log,@"SCRIPT\s+\(E\)|ENGINE\s+\(E\): .*addon .*not found"))
                    {
                        if(collect!=null)throw new ManualPackage.BuildError(ManualPackage.ValidationFailure(job.Mod.Key,log));
                        throw new InvalidDataException("Workbench validation failed. See "+profile);
                    }
                }
            }
            phase="validating scripts";
            await Progress("Validating scripts in Workbench…");
            await Workbench("-exitAfterInit","-wbModule=ScriptEditor","-run","-validate","PC");
            phase="packing the addon";
            await Progress("Packing the addon in Workbench…");
            await Workbench("-wbModule=ResourceManager","-packAddon","-packAddonDir",packed);
            phase="checking packed files";
            await Progress("Checking packed files…");
            ReleasePackage.Check(packed,job.Mod);
            if(collect!=null)
            {
                collect(packed);
                return;
            }
            verified?.Invoke(packed);
            if(job.Test)
            {
                await ReleaseQueue.Set(db,job.Id,"draft","Test package passed. Nothing uploaded.",ct);
                return;
            }
            phase="checking for intervening releases or active players";
            await Progress("Rechecking GitHub, the Workshop version and player count…");
            var live=await WorkshopVersion.Read(job.Mod,ct);
            if(live.Version!=job.Version || await source.Fetch(job.Mod,ct)!=job.Sha)
                throw new InvalidOperationException("Workshop or GitHub changed. Prepare again.");
            await using var active=db.CreateCommand("""
                SELECT EXISTS(SELECT FROM gc.game_host_status WHERE checked_at>now()-interval '90 seconds'
                    AND (process_started_at IS NULL OR (live->>'count')::int=0))
                """);
            if(await active.ExecuteScalarAsync(ct) is not true)throw new InvalidOperationException("Players online or server status unavailable.");
            await ReleaseQueue.Set(db,job.Id,"uploading","Uploading the package to Workshop…",ct);
            upload=true;
            await Workbench("-wbModule=ResourceManager","-publishAddon","-publishAddonDir",packed,"-publishAddonChangeNoteFile",notes);
            for(int attempt=0;attempt<20;attempt++)
            {
                await ReleaseQueue.Set(db,job.Id,"uploading",$"Waiting for Workshop confirmation · check {attempt+1} of 20 in 15 seconds",ct);
                await Task.Delay(TimeSpan.FromSeconds(15),ct);
                if(await Verify(db,job.Id,job.Mod,job.Sha,job.Version,ct))return;
            }
            throw new IOException("Workshop has not confirmed this update.");
        }
        catch(Exception e)
        {
            if(collect!=null)throw;
            Console.Error.WriteLine(e);
            var detail=phase switch
            {
                "validating scripts"=>"Script validation failed. Check the GC addon dependencies and Workbench installation.",
                "packing the addon"=>"Workbench could not pack the addon. Check dependencies and free disk space.",
                "checking packed files"=>"The packed addon failed verification. No upload attempted.",
                "checking for intervening releases or active players"=>"Check for active players or a new GitHub or Workshop revision, then prepare again.",
                _=>$"Stopped while {phase}. Prepare a fresh draft and retry."
            };
            await ReleaseQueue.Set(db,job.Id,upload?"verify":"failed",upload?
                "Upload outcome unknown. Recheck Workshop before any retry.":detail,CancellationToken.None);
        }
    }

    internal static async Task<bool> Verify(NpgsqlDataSource db,Guid id,WorkshopMod mod,string sha,string prior,CancellationToken ct)
    {
        var live=await WorkshopVersion.Read(mod,ct);
        if(live.Version==prior || !live.Notes.Contains(ReleaseQueue.Marker(id,sha),StringComparison.Ordinal))return false;
        await ReleaseQueue.Set(db,id,"published","Verified on Workshop.",ct,live.Version,live.Created);
        return true;
    }
}
