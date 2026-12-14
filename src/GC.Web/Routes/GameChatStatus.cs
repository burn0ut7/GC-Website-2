using Discord;
using Discord.WebSocket;

namespace GC.Web;

// Only the gateway loop writes the status. It never replays chat or retains user messages.
internal sealed class GameChatStatus
{
    const string Prefix="**Global chat · ";
    sealed record Published(ulong Channel,ulong Id,string Text);
    volatile Published? published;
    readonly SemaphoreSlim typing=new(0,1);
    DateTime nextTyping;

    internal static string Format(GamePresence game,Guid? active)
    {
        var phase=game.Playing ? game.Phase ?? "Phase unknown" : game.Text;
        string audience;
        if (game==GamePresence.Offline)
            audience="Messages won’t reach the game and will be removed.";
        else if (active==null)
            audience="Game chat disconnected. Messages won’t reach the game.";
        else if (game.Session!=active || game.Phase==null)
        {
            phase="Phase unknown";
            audience="Can’t confirm who can see messages in-game.";
        }
        else if (game.Players==0)
            audience="No players are connected.";
        else audience=game.Phase switch {
            "Game"=>"Only spectators can see messages in-game.",
            "Preview" or "Slotting" or "Briefing" or "Debrief"=>"All players can see messages in-game.",
            _=>"Can’t confirm who can see messages in-game."
        };
        return $"{Prefix}{phase}** — {audience}";
    }

    // Wake the existing reader once for a burst of typing, without doing I/O on the socket.
    internal Task Typing(ulong channel,SocketGuild? guild)
    {
        var now=DateTime.UtcNow;
        if (now>=nextTyping && GameChat.Channel(guild)?.Id==channel)
        {
            nextTyping=now.AddSeconds(15);
            if (typing.CurrentCount==0) typing.Release();
        }
        return Task.CompletedTask;
    }

    internal Task<bool> Wait(CancellationToken ct)=>typing.WaitAsync(TimeSpan.FromSeconds(10),ct);

    internal static bool NeedsBump(int newerMessages,bool changed,bool typing)
        => newerMessages>=4 && (changed || typing);

    internal async Task Update(SocketTextChannel room,string text,bool startedTyping,CancellationToken ct)
    {
        var previous=published;
        if (previous?.Channel!=room.Id) previous=null;
        if (previous?.Text==text && !startedTyping) return;
        var options=new RequestOptions { CancelToken=ct, RetryMode=RetryMode.AlwaysFail };
        // Recover our own line after a website restart. On subsequent checks only
        // the most recent four rows matter for visibility above the composer.
        var recent=(await room.GetMessagesAsync(previous==null ? 50 : 4,options:options)
            .FlattenAsync()).OrderByDescending(m=>m.Id).ToArray();
        if (previous==null)
        {
            var own=recent.FirstOrDefault(m=>m.Author.Id==room.Guild.CurrentUser.Id &&
                m.Source==MessageSource.Bot && m.Content.StartsWith(Prefix,StringComparison.Ordinal));
            if (own!=null) previous=new(room.Id,own.Id,own.Content);
        }
        if (GameChat.Channel(room.Guild)?.Id!=room.Id) return;
        if (previous!=null)
        {
            var newer=recent.Count(m=>m.Id>previous.Id);
            if (!NeedsBump(newer,previous.Text!=text,startedTyping) && recent.Any(m=>m.Id==previous.Id))
            {
                if (previous.Text!=text)
                    await room.ModifyMessageAsync(previous.Id,p=>{
                        p.Content=text;
                        p.AllowedMentions=AllowedMentions.None;
                    },options);
                published=previous with { Text=text };
                return;
            }
            try { await room.DeleteMessageAsync(previous.Id,options); }
            catch (Discord.Net.HttpException e) when (e.HttpCode==System.Net.HttpStatusCode.NotFound) { }
            published=null;
        }
        var sent=await room.SendMessageAsync(text,allowedMentions:AllowedMentions.None,
            flags:MessageFlags.SuppressNotification,options:options);
        published=new(room.Id,sent.Id,text);
    }

    internal async Task<bool> Verify(SocketTextChannel room,string expected,CancellationToken ct)
    {
        if (published is not {} line || line.Channel!=room.Id) return false;
        var message=await ((IMessageChannel)room).GetMessageAsync(line.Id,options:new RequestOptions { CancelToken=ct });
        return message?.Author.Id==room.Guild.CurrentUser.Id && message.Content==expected;
    }
}
