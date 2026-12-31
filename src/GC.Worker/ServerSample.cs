using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GC.Worker;

// Follow one dedicated process. Never store log lines, account identifiers or launch arguments.
internal sealed class ServerSample : IDisposable
{
    private LobbyStartupActivity.Tail? tail;
    internal bool Attached => tail!=null;
    internal bool CaughtUp { get; private set; }
    private bool? logStats;
    internal EnginePerformance? Performance { get; private set; }
    // This is also the complete allowlist for the release diagnostic. Configuration,
    // command lines, log fragments and file names are never included.
    internal string Sampling(bool identified,bool resources) => JsonSerializer.Serialize(new {
        identified,resources,attached=Attached,caughtUp=CaughtUp,logStats,
        candidates=Performance?.Candidates,parsed=Performance?.Parsed,invalidTime=Performance?.InvalidTime
    });
    private readonly Dictionary<uint,string> players = new();
    private string? mission,phase;
    private int? count;
    internal int? Capacity { get; private set; }
    internal int? QueryPort { get; private set; }
    private string? scenario;
    internal string Source => mission!=null ? "world" : scenario!=null ? "scenario" : "none";
    internal bool ConfigFound { get; private set; }
    private string? workingDirectory;
    private static readonly Regex launch = new(@"(?:^|\s)-(config|server)\s+(.+?)(?=\s+-[a-zA-Z]|$)",RegexOptions.IgnoreCase);

    private static string Label(string resource)
    {
        var title=Path.GetFileNameWithoutExtension(resource.Replace('\\','/')).Replace('_',' ').Trim();
        title=Regex.Replace(title,@"^(?:Gray)?Prop\s*Hunt\b|^PH\b","Prop Hunt",RegexOptions.IgnoreCase);
        title=Regex.Replace(title,@"^TTT\b","Trouble in Terrorist Town",RegexOptions.IgnoreCase);
        return Regex.Replace(title,@"(?<=[a-z])(?=[A-Z])"," ");
    }

    // Read only the scenario and public limits from the configuration named
    // by this process. Do not substitute the modpack template from another run.
    private void Launch(string text)
    {
        if (text.StartsWith("FileSystem: Current working directory: '"))
            workingDirectory=text.Split('\'')[1];
        if (!text.StartsWith("CLI Params: ")) return;
        logStats=Regex.IsMatch(text,@"(?:^|\s)-logStats(?:\s+|=)""?[1-9]\d*""?(?:\s|$)",RegexOptions.IgnoreCase);
        foreach (Match arg in launch.Matches(text))
        {
            var value=arg.Groups[2].Value.Trim().Trim('"');
            if (arg.Groups[1].Value.Equals("server",StringComparison.OrdinalIgnoreCase))
            {
                if (value.EndsWith(".ent",StringComparison.OrdinalIgnoreCase)) scenario=Label(value);
                continue;
            }
            try
            {
                if (!value.EndsWith(".json",StringComparison.OrdinalIgnoreCase)) continue;
                if (!Path.IsPathFullyQualified(value) && workingDirectory!=null)
                    value=Path.Combine(workingDirectory,value);
                if (!Regex.IsMatch(value,@"^[a-zA-Z]:[\\/]")) continue;
                var file=new FileInfo(value);
                if (!file.Exists || file.Length>2*1024*1024) continue;
                using var stream=file.OpenRead();
                using var json=JsonDocument.Parse(stream);
                ConfigFound=true;
                var root=json.RootElement;
                if (root.TryGetProperty("a2s",out var query) && query.TryGetProperty("port",out var port)
                    && port.TryGetInt32(out var number) && number is >0 and <=65535) QueryPort=number;
                if (!root.TryGetProperty("game",out var game)) continue;
                if (game.TryGetProperty("maxPlayers",out var size) && size.TryGetInt32(out var max) && max>0) Capacity=max;
                if (game.TryGetProperty("scenarioId",out var id) && id.GetString() is { } resource &&
                    resource.EndsWith(".conf",StringComparison.OrdinalIgnoreCase)) scenario=Label(resource);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException) { }
        }
    }
    private static readonly Regex record = new(
        @"^\d\d:\d\d:\d\d\.\d{3}\s+(NETWORK|DEFAULT|WORLD|SCRIPT|ENGINE)\s+:\s+(.+)$");
    private static readonly Regex update = new(
        @"^### Updating player: PlayerId=\d+, Name=(.{1,128}), rplIdentity=0x([0-9a-fA-F]{1,8}), IdentityId=");
    private static readonly Regex total = new(@"^(?:Players connected|Total number of players): (\d+)\b");
    private static readonly Regex world = new(@"(?:Entities load |for mission )['""]?(?:\$([^:]+):)?(?:[^'""]*/)?([^/'""]+)\.ent\b",RegexOptions.IgnoreCase);

    internal void Observe(string line)
    {
        if (line.Length>8192) return;
        Performance?.Observe(line);
        var entry=record.Match(line);
        if (!entry.Success) return;
        var text=entry.Groups[2].Value;
        switch (entry.Groups[1].Value)
        {
            case "ENGINE": Launch(text); break;
            case "WORLD" or "DEFAULT" when world.Match(text) is { Success:true } match:
                var label=match.Groups[2].Value.Replace('_',' ');
                mission=match.Groups[1].Value switch {
                    "GrayPropHunt"=>"Prop Hunt · "+Regex.Replace(label,"^PH ",""),
                    "TTT"=>"Trouble in Terrorist Town · "+Regex.Replace(label,"^TTT ",""),
                    _=>Label(label+".ent")
                };
                phase="LOADING";
                count=null;
                players.Clear();
                break;
            case "DEFAULT" when text=="Entered online game state.":
                count ??= 0;
                if (phase=="LOADING") phase=null;
                break;
            case "SCRIPT" when text.StartsWith("SCR_BaseGameMode::OnGameStateChanged = "):
                phase=text.Split(' ')[^1];
                count ??= 0;
                break;
            case "NETWORK":
                if (update.Match(text) is { Success:true } player && players.Count<1024)
                    players[Convert.ToUInt32(player.Groups[2].Value,16)]=player.Groups[1].Value;
                else if (text.StartsWith("Player disconnected: connectionID=") && uint.TryParse(text.Split('=')[^1],out var id))
                    players.Remove(id);
                else if (total.Match(text) is { Success:true } size && int.TryParse(size.Groups[1].Value,out var n))
                {
                    count=n;
                    if (n==0) players.Clear();
                }
                break;
        }
    }

    internal (string? Mission,string? Phase,int? Count,string[]? Names) Read(string logs,DateTime start)
    {
        if (tail==null && Directory.Exists(logs))
        {
            var file=new DirectoryInfo(logs).EnumerateDirectories("logs_*")
                .Select(d=>new FileInfo(Path.Combine(d.FullName,"console.log")))
                .Where(f=>f.Exists && f.CreationTimeUtc>=start.AddSeconds(-1) && f.CreationTimeUtc<start.AddMinutes(1))
                .OrderBy(f=>Math.Abs((f.CreationTimeUtc-start).TotalSeconds)).FirstOrDefault();
            if (file!=null)
            {
                Performance=new(start);
                tail=new(file.FullName);
            }
        }
        if (tail==null) return default;
        // Catch up after a website update without waiting ten seconds between
        // each 512 KiB block of a long-running game. Bound CPU and pending writes.
        var timer=Stopwatch.StartNew();
        CaughtUp=false;
        for(int pass=0;pass<16;pass++)
        {
            if(tail.ReadLines(Observe)){CaughtUp=true;break;}
            if(timer.ElapsedMilliseconds>=150 || Performance!.Pending.Count>=2048)break;
        }
        if(!CaughtUp)return default;
        return (mission ?? scenario,phase,count,count==players.Count ? players.Values.ToArray() : null);
    }

    public void Dispose() => tail?.Dispose();

    // A2S_INFO works independently of game mode and the capture profile.
    internal static async Task<(string? Map,int? Count,int? Capacity)> Query(int port,CancellationToken ct)
    {
        if (port is <1 or >65535) return default;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var socket=new UdpClient();
            socket.Connect(IPAddress.Loopback,port);
            byte[] request=[255,255,255,255,0x54,.."Source Engine Query\0"u8];
            await socket.SendAsync(request,timeout.Token);
            var data=(await socket.ReceiveAsync(timeout.Token)).Buffer;
            if (data is [255,255,255,255,0x41,_,_,_,_])
            {
                await socket.SendAsync((byte[])[..request,..data[5..]],timeout.Token);
                data=(await socket.ReceiveAsync(timeout.Token)).Buffer;
            }
            return Parse(data);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return default; }
        catch (SocketException) { return default; }
    }

    internal static (string? Map,int? Count,int? Capacity) Parse(byte[] data)
    {
        if (data is not [255,255,255,255,0x49,_,..]) return default;
        int offset=6;
        string? map=null;
        for (int i=0;i<4;i++)
        {
            int end=Array.IndexOf(data,(byte)0,offset);
            if (end<0) return default;
            if (i==1 && end-offset is >0 and <=256) map=Encoding.UTF8.GetString(data,offset,end-offset);
            offset=end+1;
        }
        if (offset+4>data.Length || data[offset+3]==0) return default;
        return (map,data[offset+2],data[offset+3]);
    }
}
