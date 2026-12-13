using System.Text;
using System.Security.Cryptography;
using Discord.WebSocket;

namespace GC.Web;

// Construct only for outbound lines containing '@'. Zero marks a name shared
// by different accounts, even when one person's nickname is another's username.
internal sealed class GameChatMentions
{
    readonly Dictionary<string,ulong> names=new(StringComparer.OrdinalIgnoreCase);

    internal static GameChatMentions? FromGuild(SocketGuild guild)
    {
        if (guild.Id!=GameChat.Guild || !guild.HasAllMembers) return null;
        var members=guild.Users.ToArray();
        if (members.Length!=guild.MemberCount) return null;
        var directory=new GameChatMentions();
        foreach (var member in members)
        {
            if (member.IsBot) continue;
            directory.Add(member.Id,member.Username);
            directory.Add(member.Id,member.Nickname);
            directory.Add(member.Id,member.GlobalName);
        }
        return directory;
    }

    internal void Add(ulong id,string? alias)
    {
        if (string.IsNullOrWhiteSpace(alias) || alias.Length>64 || alias.Contains('@')) return;
        var key=GameChat.Clean(alias,64);
        if (key.Length==0 || key.All(char.IsAsciiDigit) || key.StartsWith('&') || key.StartsWith('!')) return;
        if (!names.TryAdd(key,id) && names[key]!=id) names[key]=0;
    }

    // Operator-only dry run. Keep both the requested name and member IDs out of deployment logs.
    internal string Check(string hash)
    {
        foreach (var (alias,id) in names)
        {
            if (Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(alias.ToLowerInvariant())))!=hash) continue;
            if (id==0) return "ambiguous";
            return Render("@"+alias,this).Users is [var target] && target==id.ToString() ? "unique" : "blocked";
        }
        return "unknown";
    }

    static bool Boundary(string text,int end)
    {
        if (end==text.Length) return true;
        var c=text[end];
        if (c=='.') return end+1==text.Length || char.IsWhiteSpace(text[end+1]);
        return char.IsWhiteSpace(c) || ",!?:;)]}".Contains(c);
    }

    internal static (string Text,string[]? Users) Render(string text,GameChatMentions? directory)
    {
        static string Plain(string value)=>Discord.Format.Sanitize(value).Replace("@","@\u200b");
        if (directory==null || !text.Contains('@')) return (Plain(text),null);
        var output=new StringBuilder();
        var ids=new HashSet<string>();
        int copied=0;
        for (int at=0;at<text.Length;at++)
        {
            if (text[at]!='@' || (at>0 && text[at-1]!=' ' && !"([{,:;".Contains(text[at-1]))) continue;
            int start=at+1;
            if (start<text.Length && text[start]==' ') start++;
            if (start==text.Length || text[start] is '&' or '!' or '@') continue;
            // Longest exact name wins. An ambiguous long name cannot fall back
            // to a shorter match. Never interpret a raw Discord mention as input.
            int match=0;
            ulong target=0;
            for (int end=start+1;end<=Math.Min(text.Length,start+64);end++)
            {
                if (text[end-1]=='@') break;
                if (!Boundary(text,end)) continue;
                var candidate=text[start..end];
                if (candidate.Equals("everyone",StringComparison.OrdinalIgnoreCase) ||
                    candidate.Equals("here",StringComparison.OrdinalIgnoreCase)) break;
                if (!directory.names.TryGetValue(candidate,out var id)) continue;
                match=end;
                target=id;
            }
            if (target==0) continue;
            output.Append(Plain(text[copied..at])).Append("<@").Append(target).Append('>');
            ids.Add(target.ToString());
            copied=match;
            at=match-1;
        }
        if (ids.Count==0) return (Plain(text),null);
        output.Append(Plain(text[copied..]));
        return output.Length<=2000 ? (output.ToString(),ids.ToArray()) : (Plain(text),null);
    }
}
