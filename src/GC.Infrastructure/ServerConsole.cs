using System.Text;
using System.Text.RegularExpressions;

namespace GC.Infrastructure;

// The downloadable ZIP is byte-for-byte source material. Only a bounded preview
// and explicit reason fields are interpreted. Never persist a raw console line.
internal sealed class ServerConsole(DateTime opened)
{
    internal sealed record Departure(int Line,DateTime At,string? Player,int? Group,int? Code,int? NetworkLine=null);
    internal List<Departure> Departures {get;}=[];
    private readonly Dictionary<uint,string> players=[];
    private readonly Dictionary<uint,int> lastEvent=[];
    private readonly EngineLogClock clock=new(opened);
    internal int Lines {get;private set;}
    internal int Warnings {get;private set;}
    internal int Errors {get;private set;}
    private const RegexOptions Flags=RegexOptions.IgnoreCase|RegexOptions.CultureInvariant|RegexOptions.NonBacktracking;
    private static readonly Regex updated=new(
        @"^\S+\s+NETWORK\s+:\s+### Updating player: PlayerId=\d+, Name=(.{1,128}), rplIdentity=0x([0-9a-f]{1,8}), IdentityId=",Flags);
    // Reforger 1.9 logs "Server event Disconnected (identity=..., group=..., reason=...)".
    // Older builds close the parenthesis after the identity. Ignore the earlier
    // transport-level "Server L2 recv Disconnect" and all client-side events.
    private static readonly Regex disconnected=new(
        @"^\S+\s+RPL\s+:\s+Server(?:Impl)? event:?\s+disconnected\s+\(identity=0x([0-9a-f]{1,8})\)?,\s*group=(-?\d+),\s*reason=(-?\d+)(?:\)|\s|$)",Flags);
    private static readonly Regex network=new(@"^\S+\s+NETWORK\s+:\s+Player disconnected: connectionID=(\d+)",Flags);
    private static readonly Regex error=new(@"\([EF]\)\s*:|\b(?:fatal|exception|errors?|failed|failure|crash(?:ed)?|assertion failed)\b",Flags);
    private static readonly Regex warning=new(@"\(W\)\s*:|\bwarn(?:ing)?\b",Flags);
    private static readonly Regex routine=new(
        @"^\S+\s+\w+\s+:\s+(?:FPS:\s*[\d.]+,\s*frame time|### Updating player:|(?:Total number of players|Players connected):|(?:Loading|Opening) (?:resource|package)\b|Resource successfully loaded\b)",Flags);
    private static readonly Regex sensitive=new(
        @"CLI Params:|command line:|password|passwd|secret|access[_ -]?key|api[_ -]?key|token|authorization|cookie|bearer\s|/api/webhooks/|private key|connectionstring|rcon\s*[=:]",Flags);
    private static readonly Regex identifier=new(
        @"\b(?:IdentityId|SteamId|BohemiaId|BackendUid)\s*[:=]\s*\S+|\b(?:\d{1,3}\.){3}\d{1,3}\b(?::\d+)?|\b[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}\b",Flags);

    internal static string Severity(string line)
    {
        if(error.IsMatch(line))return "error";
        if(warning.IsMatch(line))return "warning";
        if(line.Contains("disconnected",StringComparison.OrdinalIgnoreCase) &&
            (disconnected.IsMatch(line) || network.IsMatch(line)))return "disconnect";
        if(string.IsNullOrWhiteSpace(line) || routine.IsMatch(line))return "routine";
        return "info";
    }

    internal static string Preview(string line)
    {
        if(sensitive.IsMatch(line))return "[Sensitive line hidden]";
        return identifier.Replace(line,"[redacted]");
    }

    internal bool Observe(int number,string line)
    {
        Lines=number;
        var time=clock.Observe(line);
        switch(Severity(line))
        {
            case "warning": Warnings++;break;
            case "error": Errors++;break;
        }
        if(time is not DateTime at)return true;
        if(line.Contains("### Updating player:",StringComparison.Ordinal) && updated.Match(line) is {Success:true} player)
        {
            var id=Convert.ToUInt32(player.Groups[2].Value,16);
            if(players.Count<2048)players[id]=player.Groups[1].Value.Trim();
            lastEvent.Remove(id);
        }
        else if(line.Contains("disconnected",StringComparison.OrdinalIgnoreCase))
        {
            if(disconnected.Match(line) is {Success:true} drop &&
                int.TryParse(drop.Groups[2].Value,out var group) && int.TryParse(drop.Groups[3].Value,out var reason))
                Leave(Convert.ToUInt32(drop.Groups[1].Value,16),number,at,group,reason);
            else if(network.Match(line) is {Success:true} lost && uint.TryParse(lost.Groups[1].Value,out var connection))
                Leave(connection,number,at,null,null);
        }
        return true;
    }

    // RPL and NETWORK both announce a departure, usually milliseconds apart.
    // Keep the coded event in either order. Do not merge a fresh connection.
    private void Leave(uint id,int line,DateTime at,int? group,int? code)
    {
        players.Remove(id,out var name);
        if(lastEvent.TryGetValue(id,out var index))
        {
            var previous=Departures[index];
            if(previous.Group.HasValue!=group.HasValue && (at-previous.At).Duration()<=TimeSpan.FromSeconds(3))
            {
                Departures[index]=group.HasValue
                    ? new(line,at,name??previous.Player,group,code,previous.Line)
                    : previous with { NetworkLine=line };
                lastEvent.Remove(id);
                return;
            }
        }
        lastEvent[id]=Departures.Count;
        Departures.Add(new(line,at,name,group,code));
    }

    // Decode just the first 8 KiB of an oversized line. The ZIP always receives
    // the entire input, including invalid UTF-8, CRLF, BOM and a missing final LF.
    internal static async Task Read(Stream input,Stream? copy,Func<int,string,bool> visit,CancellationToken ct)
    {
        var buffer=new byte[65536];
        var prefix=new byte[8192];
        int line=0,length=0;
        bool clipped=false;
        bool Emit()
        {
            var text=Encoding.UTF8.GetString(prefix,0,length).TrimEnd('\r').Replace('\0','\uFFFD');
            if(line==0)text=text.TrimStart('\uFEFF');
            if(clipped)text+=" …";
            length=0;clipped=false;
            return visit(++line,text);
        }
        int read;
        while((read=await input.ReadAsync(buffer,ct))>0)
        {
            ct.ThrowIfCancellationRequested();
            if(copy!=null)await copy.WriteAsync(buffer.AsMemory(0,read),ct);
            int offset=0;
            while(offset<read)
            {
                var end=Array.IndexOf(buffer,(byte)'\n',offset,read-offset);
                var size=(end==-1?read:end)-offset;
                var take=Math.Min(size,prefix.Length-length);
                Buffer.BlockCopy(buffer,offset,prefix,length,take);
                length+=take;
                clipped|=take<size;
                if(end==-1)break;
                if(!Emit())return;
                offset=end+1;
            }
        }
        if(length!=0)Emit();
    }
}
