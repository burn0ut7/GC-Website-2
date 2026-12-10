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
    for(int i=0;i<70;i++)Write($"BACKEND : Addon Download started 1234567890abcdef - Addon {i}\n");
    Verify("current");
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
