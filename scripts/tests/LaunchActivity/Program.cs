using System.Text;
using System.Text.Json;
using GC.Worker;

const string check="Checking for Arma Reforger Server updates with SteamCMD.";
const string current="Arma Reforger Server is up to date.";
var folder=Directory.CreateTempSubdirectory("gc-steam-");
var log=Path.Combine(folder.FullName,"launcher.log");
try
{
    using var reader=new LobbyStartupActivity(folder.FullName,"Missions/Til/TrenchAssault.conf");
    void Write(string line)=>File.AppendAllText(log,line,Encoding.UTF8);
    void Verify(string state,int? percent=null)
    {
        var json=reader.Read() ?? throw new Exception("Expected change to "+state);
        if(json.Contains("private") || json.Contains("Steam API"))throw new Exception("Raw launcher output exposed");
        var progress=JsonSerializer.Deserialize<JsonElement>(json).GetProperty("serverUpdate");
        if(progress.GetProperty("state").GetString()!=state || progress.GetProperty("percent").Deserialize<int?>()!=percent)
            throw new Exception(json);
        reader.Published(json);
        if(reader.Read()!=null)throw new Exception("Repeated identical progress");
        Console.WriteLine(json);
    }
    Write("Launcher transcript: C:\\private\\launcher.log\r\n"+check+"\r\nLoading Steam API...OK\n");
    Verify("checking");
    Write("[  0%] Checking for available updates...\n[----] Verifying installation...\nSuccess! App '123' already up to date.\n");
    if(reader.Read()!=null)throw new Exception("Unrelated client progress changed server status");
    Write("Success! App '1874900' already up to date.\r\n[----] Verifying installation...\n"+current+"\n");
    Verify("current");
    JsonElement Step(string lines,string expected)
    {
        Write(lines+"\n");
        var json=reader.Read() ?? throw new Exception("Missing "+expected);
        var startup=JsonSerializer.Deserialize<JsonElement>(json).GetProperty("startup");
        if(startup.GetProperty("phase").GetString()!=expected)throw new Exception(json);
        reader.Published(json);
        return startup.GetProperty("mods");
    }
    Step("BACKEND : Server config loaded.","CheckingMods");
    Step("BACKEND : Addon Download started 629EDC37CDE3AD35 - Belleau Wood","Downloading");
    var mods=Step("BACKEND : Belleau Wood: [====================] 97% 1185/1210 MB","Downloading");
    if(mods.GetArrayLength()!=1 || mods[0].GetProperty("percent").GetInt32()!=97)throw new Exception("Mod progress");
    Write("BACKEND : Download speed 5273.66 KB/s\n");
    var snapshot=JsonSerializer.Deserialize<JsonElement>(reader.Read()!).GetProperty("startup");
    if(snapshot.GetProperty("downloadSpeed").GetString()!="5273.66 KB/s" ||
        mods[0].GetProperty("receivedMB").GetInt32()!=1185 || mods[0].GetProperty("totalMB").GetInt32()!=1210)
        throw new Exception("Download measurements");
    mods=Step("BACKEND : Addon Download started 1234567890abcdef - Next mod\nBACKEND : Belleau Wood: [==] 99%","Downloading");
    if(mods[0].GetProperty("name").GetString()!="Belleau Wood" || reader.Read()!=null)
        throw new Exception("Unstable progress");
    Write("BACKEND (E): Addon download failed 1234567890abcdef private credentials\n");
    var problem=reader.Read()!;
    if(!problem.Contains("1234567890ABCDEF") || problem.Contains("private") || reader.Failure!=null)
        throw new Exception("Optional download warning missing, fatal, or unsafe");
    reader.Published(problem);
    for(int i=0;i<515;i++)Write($"BACKEND : Addon Download started 1234567890abcdef - Addon {i}\n");
    if(Step("BACKEND : Required addons are ready to use.","ModsReady").GetArrayLength()!=512)
        throw new Exception("Unbounded mod history");
    Step("WORLD : Entities load 'worlds/Test.ent'","LoadingWorld");
    Step("PROFILING : Entities load took: 1334.023100 ms\nBACKEND : Server config loaded.","WorldLoaded");
    Step("DEFAULT : Entered online game state.","Online");
    Write(check+"\n Update state (0x61) downloading, progress: 48.");
    Verify("checking");
    Write("52 (4852 / 10000)\r");
    Verify("updating",48);
    Write(" Update state (0x81) verifying update, progress: 100.00 (10000 / 10000)\n");
    Verify("verifying",100);
    Write("Success! App '1874900' fully installed.\n"+current+"\n");
    Verify("updated");
    Write(check+"\nSteamCMD server update failed (exit code 8).\n");
    Verify("failed");
    if(reader.Failure is null)throw new Exception("Expected failure");
}
finally {File.Delete(log);folder.Delete();}

// Optional local replay. Only print the parsed milestones, never raw engine lines.
foreach(var path in args)
{
    var replay=Directory.CreateTempSubdirectory("gc-replay-");
    var transcript=Path.Combine(replay.FullName,"launcher.log");
    try
    {
        var scenario=File.ReadLines(path).Where(line=>line.Contains("GC | Launch | acknowledged id="))
            .Select(line=>line.Split(" scenario=")[1].Split(" addons=")[0]).First();
        using var reader=new LobbyStartupActivity(replay.FullName,scenario);
        foreach(var line in File.ReadLines(path))
        {
            File.AppendAllText(transcript,line+"\n");
            if(reader.Read() is not {} json)continue;
            reader.Published(json);
            Console.WriteLine(json);
            if(json.Contains("Acknowledged"))break;
        }
    }
    finally {File.Delete(transcript);replay.Delete();}
}
