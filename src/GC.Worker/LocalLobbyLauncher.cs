using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using GC.Infrastructure;
using Npgsql;

namespace GC.Worker;

public sealed class LocalLobbyLauncher(NpgsqlDataSource db, ILogger<LocalLobbyLauncher> log) : BackgroundService
{
    internal const string Batch = @"C:\ArmAServers\scripts\reforger\Start-GCMission.bat";
    internal const string DefaultCaptureProfile = @"C:\Users\Administrator\Documents\My Games\ArmaReforger\profile";
    private static readonly Guid Server = MissionLaunchQueue.LocalLobby;
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(12);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (LobbyLauncherInstall.IsGameHost)
        {
            try { await EnsureLauncher(Batch,ct); }
            catch (InvalidDataException ex) { log.LogWarning(ex,"GC Lobby launcher setup will retry on the next mission request"); }
        }
        while(!ct.IsCancellationRequested)
        {
            try { await Poll(ct); }
            catch(Exception ex) when(!ct.IsCancellationRequested) { log.LogError(ex,"Local GC Lobby launch worker failed"); }
            await Task.Delay(TimeSpan.FromSeconds(3),ct);
        }
    }

    private async Task EnsureLauncher(string batch,CancellationToken ct)
    {
        if (await LobbyLauncherInstall.Ensure(batch,ct))
            log.LogInformation("Installed GC Lobby launcher {Revision} at {Batch}",LobbyLauncherInstall.Revision,batch);
    }

    private async Task Poll(CancellationToken ct)
    {
        await using var connection=await db.OpenConnectionAsync(ct);
        await using var next=new NpgsqlCommand("SELECT claim_id,claimed_at FROM gc.mission_launch_requests WHERE server_id=$1 AND status IN ('running','queued') ORDER BY claimed_at NULLS LAST LIMIT 1",connection);
        next.Parameters.AddWithValue(Server);
        Guid? existing;
        DateTime started;
        await using(var reader=await next.ExecuteReaderAsync(ct))
        {
            if(!await reader.ReadAsync(ct))return;
            existing=reader.IsDBNull(0)?null:reader.GetGuid(0);
            started=reader.IsDBNull(1)?DateTime.UtcNow:reader.GetDateTime(1);
        }
        // Concurrent worker instances may observe the same request. Only one supervises its file handoff.
        await using var gate=new NpgsqlCommand("SELECT pg_try_advisory_lock(hashtextextended('gc-local-lobby-launch',0))",connection);
        if(await gate.ExecuteScalarAsync(ct) is not true)return;
        try
        {
            var job=await MissionLaunchQueue.Take(db,Server,new(existing??Guid.NewGuid()),ct);
            if(job is null || job.Status!="running")return;
            var result=await Launch(job,existing.HasValue,started,Batch,ct);
            await MissionLaunchQueue.Finish(db,Server,job.RequestId,result,ct);
        }
        finally
        {
            await using var unlock=new NpgsqlCommand("SELECT pg_advisory_unlock(hashtextextended('gc-local-lobby-launch',0))",connection);
            await unlock.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    private static bool IsDesktopSession()
    {
        using var worker = Process.GetCurrentProcess();
        return Environment.UserInteractive && worker.SessionId != 0;
    }

    private static void StartDesktopTask(Guid requestId)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        try
        {
            dynamic scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
            scheduler.Connect();
            dynamic task = scheduler.GetFolder(@"\").GetTask("GC Website Desktop Mission");
            task.Run(requestId.ToString("N"));
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or FileNotFoundException)
        {
            throw new InvalidDataException("Windows could not start the desktop mission task. Verify the task is installed and the website worker account is signed in on the game host.", ex);
        }
    }

    private async Task<MissionLaunchQueue.Completion> Launch(MissionLaunchQueue.Assignment job,bool recovering,DateTime started,string batch,CancellationToken ct)
    {
        var directory=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"GC Website","mission-launch",job.RequestId.ToString("N"));
        string FileInRun(string name)=>Path.Combine(directory,name);
        var scenario=job.Manifest.GetProperty("scenario").GetString()!;
        using var activity = new LobbyStartupActivity(directory, scenario);
        var nextActivityRead = DateTime.MinValue;
        string hash="";
        Process? launcher=null;
        try
        {
            var native = !job.Manifest.GetProperty("source").GetProperty("repository").GetString()!.Equals("Global-Conflicts-ArmA/gc-reforger-missions",StringComparison.OrdinalIgnoreCase);
            if(!recovering)
            {
                if(!LobbyLauncherInstall.IsGameHost)
                    throw new InvalidDataException("The worker could not find the GC Lobby scripts directory or the Reforger server installation on this host.");
                await EnsureLauncher(batch,ct);
                Directory.CreateDirectory(directory);
                await LobbyLauncherInstall.PrepareConsoleBatch(batch,directory,ct,native);
                var parameters=new { Mission=scenario,WorkerDirectory=directory };
                var assignment=new Dictionary<string,object> {["scenario"]=scenario};
                if (native)
                {
                    if(job.Manifest.GetProperty("source").GetProperty("repository").GetString()=="local/manual" &&
                        job.Manifest.GetProperty("metadata").TryGetProperty("profile",out var profile) && profile.ValueKind==JsonValueKind.Object)
                        assignment["profile"]=profile;
                    assignment["requiredAddonIds"] = job.Manifest.GetProperty("requiredAddonIds");
                    if (job.Manifest.GetProperty("metadata").TryGetProperty("world", out var world))
                        assignment["world"] = world;
                }
                var mods = job.Manifest.TryGetProperty("modSelection",out var selection) && selection.ValueKind==JsonValueKind.Object
                    ? selection.Deserialize<System.Text.Json.Nodes.JsonObject>()!
                    : new System.Text.Json.Nodes.JsonObject { ["standard"] = !native };
                // Older queue entries and default launches also use Workshop latest.
                mods["versions"] ??= new System.Text.Json.Nodes.JsonObject();
                assignment["modSelection"] = mods;
                if(job.Manifest.TryGetProperty("briefingLaunchId",out var binding))
                {
                    if(binding.GetGuid()!=job.RequestId) throw new InvalidDataException("Invalid event briefing launch binding.");
                    assignment["briefingLaunchId"]=job.RequestId.ToString();
                }
                await File.WriteAllTextAsync(FileInRun("parameters.json"),JsonSerializer.Serialize(parameters),ct);
                await File.WriteAllTextAsync(FileInRun("assignment.json"),JsonSerializer.Serialize(assignment),ct);
                if (IsDesktopSession())
                {
                    var shell=Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe");
                    var info=new ProcessStartInfo(shell){WorkingDirectory=directory,UseShellExecute=false,CreateNoWindow=true};
                    foreach(var arg in new[]{"-NoProfile","-NonInteractive","-ExecutionPolicy","Bypass","-File",
                        Path.Combine(AppContext.BaseDirectory,"Start-DesktopMission.ps1"),"-RequestId",job.RequestId.ToString("N")})
                        info.ArgumentList.Add(arg);
                    info.Environment.Clear();
                    foreach(var key in new[]{"SystemRoot","WINDIR","PATH","PATHEXT","COMSPEC","TEMP","TMP","USERPROFILE","LOCALAPPDATA",
                        "APPDATA","USERNAME","USERDOMAIN","HOMEDRIVE","HOMEPATH","ProgramData","ProgramFiles","ProgramFiles(x86)","SystemDrive"})
                        if(Environment.GetEnvironmentVariable(key) is {} value)info.Environment[key]=value;
                    launcher=Process.Start(info)??throw new InvalidDataException("Windows could not open the GC Lobby launcher.");
                }
                else
                {
                    StartDesktopTask(job.RequestId);
                }
            }
            else if(!Directory.Exists(directory))
                throw new InvalidDataException("Launch was interrupted before handoff. Submit a new launch.");

            async Task WaitFor(string file)
            {
                while(true)
                {
                    bool received = File.Exists(FileInRun(file));
                    bool desktopExited = File.Exists(FileInRun("desktop-exited"));
                    bool exited = desktopExited || launcher?.HasExited == true;
                    if (received || exited || DateTime.UtcNow >= nextActivityRead)
                    {
                        nextActivityRead = DateTime.UtcNow.AddSeconds(2);
                        if (activity.Read() is { } snapshot)
                        {
                            try
                            {
                                await using var update = db.CreateCommand("""
                                    UPDATE gc.mission_launch_requests
                                    SET outcome = coalesce(outcome,'{}'::jsonb) || jsonb_build_object('progress',
                                        coalesce(outcome->'progress','{}'::jsonb) || $4::jsonb)
                                    WHERE server_id=$1 AND request_id=$2 AND claim_id=$3 AND status='running'
                                    """);
                                update.Parameters.AddWithValue(Server);
                                update.Parameters.AddWithValue(job.RequestId);
                                update.Parameters.AddWithValue(job.ClaimId);
                                update.Parameters.AddWithValue(snapshot);
                                await update.ExecuteNonQueryAsync(ct);
                                activity.Published(snapshot);
                            }
                            catch (NpgsqlException ex) { log.LogDebug(ex, "Could not report GC Lobby startup activity"); }
                        }
                    }
                    if (activity.Failure is { } reason) throw new InvalidDataException(reason);
                    if (received) return;
                    if(exited && activity.ModIssue is {} issue)throw new InvalidDataException(issue);
                    if(exited && activity.LastDownload is {} download)throw new InvalidDataException("Startup stopped during a Workshop download. Last active mod: "+download+". Check the host log or retry without that mod.");
                    if(desktopExited)throw new InvalidDataException("The desktop mission launcher exited before confirming startup. Check the launcher transcript on the game host.");
                    if (!recovering && !File.Exists(FileInRun("desktop-started")) &&
                        DateTime.UtcNow - started > TimeSpan.FromSeconds(30))
                        throw new InvalidDataException("The mission console did not open. Sign in to the game host with the website worker account and retry.");
                    if(exited)throw new InvalidDataException($"Desktop mission launcher exited before confirming startup (exit code {launcher!.ExitCode}). Check the console and verify the host has the current GC Lobby launcher.");
                    if(DateTime.UtcNow-started>Deadline)throw new InvalidDataException("Start-GCMission.bat timed out waiting for mission startup.");
                    await Task.Delay(500,ct);
                }
            }
            await WaitFor("plan.json");
            hash=Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(FileInRun("plan.json"),ct)));
            await MissionLaunchQueue.Report(db,Server,job.RequestId,new(job.ClaimId,"planReady"),ct);
            await ReleaseMissionStart(directory,ct);
            await MissionLaunchQueue.Report(db,Server,job.RequestId,new(job.ClaimId,"startupRequested"),ct);
            await WaitFor("ready.json");
            using var receipt=JsonDocument.Parse(await File.ReadAllBytesAsync(FileInRun("ready.json"),ct));
            if(!scenario.Equals(receipt.RootElement.GetProperty("scenario").GetString(),StringComparison.OrdinalIgnoreCase) ||
               !receipt.RootElement.GetProperty("processId").TryGetInt32(out int pid) || pid<=0)
                throw new InvalidDataException("GC Lobby returned a mismatched mission startup receipt.");
            var summary="GC Lobby confirmed mission startup.";
            if(activity.ModIssue is {} warning)summary+=" "+warning;
            foreach(var (key,label) in new[]{("skipped","Optional mods unavailable"),("forced","Loaded as dependencies")})
                if(receipt.RootElement.TryGetProperty(key,out var ids) && ids.GetArrayLength()>0)
                    summary+=" "+label+": "+string.Join(", ",ids.Deserialize<string[]>()!)+".";
            return new(job.ClaimId,"completed",summary[..Math.Min(summary.Length,2048)],hash,pid);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception or JsonException or KeyNotFoundException)
        {
            log.LogWarning(ex,"GC Lobby launch {RequestId} failed",job.RequestId);
            if(Directory.Exists(directory))await File.WriteAllTextAsync(FileInRun("stop"),"",ct);
            return new(job.ClaimId,"failed",ex is InvalidDataException ? ex.Message : "The worker could not complete the local batch handoff. Check the host worker log.",hash,null);
        }
        finally { launcher?.Dispose(); }
    }

    internal static async Task ReleaseMissionStart(string directory, CancellationToken ct)
    {
        var start = Path.Combine(directory, "start");
        // A recovering worker may be supervising the newly started mission already.
        if (File.Exists(start)) return;
        if (File.Exists(Path.Combine(directory, "stop")) ||
            DateTime.UtcNow - File.GetLastWriteTimeUtc(Path.Combine(directory, "plan.json")) >= TimeSpan.FromSeconds(120))
            throw new InvalidDataException("The mission launch handoff expired. Submit a new launch.");

        ct.ThrowIfCancellationRequested();
        var servers = Process.GetProcessesByName("ArmaReforgerServer");
        try
        {
            foreach (var server in servers)
            {
                try
                {
                    server.Kill();
                    await server.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(15), ct);
                }
                catch (InvalidOperationException) when (server.HasExited) { }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or TimeoutException)
                {
                    throw new InvalidDataException($"Could not stop Reforger dedicated server PID {server.Id}: {ex.Message}", ex);
                }
            }
        }
        finally
        {
            foreach (var server in servers) server.Dispose();
        }
        await File.WriteAllTextAsync(start, "", ct);
    }
}
