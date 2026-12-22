using Discord;
using System.Text.RegularExpressions;

namespace GC.Web;

internal static class ViewerEmbed
{
    internal const string Title="ArmA Reforger Operations Server";
    private static string Clean(string value) =>
        Regex.Replace(value,@"[\s\p{Cc}\p{Cf}]+"," ").Replace((char)96,'ˋ').Trim();

    internal static Embed Build(ServerStatus sample,string? icon)
    {
        var p=sample.Presence;
        bool online=p.Status==UserStatus.Online;
        bool offline=p==GamePresence.Offline;
        var state=p.Phase ?? (p.Playing ? "Running" : p.Text.Replace("Server online · ",""));
        var card=new EmbedBuilder().WithTitle(Title).WithDescription(new string('─',24))
            .WithColor(new Color(online ? 3779158u : offline ? 14370117u : 0xf0ad4eu))
            .AddField("Status",online ? "Online" : offline ? "Offline" : "Unavailable",true)
            .AddField("State",state,true)
            .WithFooter("Last updated").WithTimestamp(sample.Checked);
        if (icon!=null) card.WithThumbnailUrl(icon);
        var mission=Clean(sample.Mission ?? "");
        if (mission.Length>256) mission=string.Concat(mission.EnumerateRunes().Take(250))+"…";
        card.AddField("Mission",mission.Length>0 ? Format.Sanitize(mission) : "—");
        var count=p.Players;
        card.AddField("Player count",count==null ? "—" :
            sample.Capacity>=count ? $"{count}/{sample.Capacity}" : count.ToString()!);
        if (count is not >0 || sample.Names?.Length!=count)
            return card.AddField("Player list",offline || count==0 ? "No players" : "Unavailable").Build();

        var lines=sample.Names.Select(Clean).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var chunk="";
        var heading="Player list";
        int budget=5600-card.Length;
        for (int i=0;i<lines.Length;i++)
        {
            var line=lines[i] is { Length:>0 and <=128 } name ? name : "Unnamed player";
            if (budget<line.Length+1)
            {
                if (chunk.Length>0) card.AddField(heading,Format.Code(chunk.TrimEnd(),"py"));
                return card.AddField("Continued",$"{lines.Length-i} more · Use /players for the full list.").Build();
            }
            if (chunk.Length+line.Length>1000)
            {
                card.AddField(heading,Format.Code(chunk.TrimEnd(),"py"));
                heading="Player list (continued)";
                chunk="";
            }
            chunk+=line+"\n";
            budget-=line.Length+1;
        }
        return card.AddField(heading,Format.Code(chunk.TrimEnd(),"py")).Build();
    }
}
