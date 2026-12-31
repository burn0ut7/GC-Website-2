using System.Diagnostics;
using System.Text.RegularExpressions;

namespace GC.Worker;

// The operator's SteamCMD installation owns authentication. Only a login name is supplied.
internal sealed class SteamUpdates(string root,string user)
{
    internal const string Game="1874880", Tools="1874910";
    static readonly string[] Apps=[Game,Tools];
    public static SteamUpdates? FromEnvironment()
    {
        var root=Environment.GetEnvironmentVariable("GC_PUBLISHER_STEAM_ROOT");
        var user=Environment.GetEnvironmentVariable("GC_PUBLISHER_STEAM_USER");
        if(string.IsNullOrEmpty(root) && string.IsNullOrEmpty(user))return null;
        if(root==null || !Path.IsPathFullyQualified(root) || !File.Exists(Path.Combine(root,"steamcmd.exe"))
            || user==null || !Regex.IsMatch(user,@"\A[A-Za-z0-9_]{2,64}\z") || user.Equals("anonymous",StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Invalid SteamCMD path or Steam account name.");
        Environment.SetEnvironmentVariable("GC_PUBLISHER_STEAM_USER",null);
        return new(root,user);
    }

    internal static string PublicBuild(string info,string id)
    {
        var section=Regex.Split(info,@"(?m)(?=^AppID : )").Single(s=>s.StartsWith("AppID : "+id+",",StringComparison.Ordinal));
        var match=Regex.Match(section,"\"branches\"\\s*\\{\\s*\"public\"\\s*\\{\\s*\"buildid\"\\s*\"(\\d+)\"");
        return match.Success?match.Groups[1].Value:throw new InvalidDataException("Steam public build unavailable.");
    }

    internal bool Current(string id,string build)
    {
        var apps=Path.Combine(root,"steamapps");
        var file=Path.Combine(apps,$"appmanifest_{id}.acf");
        if(!File.Exists(file))return false;
        var fields=File.ReadAllText(file);
        string Get(string name)=>Regex.Match(fields,"(?im)^\\s*\""+name+"\"\\s*\"([^\"]*)\"").Groups[1].Value;
        var dir=id==Game?"Arma Reforger":"Arma Reforger Tools";
        var game=id==Game;
        var folder=Path.Combine(apps,"common",dir);
        return Get("appid")==id && Get("StateFlags")=="4" && Get("buildid")==build &&
            Get("installdir").Equals(dir,StringComparison.OrdinalIgnoreCase) &&
            File.Exists(Path.Combine(folder,game?@"addons\data\ArmaReforger.gproj":@"Workbench\ArmaReforgerWorkbenchSteamDiag.exe"));
    }

    async Task<string> Invoke(bool metadata,string[] args,CancellationToken ct)
    {
        var start=new ProcessStartInfo(Path.Combine(root,"steamcmd.exe")){
            WorkingDirectory=root,UseShellExecute=false,RedirectStandardOutput=metadata
        };
        start.Environment.Remove("ConnectionStrings__Gc");
        foreach(var arg in args)start.ArgumentList.Add(arg);
        ct.ThrowIfCancellationRequested();
        using var child=Process.Start(start)??throw new IOException("SteamCMD unavailable.");
        var read=metadata?child.StandardOutput.ReadToEndAsync(ct):Task.FromResult("");
        try { await child.WaitForExitAsync(ct); }
        catch(OperationCanceledException){if(!child.HasExited)child.Kill(true);throw;}
        if(child.ExitCode!=0)throw new IOException("SteamCMD failed. Check the operator console and Steam Guard.");
        return await read;
    }

    internal async Task<string> Metadata(CancellationToken ct) =>
        await Invoke(true,["+login","anonymous","+app_info_update","1","+app_info_print",Game,"+app_info_print",Tools,"+quit"],ct);

    internal string[] Pending(string metadata)=>Apps.Where(id=>!Current(id,PublicBuild(metadata,id))).ToArray();

    internal async Task<string> Ensure(Func<string,Task> progress,CancellationToken ct)
    {
        if(Process.GetProcessesByName("ArmaReforgerWorkbenchSteamDiag").Length>0 ||
           Process.GetProcessesByName("ArmaReforgerSteam").Length>0 ||
           Process.GetProcessesByName("steamcmd").Length>0)
            throw new InvalidOperationException("Close the game, Workbench and other SteamCMD sessions first.");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(60));
        await progress("Checking base game and Workbench public builds…");
        var info=await Metadata(timeout.Token);
        var builds=Apps.ToDictionary(id=>id,id=>PublicBuild(info,id));
        var missing=Pending(info);
        if(missing.Length>0)
        {
            var names=string.Join(" then ",missing.Select(id=>id==Game?"base game":"Workbench"));
            await progress($"Updating {names}. Check the server console for a Steam Guard prompt.");
            Console.WriteLine("Updating "+names+". If prompted, sign in directly in SteamCMD.");
            await Invoke(false,["+@ShutdownOnFailedCommand","1","+login",user,
                ..missing.SelectMany(id=>new[]{"+app_update",id}),"+quit"],timeout.Token);
        }
        if(Apps.Any(id=>!Current(id,builds[id])))throw new IOException("Steam installation does not match the public builds.");
        var result=$"Game {builds[Game]} · Workbench {builds[Tools]}";
        Console.WriteLine(result);
        return result;
    }
}
