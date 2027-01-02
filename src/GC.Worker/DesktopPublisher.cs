using System.Diagnostics;
using GC.Infrastructure;
using Npgsql;

namespace GC.Worker;

internal static partial class DesktopPublisher
{
    internal record Job(Guid Id,WorkshopMod Mod,string Sha,string Version,string Notes,bool Test,int PreviousAttempts=0,
        TimeSpan PendingFor=default,bool ConfirmOnly=false,bool FullCycle=false);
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
        var expired=false;
        try
        {
            if(publish && WorkbenchOpen())reason="Workbench is already open. Close the editor before publishing.";
            else if(!File.Exists(Path.Combine(Environment.GetEnvironmentVariable("GC_PUBLISHER_STEAM_ROOT")??"","steamcmd.exe")))
                reason="SteamCMD was not found in the configured Steam library.";
            else if(publish && await ArmLobby(db,session) is TimeSpan remaining)
                await LobbyPass(token=>Run(db,wb,addons,true,session,token),remaining);
            else await Run(db,wb,addons,publish,session);
        }
        catch(RestartLobby retry)
        {
            reason=retry.Message;
            expired=retry.Expired;
        }
        finally {await WorkshopDispatch.Finish(db,session,reason,expired);}
    }

    public static async Task Run(NpgsqlDataSource db,string wb,string addons,bool enabled,Guid? website=null,CancellationToken deadline=default)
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
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(deadline);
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
            UPDATE gc.workshop_releases SET state='failed',retry_at=NULL,detail='Packing was interrupted. Prepare again.' WHERE state='packing';
            UPDATE gc.workshop_releases SET state='verify',retry_at=NULL,detail='Interrupted during upload. Verify Workshop before retrying.' WHERE state='uploading';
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
                    async job=>{
                        var result=await Prepare(db,job,wb,batchAddons,ct,isolated);
                        if(result!=null)batchAddons=result.Packed+","+batchAddons;
                        return result;
                    },package=>Publish(db,package,ct),ct,deadline.CanBeCanceled))
                {
                    if(website!=null)return;
                    continue;
                }
                await using var take=db.CreateCommand("""
                    UPDATE gc.workshop_releases SET state='packing',updated_at=now(),detail='Checking revision and building package…'
                    WHERE id=(SELECT id FROM gc.workshop_releases WHERE state='queued' AND session_id=$1 AND (dry_run OR $2) AND NOT stop_requested AND recovery_mode<>'blocked'
                      AND updated_at>now()-interval '30 minutes' ORDER BY updated_at LIMIT 1 FOR UPDATE SKIP LOCKED)
                    RETURNING id,mod,revision,version,notes,dry_run,upload_attempt,
                        greatest(processing_until-now(),interval '0'),recovery_mode,target_version
                    """);
                take.Parameters.AddWithValue(session);
                take.Parameters.AddWithValue(enabled);
                Job? job=null;
                await using(var r=await take.ExecuteReaderAsync(ct))
                {
                    if(await r.ReadAsync(ct))job=new(r.GetGuid(0),WorkshopMod.All.Single(m=>m.Key==r.GetString(1)),
                        r.GetString(2),r.GetString(3),r.GetString(4),r.GetBoolean(5),r.GetInt32(6),
                        r.GetFieldValue<TimeSpan>(7),r.GetString(8)=="confirm");
                    if(job!=null && job.PreviousAttempts>0 && (job.Test || r.IsDBNull(9) ||
                        r.GetString(9)!=WorkshopUpload.NextVersion(job.Version)))
                    {
                        await ReleaseQueue.Set(db,job.Id,"verify","Check the interrupted upload target before continuing.",ct);
                        job=null;
                    }
                }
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
                    var package=await Prepare(db,job,wb,addons,ct,isolated);
                    if(package!=null && !job.Test)await Publish(db,package,ct);
                }
                if(website!=null)return;
                if(job==null)await Task.Delay(3000,ct);
            }
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested && !deadline.IsCancellationRequested){}
        finally
        {
            await using var offline=db.CreateCommand("UPDATE gc.workshop_publisher SET seen_at='-infinity' WHERE session_id=$1");
            offline.Parameters.AddWithValue(session);
            await offline.ExecuteNonQueryAsync();
        }
    }

    sealed class BuildError(string message):Exception(message);
    sealed class BuildStopped():Exception { }
    internal static bool BuildCrashed(int exit,bool timeout,string log)
    {
        if(System.Text.RegularExpressions.Regex.IsMatch(log,@"(?i)SCRIPT\s+\(E\)|ENGINE\s+\(E\): .*addon .*not found|not enough space|disk full"))return false;
        return timeout || exit<0 || exit!=0 && (string.IsNullOrWhiteSpace(log) ||
            System.Text.RegularExpressions.Regex.IsMatch(log,@"(?i)crash dump|exception_access_violation|unhandled exception|fatal error"));
    }
    internal static string ValidationFailure(string mod,string log)
    {
        var issue=System.Text.RegularExpressions.Regex.Match(log,
            @"(?im)SCRIPT\s+\(E\): [^\r\n]*?([a-z0-9_]+\.c)[,(](\d+)[^\r\n]*?(?:Unknown|Bad) type '([a-z0-9_]+)'");
        if(!issue.Success)return $"{mod} failed Workbench validation. Check the script log and add-on dependencies.";
        var type=issue.Groups[3].Value;
        var hint=type is "GC_MissionObjective" or "GC_StaticSentryPost" or "GC_MissionRadioCallComponent"
            ?"Check the current Lobby dependency for Missions.":"Check the add-on dependencies.";
        return $"{mod} could not find {type} in {issue.Groups[1].Value} at line {issue.Groups[2].Value}. {hint}";
    }

    internal sealed record Package(Job Job,string Workbench,string Project,string Addons,string Packed,string Notes);
    static readonly HashSet<int> Owners=[];
    static bool WorkbenchOpen()
    {
        var processes=Process.GetProcessesByName("ArmaReforgerWorkbenchSteamDiag");
        try {lock(Owners)return processes.Any(process=>!Owners.Contains(process.Id));}
        finally {foreach(var process in processes)process.Dispose();}
    }

    internal static ProcessStartInfo Command(string wb,string project,string addons,params string[] args)
    {
        var p=new ProcessStartInfo(wb){WorkingDirectory=Path.GetDirectoryName(wb)!,UseShellExecute=false,
            WindowStyle=ProcessWindowStyle.Normal};
        p.Environment.Remove("ConnectionStrings__Gc");
        foreach(var arg in new[]{"-enableWARP","-gproj",project,"-addonsDir",addons})p.ArgumentList.Add(arg);
        foreach(var arg in args)p.ArgumentList.Add(arg);
        return p;
    }

    internal static async Task<bool> ProcessingAtLimit(ProcessStartInfo command,CancellationToken ct)
    {
        var index=command.ArgumentList.IndexOf("-logsDir");
        if(!command.ArgumentList.Contains("-publishAddon") || index<0 || index+1>=command.ArgumentList.Count)return false;
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var log=await WorkshopLog.Read(command.ArgumentList[index+1],timeout.Token);
            return System.Text.RegularExpressions.Regex.IsMatch(log,@"(?i)\b(?:project uploaded successfully|checking add-?on processing status)\b") &&
                WorkshopUpload.Classify(1,log,true).Outcome==WorkshopUpload.Outcome.Submitted;
        }
        catch(Exception e)
        {
            Console.Error.WriteLine($"Processing check unavailable ({e.GetType().Name})");
            return false;
        }
    }

    // Only the process we launched may be stopped. Never start a retry while it could still be sending.
    internal static async Task<(int Code,bool Timeout)> RunWorkbench(ProcessStartInfo command,TimeSpan maximum,
        CancellationToken ct,bool allowEditor=false)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(maximum);
        Process child;
        lock(Owners)
        {
            if(!allowEditor && WorkbenchOpen())throw new InvalidOperationException("Another Workbench is open.");
            ct.ThrowIfCancellationRequested();
            child=Process.Start(command)??throw new IOException("Could not start Workbench.");
            Owners.Add(child.Id);
        }
        using(child)
        {
            try
            {
                try { await child.WaitForExitAsync(limit.Token); }
                catch(OperationCanceledException) when(!ct.IsCancellationRequested)
                {
                    // The Workshop can spend about 30 minutes processing after accepting
                    // the files. Preserve the terminal response instead of killing the
                    // only process that can tell us it is safe to retry.
                    if(maximum>=LobbyLimit || !await ProcessingAtLimit(command,ct))throw;
                    using var processing=CancellationTokenSource.CreateLinkedTokenSource(ct);
                    processing.CancelAfter(TimeSpan.FromMinutes(22));
                    await child.WaitForExitAsync(processing.Token);
                }
                return (child.ExitCode,false);
            }
            catch(OperationCanceledException)
            {
                if(!child.HasExited)
                {
                    try { child.Kill(entireProcessTree:true); } catch(InvalidOperationException) when(child.HasExited) {}
                    using var grace=new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    await child.WaitForExitAsync(grace.Token);
                }
                ct.ThrowIfCancellationRequested();
                return (child.ExitCode,true);
            }
            finally { lock(Owners)Owners.Remove(child.Id); }
        }
    }

    internal static async Task<Package?> Prepare(NpgsqlDataSource db,Job job,string wb,string addons,
        CancellationToken token,bool isolatedTest=false)
    {
        var phase="checking the GitHub revision";
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(60));
        var ct=timeout.Token;
        var directory=Guid.NewGuid();
        var root=Path.Combine(ReleaseSource.Root,job.Mod.Key,directory.ToString("N"));
        Console.WriteLine($"{job.Mod.Key} {job.Sha} | {root}");
        try
        {
            Task Progress(string message)=>ReleaseQueue.Set(db,job.Id,"packing",message,ct);
            await ReleaseQueue.BeginBuild(db,job.Id,ct);
            var source=ReleaseSource.For(job.Mod);
            async Task PauseBuild(string reason,int failure)
            {
                if(job.FullCycle)throw new RestartLobby(reason);
                var seconds=Math.Min(300,30*(1<<Math.Min(failure,4)));
                timeout.CancelAfter(TimeSpan.FromMinutes(60));
                await using var pause=db.CreateCommand("""
                    UPDATE gc.workshop_releases SET upload_phase='waiting',retry_at=now()+$2::interval,
                        detail=$3,updated_at=now() WHERE id=$1 AND state='packing' AND approved_by IS NOT NULL
                            AND NOT dry_run AND NOT stop_requested
                    """);
                pause.Parameters.AddWithValue(job.Id);
                pause.Parameters.AddWithValue(TimeSpan.FromSeconds(seconds));
                pause.Parameters.AddWithValue(reason+$" Retrying in {seconds} seconds.");
                if(await pause.ExecuteNonQueryAsync(ct)!=1)throw new BuildStopped();
                while(seconds>0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5),ct);
                    seconds-=5;
                    await using var check=db.CreateCommand("""
                        SELECT NOT stop_requested AND approved_by IS NOT NULL AND NOT dry_run AND state='packing'
                          FROM gc.workshop_releases WHERE id=$1
                        """);
                    check.Parameters.AddWithValue(job.Id);
                    if(await check.ExecuteScalarAsync(ct) is not true)throw new BuildStopped();
                }
                await Progress("Retrying "+phase+"…");
            }
            string head;
            for(var failure=0;;failure++)
            {
                try
                {
                    using var fetch=CancellationTokenSource.CreateLinkedTokenSource(ct);
                    fetch.CancelAfter(TimeSpan.FromMinutes(5));
                    head=await source.Fetch(job.Mod,fetch.Token);
                    break;
                }
                catch(Exception e) when(!job.Test && !ct.IsCancellationRequested && (e is IOException || WorkshopUpload.Temporary(e)))
                {
                    await PauseBuild("Cannot fetch the approved GitHub project.",failure);
                }
            }
            if(!await ReleasePackage.StillCurrent(source,job.Mod,job.Sha,head,ct))
            {
                if(job.PreviousAttempts>0)
                {
                    await ReleaseQueue.Set(db,job.Id,"verify","GitHub changed since the timeout. Check Workshop before a fresh release.",ct);
                    return null;
                }
                // Never apply approval of an older commit or its notes to newer content.
                // Refresh just this draft so it can be reviewed without cancelling siblings.
                await using var refresh=db.CreateCommand("""
                    UPDATE gc.workshop_releases SET state='comparing',detail='GitHub changed. Refreshing the draft…',
                        approved_by=NULL,session_id=NULL,dry_run=true,build_started_at=NULL,updated_at=now()
                    WHERE id=$1 AND state='packing'
                    """);
                refresh.Parameters.AddWithValue(job.Id);
                if(await refresh.ExecuteNonQueryAsync(ct)!=1)throw new InvalidOperationException("Release no longer active.");
                await ReleaseQueue.Compare(db,job.Id,job.Mod,ct);
                await using var note=db.CreateCommand("""
                    UPDATE gc.workshop_releases SET detail='GitHub changed. Review the refreshed draft before publishing.'
                    WHERE id=$1 AND state='draft'
                    """);
                note.Parameters.AddWithValue(job.Id);
                await note.ExecuteNonQueryAsync(ct);
                return null;
            }
            phase="staging the approved files";
            await Progress("Extracting approved files from GitHub…");
            var project=await ReleasePackage.Stage(source,job.Mod,job.Sha,root,ct);
            await ReleaseQueue.RecordBuildDirectory(db,job.Id,directory,ct);
            var packed=Path.Combine(root,"packed");
            var notes=Path.Combine(root,"changes.txt");
            await File.WriteAllTextAsync(notes,job.Notes+"\n\n"+ReleaseQueue.Marker(job.Id,job.Sha),ct);
            async Task Workbench(params string[] args)
            {
                var validate=args.Contains("-validate");
                for(var failure=0;;failure++)
                {
                    var suffix=failure==0?"":"-"+(failure+1);
                    var profile=Path.Combine(root,(validate?"validation":"packing")+suffix);
                    Directory.CreateDirectory(profile);
                    if(!validate)
                    {
                        // A crashed packer can leave partial files. Give each
                        // replacement its own empty output and log directories.
                        packed=Path.Combine(root,"packed"+suffix);
                        args[Array.IndexOf(args,"-packAddonDir")+1]=packed;
                    }
                    var p=Command(wb,project,addons,["-profile",profile,"-forceSettings",Path.Combine(root,"settings.ini"),..args]);
                    (int Code,bool Timeout) result;
                    try {result=await RunWorkbench(p,TimeSpan.FromMinutes(30),ct,isolatedTest && job.Test);}
                    catch(Exception e) when(!job.Test && !ct.IsCancellationRequested &&
                        (e is System.ComponentModel.Win32Exception or IOException || e is InvalidOperationException {Message:"Another Workbench is open."}))
                    {
                        await PauseBuild("Workbench could not start. Check for another editor on the server.",failure);
                        continue;
                    }
                    var log=await WorkshopLog.Read(profile,ct);
                    if(!job.Test && BuildCrashed(result.Code,result.Timeout,log))
                    {
                        await PauseBuild(result.Timeout?$"Workbench timed out while {phase}.":$"Workbench crashed while {phase} (exit {result.Code}).",failure);
                        continue;
                    }
                    if(result.Timeout)throw new BuildError($"{job.Mod.Key} timed out while {phase}. Check the Workbench log.");
                    if(result.Code!=0 || log.Length==0 || (validate && !log.Contains("Script validation successful.")) ||
                        System.Text.RegularExpressions.Regex.IsMatch(log,@"SCRIPT\s+\(E\)|ENGINE\s+\(E\): .*addon .*not found"))
                        throw new BuildError(validate?ValidationFailure(job.Mod.Key,log):
                            $"Workbench packing failed (exit {result.Code}). Check dependencies, disk space and the packing log.");
                    break;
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
            if(job.Test)await ReleaseQueue.Set(db,job.Id,"draft","Test package passed. Nothing uploaded.",ct);
            else await Progress("Ready. Waiting for the remaining packages.");
            return new(job,wb,project,addons,packed,notes);
        }
        catch(RestartLobby){throw;}
        catch(Exception) when(job.FullCycle && token.IsCancellationRequested){throw;}
        catch(BuildStopped)
        {
            await ReleaseQueue.Set(db,job.Id,job.PreviousAttempts>0?"verify":"cancelled","Build retries stopped.",CancellationToken.None);
            return null;
        }
        catch(ReleaseQueue.ComparisonError error)
        {
            Console.Error.WriteLine(error);
            return null;
        }
        catch(Exception error)
        {
            Console.Error.WriteLine(error);
            var detail=error is BuildError?error.Message:
                error is InvalidOperationException && error.Message is "GitHub changed. Prepare again." or "Another Workbench is open."?error.Message:
                $"Stopped while {phase}. Check the publisher log. Nothing uploaded.";
            await ReleaseQueue.Set(db,job.Id,"failed",detail,CancellationToken.None);
            return null;
        }
    }

    internal static ProcessStartInfo UploadCommand(Package item,string logDirectory)
    {
        if(item.Job.Test)throw new InvalidOperationException("Test packages cannot be uploaded.");
        return Command(item.Workbench,item.Project,item.Addons,"-logsDir",logDirectory,
            "-wbModule=ResourceManager","-publishAddon","-publishAddonDir",item.Packed,
            "-publishAddonVersion",WorkshopUpload.NextVersion(item.Job.Version),"-publishAddonChangeNoteFile",item.Notes);
    }

    // Inject only external boundaries for the Windows integration tests. The database
    // checks, command construction and release transitions always use the real path.
    internal sealed record UploadServices(
        Func<WorkshopMod,CancellationToken,Task<WorkshopVersion>> Read,
        Func<WorkshopMod,CancellationToken,Task<string>> Fetch,
        Func<ProcessStartInfo,TimeSpan,CancellationToken,Task<(int Code,bool Timeout)>> Run,
        Func<TimeSpan,CancellationToken,Task> Delay);
    static readonly UploadServices Live=new(WorkshopVersion.Read,
        (mod,ct)=>ReleaseSource.For(mod).Fetch(mod,ct),(p,max,ct)=>RunWorkbench(p,max,ct),Task.Delay);

    internal static async Task Publish(NpgsqlDataSource db,Package item,CancellationToken ct,UploadServices? external=null)
    {
        var job=item.Job;
        var services=external??Live;
        if(job.Test)throw new InvalidOperationException("Test packages cannot be uploaded.");
        var sent=job.PreviousAttempts>0;
        var phase="checking the Workshop version";
        try
        {
            var target=WorkshopUpload.NextVersion(job.Version);
            async Task<bool> Stopped()
            {
                await using var read=db.CreateCommand("""
                    SELECT stop_requested FROM gc.workshop_releases
                    WHERE id=$1 AND state IN ('packing','uploading') AND NOT dry_run AND approved_by IS NOT NULL
                    """);
                read.Parameters.AddWithValue(job.Id);
                return await read.ExecuteScalarAsync(ct) is not false;
            }
            async Task Report(WorkshopUpload.Progress p)
            {
                await using var update=db.CreateCommand("""
                    UPDATE gc.workshop_releases SET detail=$2,updated_at=now(),target_version=$3,
                      state=CASE WHEN state='packing' AND recovery_mode='confirm' AND upload_attempt>0
                           AND attempt_deadline IS NOT NULL AND $5='waiting' THEN 'uploading' ELSE state END,
                      retry_at=now()+$4::interval,upload_phase=$5
                      WHERE id=$1 AND state IN ('packing','uploading') AND NOT dry_run
                    """);
                update.Parameters.AddWithValue(job.Id);
                update.Parameters.AddWithValue(p.Detail);
                update.Parameters.AddWithValue(target);
                update.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Interval,(object?)p.Wait??DBNull.Value);
                update.Parameters.AddWithValue(p.Phase);
                if(await update.ExecuteNonQueryAsync(ct)!=1)throw new InvalidOperationException("Release no longer active.");
            }
            async Task<WorkshopUpload.Attempt> Attempt(int attempt,CancellationToken token)
            {
                phase="checking the approved GitHub revision";
                using var check=CancellationTokenSource.CreateLinkedTokenSource(token);
                check.CancelAfter(TimeSpan.FromMinutes(5));
                try
                {
                    var head=await services.Fetch(job.Mod,check.Token);
                    if(!await ReleasePackage.StillCurrent(ReleaseSource.For(job.Mod),job.Mod,job.Sha,head,check.Token))
                        return new(WorkshopUpload.Outcome.Rejected,"GitHub changed. Prepare a new draft.");
                }
                catch(Exception error) when(!token.IsCancellationRequested &&
                    (error is IOException || WorkshopUpload.Temporary(error)))
                {
                    return new(WorkshopUpload.Outcome.Deferred,"Could not verify the approved GitHub commit.");
                }
                phase="checking player count and approval";
                var logs=Path.Combine(Path.GetDirectoryName(item.Notes)!,"upload-"+attempt);
                Directory.CreateDirectory(logs);
                var command=UploadCommand(item,logs);
                await using var start=db.CreateCommand("""
                    UPDATE gc.workshop_releases SET state='uploading',upload_phase='sending',upload_evidence='',processing_until=NULL,recovery_mode='',upload_attempt=$2,updated_at=now(),retry_at=NULL
                    WHERE id=$1 AND state IN ('packing','uploading') AND revision=$3 AND version=$4 AND NOT dry_run
                    AND approved_by IS NOT NULL AND NOT stop_requested AND upload_attempt=$2-1
                    AND EXISTS(SELECT FROM gc.game_host_status WHERE checked_at>now()-interval '90 seconds'
                        AND (process_started_at IS NULL OR (live->>'count')::int=0))
                    """);
                start.Parameters.AddWithValue(job.Id);
                start.Parameters.AddWithValue(attempt);
                start.Parameters.AddWithValue(job.Sha);
                start.Parameters.AddWithValue(job.Version);
                if(await start.ExecuteNonQueryAsync(token)!=1)
                {
                    await using var approved=db.CreateCommand("""
                        SELECT EXISTS(SELECT FROM gc.workshop_releases WHERE id=$1 AND state IN ('packing','uploading')
                          AND revision=$2 AND version=$3 AND upload_attempt=$4 AND approved_by IS NOT NULL
                          AND NOT dry_run AND NOT stop_requested)
                        """);
                    approved.Parameters.AddWithValue(job.Id);
                    approved.Parameters.AddWithValue(job.Sha);
                    approved.Parameters.AddWithValue(job.Version);
                    approved.Parameters.AddWithValue(attempt-1);
                    if(await approved.ExecuteScalarAsync(token) is true)
                        return new(WorkshopUpload.Outcome.Deferred,"Waiting for a fresh server check with no players online.");
                    return new(WorkshopUpload.Outcome.Rejected,"Upload stopped or approval changed.");
                }
                phase="starting or monitoring Workbench";
                Console.WriteLine($"{job.Mod.Key} · upload {attempt} for {target} · {logs}");
                sent=true;
                async Task<(int Code,bool Timeout)> Launch()
                {
                    try {return await services.Run(command,job.FullCycle?LobbyLimit:TimeSpan.FromMinutes(12),token);}
                    catch(Exception error) when(!token.IsCancellationRequested)
                    {
                        // A process start/monitoring error must still go through log
                        // classification and a fresh Workshop check before relaunch.
                        Console.Error.WriteLine($"Workbench stopped ({error.GetType().Name}).");
                        return (error.HResult,false);
                    }
                }
                var process=Launch();
                // Poll only while the Workbench watchdog is running. Diagnostics
                // must never release the single upload slot while it is alive.
                try
                {
                    while(!process.IsCompleted && !token.IsCancellationRequested &&
                          await Task.WhenAny(process,Task.Delay(TimeSpan.FromSeconds(45),token))!=process)
                    {
                        using var probe=CancellationTokenSource.CreateLinkedTokenSource(token);
                        probe.CancelAfter(TimeSpan.FromSeconds(8));
                        var partialLog=await WorkshopLog.Read(logs,probe.Token);
                        await WorkshopLog.Record(db,job.Id,attempt,partialLog,probe.Token,running:true,job:job);
                    }
                }
                catch(Exception e){Console.Error.WriteLine($"Upload progress unavailable ({e.GetType().Name})");}
                var exit=await process;
                phase="reading the Workbench upload log";
                var log=await WorkshopLog.Read(logs,token);
                phase="confirming the Workshop release";
                try {await WorkshopLog.Record(db,job.Id,attempt,log,token,job:job);}
                catch(Exception e) when(!token.IsCancellationRequested){Console.Error.WriteLine($"Upload log summary unavailable ({e.GetType().Name})");}
                var decision=WorkshopUpload.Classify(exit.Code,log,exit.Timeout,job);
                if(job.FullCycle && decision.Outcome==WorkshopUpload.Outcome.Retry && !decision.Detail.Contains("rate limit"))
                    throw new RestartLobby(decision.Detail);
                return decision;
            }
            var result=await WorkshopUpload.Run(job,token=>services.Read(job.Mod,token),Attempt,Report,Stopped,services.Delay,ct);
            await ReleaseQueue.Set(db,job.Id,result.State,result.Detail,CancellationToken.None,result.Live?.Version,result.Live?.Created);
        }
        catch(RestartLobby){throw;}
        catch(Exception) when(job.FullCycle && ct.IsCancellationRequested){throw;}
        catch(Exception error) when(job.FullCycle && (WorkshopUpload.Temporary(error) || error is NpgsqlException or IOException or System.Text.Json.JsonException))
        {
            throw new RestartLobby("Lobby lost its connection while "+phase+".");
        }
        catch(Exception error)
        {
            Console.Error.WriteLine(error);
            await ReleaseQueue.Set(db,job.Id,sent?"verify":"failed",$"Stopped while {phase}. "+
                (sent?"Check Workshop for the release reference before retrying.":"No upload attempted."),CancellationToken.None);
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
