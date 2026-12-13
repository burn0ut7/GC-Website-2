using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Discord;
using Discord.WebSocket;

namespace GC.Web;

// One live GC Lobby server. Never backfill Discord history or store chat in the database.
internal sealed class GameChat
{
    internal const ulong Guild=635885194288562206, Member=746545788930359358;
    const string Name="game-chat";
    const string Topic="Live link to GC Lobby Global chat. Your Discord display name and text are shared in-game with players who can use Global.";
    const ulong Access=(1UL<<10)|(1UL<<11)|(1UL<<16);
    internal sealed record Line(string Name,string Text);
    internal sealed record Request(Guid Session,Guid Batch,Line[] Messages);
    internal sealed record Reply(Guid Batch,Line[] Messages);

    readonly object sync=new();
    readonly Queue<(DateTime Time,ulong Id,Line Line)> inbox=new();
    readonly SemaphoreSlim sending=new(1,1);
    Guid session;
    Reply? last;
    DateTime seen;
    ulong newest;
    internal bool ContentEnabled { get; private set; }

    internal async Task<bool> CheckIntent(IHttpClientFactory clients,string token,CancellationToken ct)
    {
        using var client=clients.CreateClient("discord-aar");
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bot",token);
        var app=await client.GetFromJsonAsync<JsonElement>("applications/@me",ct);
        return ContentEnabled=(app.GetProperty("flags").GetInt32() & ((1<<18)|(1<<19)))!=0;
    }

    static bool Correct(SocketTextChannel c)
    {
        if (c.Guild.Id!=Guild || c.Name!=Name || c.Topic!=Topic || c.PermissionOverwrites.Count!=3) return false;
        var roles=c.PermissionOverwrites;
        return roles.Any(o=>o.TargetType==PermissionTarget.Role && o.TargetId==Guild && o.Permissions.DenyValue==Access && o.Permissions.AllowValue==0)
            && roles.Any(o=>o.TargetType==PermissionTarget.Role && o.TargetId==Member && o.Permissions.AllowValue==Access && o.Permissions.DenyValue==0)
            && roles.Any(o=>o.TargetType==PermissionTarget.User && o.TargetId==c.Guild.CurrentUser.Id && o.Permissions.AllowValue==Access);
    }

    static SocketTextChannel? Channel(SocketGuild? guild)
    {
        var matches=guild?.TextChannels.Where(c=>c.Name==Name).ToArray();
        return matches is [var room] && Correct(room) ? room : null;
    }

    internal static async Task<IResult> Setup(HttpContext http,DiscordRoleGateway gateway,GameChat chat,
        IHttpClientFactory clients,IConfiguration config,CancellationToken ct)
    {
        var guild=gateway.PollGuild;
        if (guild?.Id!=Guild || guild.GetRole(Member)?.Name!="Member")
            return Results.Conflict(new { error="GC guild or Member unavailable" });
        if (HttpMethods.IsPost(http.Request.Method) && !guild.Channels.Any(c=>c.Name==Name))
        {
            using var client=clients.CreateClient("discord-aar");
            client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bot",config["Discord:BotToken"]);
            client.DefaultRequestHeaders.Add("X-Audit-Log-Reason","GC%20Lobby%20Global%20chat");
            var rules=new[] {
                new {id=Guild.ToString(),type=0,allow="0",deny=Access.ToString()},
                new {id=Member.ToString(),type=0,allow=Access.ToString(),deny="0"},
                new {id=guild.CurrentUser.Id.ToString(),type=1,allow=Access.ToString(),deny="0"}
            };
            using var response=await client.PostAsJsonAsync($"guilds/{Guild}/channels",
                new {name=Name,type=0,topic=Topic,permission_overwrites=rules,rate_limit_per_user=2},ct);
            if (!response.IsSuccessStatusCode) return Results.Conflict(new {error="Channel creation failed",response.StatusCode});
            for(int i=0;i<20 && Channel(guild)==null;i++) await Task.Delay(250,ct);
        }
        var room=Channel(guild);
        bool active;
        lock(chat.sync) active=DateTime.UtcNow-chat.seen<TimeSpan.FromSeconds(10);
        return Results.Ok(new {channel=room?.Id.ToString(),memberOnly=room!=null,chat.ContentEnabled,
            gameConnected=active,verified=room!=null && chat.ContentEnabled});
    }

    internal static string Clean(string? raw,int limit)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var value=Regex.Replace(raw,@"[\p{Cc}\p{Cf}\s]+"," ").Trim().Replace('<','‹').Replace('>','›');
        if(value.Length<=limit) return value;
        return value[..(char.IsHighSurrogate(value[limit-1]) ? limit-1 : limit)]+"…";
    }

    internal Task Receive(SocketMessage msg)
    {
        if (msg is SocketUserMessage user && user.Source==MessageSource.User && !user.Author.IsBot
            && user.Channel is SocketTextChannel room && room.Name==Name && Channel(room.Guild)?.Id==room.Id
            && user.Author is SocketGuildUser author && author.Roles.Any(r=>r.Id==Member))
            Enqueue(user.Id,user.Timestamp.UtcDateTime,new(author.DisplayName,user.CleanContent),DateTime.UtcNow);
        return Task.CompletedTask;
    }

    internal void Enqueue(ulong id,DateTime sent,Line line,DateTime now)
    {
        var text=Clean(line.Text,300);
        if (text.Length==0 || now-sent>TimeSpan.FromSeconds(10)) return;
        lock(sync)
        {
            if (now-seen>TimeSpan.FromSeconds(10) || id<=newest) return;
            newest=id;
            if(inbox.Count>=24) inbox.Dequeue();
            inbox.Enqueue((sent,id,new(Clean(line.Name,48),text)));
        }
    }

    internal static string Format(Line[] lines)
    {
        static string Plain(string value) => Discord.Format.Sanitize(value).Replace("@","@\u200b");
        return string.Join("\n",lines.Where(x=>!string.IsNullOrWhiteSpace(x.Text))
            .Select(x=>$"**{Plain(Clean(x.Name,48))}** · {Plain(Clean(x.Text,300))}"));
    }

    internal async Task<Reply> Exchange(Request request,Func<string,Task> send,DateTime now,CancellationToken ct)
    {
        await sending.WaitAsync(ct);
        try
        {
            lock(sync)
            {
                if(session!=request.Session || now-seen>TimeSpan.FromSeconds(10)) inbox.Clear();
                if(session==request.Session && last?.Batch==request.Batch) return last;
            }
            var text=Format(request.Messages);
            if(text.Length>0) await send(text);
            lock(sync)
            {
                seen=now;
                session=request.Session;
                var lines=new List<Line>();
                while(lines.Count<4 && inbox.TryDequeue(out var item))
                    if(now-item.Time<=TimeSpan.FromSeconds(10)) lines.Add(item.Line);
                return last=new(request.Batch,lines.ToArray());
            }
        }
        finally { sending.Release(); }
    }

    internal async Task<IResult> Handle(HttpContext http,DiscordRoleGateway gateway)
    {
        var room=Channel(gateway.PollGuild);
        if(room==null || !ContentEnabled) return Results.StatusCode(503);
        if(http.Request.ContentLength>16384) return Results.StatusCode(413);
        var ct=http.RequestAborted;
        Request? request;
        var bytes=new byte[16385];
        var size=await http.Request.Body.ReadAtLeastAsync(bytes,bytes.Length,throwOnEndOfStream:false,cancellationToken:ct);
        if(size==bytes.Length) return Results.StatusCode(413);
        try { request=JsonSerializer.Deserialize<Request>(bytes.AsSpan(0,size),JsonSerializerOptions.Web); }
        catch(JsonException) { return Results.BadRequest(); }
        if(request?.Messages==null || request.Session==Guid.Empty || request.Batch==Guid.Empty ||
            request.Messages.Length>2 || request.Messages.Any(x=>x==null || string.IsNullOrWhiteSpace(x.Name)))
            return Results.BadRequest();
        http.Response.Headers.CacheControl="no-store";
        return Results.Ok(await Exchange(request,text=>room.SendMessageAsync(text,allowedMentions:AllowedMentions.None,
            flags:MessageFlags.SuppressEmbeds,options:new RequestOptions {CancelToken=ct}),DateTime.UtcNow,ct));
    }
}
