using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace GC.Worker;

// Follow one dedicated process. Only the public world label and display names
// leave the worker. Never store log lines, account identifiers or launch arguments.
internal sealed class ServerSample : IDisposable
{
    private LobbyStartupActivity.Tail? tail;
    internal bool Attached => tail!=null;
    private readonly Dictionary<uint,string> players = new();
    private string? mission,phase;
    private int? count;
    private static readonly Regex record = new(
        @"^\d\d:\d\d:\d\d\.\d{3}\s+(NETWORK|DEFAULT|WORLD|SCRIPT)\s+:\s+(.+)$");
    private static readonly Regex update = new(
        @"^### Updating player: PlayerId=\d+, Name=(.{1,128}), rplIdentity=0x([0-9a-fA-F]{1,8}), IdentityId=");
    private static readonly Regex total = new(@"^(?:Players connected|Total number of players): (\d+)\b");
    private static readonly Regex world = new(@"(?:^|:\s+)Entities load '\$([^:]+):.*/([^/']+)\.ent'$");

    internal void Observe(string line)
    {
        if (line.Length>2048) return;
        var entry=record.Match(line);
        if (!entry.Success) return;
        var text=entry.Groups[2].Value;
        switch (entry.Groups[1].Value)
        {
            case "WORLD" when world.Match(text) is { Success:true } match:
                var label=match.Groups[2].Value.Replace('_',' ');
                mission=match.Groups[1].Value switch {
                    "GrayPropHunt"=>"Prop Hunt · "+Regex.Replace(label,"^PH ",""),
                    "TTT"=>"Trouble in Terrorist Town · "+Regex.Replace(label,"^TTT ",""),
                    _=>label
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
            if (file!=null) tail=new(file.FullName);
        }
        if (tail?.ReadLines(Observe)!=true) return default;
        return (mission,phase,count,count==players.Count ? players.Values.ToArray() : null);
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
