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
    const ulong Read=(1UL<<10)|(1UL<<16), Access=Read|(1UL<<11);
    const ulong Post=(1UL<<11)|(1UL<<35)|(1UL<<36)|(1UL<<38);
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
        return roles.Any(o=>o.TargetType==PermissionTarget.Role && o.TargetId==Guild && o.Permissions.DenyValue==Post && o.Permissions.AllowValue==Read)
            && roles.Any(o=>o.TargetType==PermissionTarget.Role && o.TargetId==Member && o.Permissions.AllowValue==Access && o.Permissions.DenyValue==0)
            && roles.Any(o=>o.TargetType==PermissionTarget.User && o.TargetId==c.Guild.CurrentUser.Id && o.Permissions.AllowValue==Access);
    }

    static SocketTextChannel? Channel(SocketGuild? guild)
    {
        var matches=guild?.TextChannels.Where(c=>c.Name==Name).ToArray();
        return matches is [var room] && Correct(room) ? room : null;
    }

    internal sealed record Position(string Id,int Index);
    internal static Position[] Order(Position[] current,string general,string target)
    {
        // Discord breaks position ties by snowflake. Give each sibling its own
        // position, retaining the relative order of every pre-existing channel.
        var ordered=current.OrderBy(c=>c.Index).ThenBy(c=>ulong.Parse(c.Id)).ToList();
        var chat=ordered.Single(c=>c.Id==target);
        ordered.Remove(chat);
        ordered.Insert(ordered.FindIndex(c=>c.Id==general)+1,chat);
        var index=current.Min(c=>c.Index);
        return ordered.Select(c=>new Position(c.Id,index++)).ToArray();
    }

    internal static async Task<IResult> Setup(HttpContext http,DiscordRoleGateway gateway,GameChat chat,
        IHttpClientFactory clients,IConfiguration config,CancellationToken ct)
    {
        var guild=gateway.PollGuild;
        if (guild?.Id!=Guild || guild.GetRole(Member)?.Name!="Member")
            return Results.Conflict(new { error="GC guild or Member unavailable" });
        static string Key(string name) => string.Concat(name.Where(char.IsLetterOrDigit)).ToLowerInvariant();
        var categories=guild.CategoryChannels.Where(c=>Key(c.Name).Contains("armareforger")).ToArray();
        if (categories.Length!=1) return Results.Conflict(new {error="Cannot uniquely identify Arma Reforger",
            matches=guild.CategoryChannels.Where(c=>Key(c.Name).Contains("reforg")).Select(c=>c.Name)});
        var category=categories[0];
        SocketTextChannel[] Rooms()=>guild.TextChannels.Where(c=>c.CategoryId==category.Id)
            .OrderBy(c=>c.Position).ThenBy(c=>c.Id).ToArray();
        var generals=Rooms().Where(c=>Key(c.Name) is "general" or "generalchat" or "reforgergeneral" or "armareforgergeneral").ToArray();
        if (generals.Length!=1) return Results.Conflict(new {error="Cannot uniquely identify General",category=category.Name,
            matches=Rooms().Select(c=>c.Name)});
        var general=generals[0];
        using var client=clients.CreateClient("discord-aar");
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bot",config["Discord:BotToken"]);
        client.DefaultRequestHeaders.Add("X-Audit-Log-Reason","GC%20Lobby%20Global%20chat");
        var path=$"guilds/{Guild}/channels";
        async Task<Position[]> ReadOrder()
        {
            var channels=await client.GetFromJsonAsync<JsonElement[]>(path,ct) ?? [];
            return channels.Where(c=>c.GetProperty("type").GetInt32() is 0 or 5 or 15 or 16
                    && c.TryGetProperty("parent_id",out var parent) && parent.GetString()==category.Id.ToString())
                .Select(c=>new Position(c.GetProperty("id").GetString()!,c.GetProperty("position").GetInt32()))
                .OrderBy(c=>c.Index).ThenBy(c=>ulong.Parse(c.Id)).ToArray();
        }
        if (HttpMethods.IsPost(http.Request.Method))
        {
            if (!guild.Channels.Any(c=>c.Name==Name))
            {
                var rules=new[] {
                    new {id=Guild.ToString(),type=0,allow=Read.ToString(),deny=Post.ToString()},
                    new {id=Member.ToString(),type=0,allow=Access.ToString(),deny="0"},
                    new {id=guild.CurrentUser.Id.ToString(),type=1,allow=Access.ToString(),deny="0"}
                };
                using var response=await client.PostAsJsonAsync($"guilds/{Guild}/channels",
                    new {name=Name,type=0,topic=Topic,parent_id=category.Id.ToString(),position=general.Position+1,
                    permission_overwrites=rules,rate_limit_per_user=2},ct);
                if (!response.IsSuccessStatusCode) return Results.Conflict(new {error="Channel creation failed",response.StatusCode});
                for(int i=0;i<20 && Channel(guild)==null;i++) await Task.Delay(250,ct);
            }
        }
        var room=Channel(guild);
        var order=await ReadOrder();
        var anchor=general.Id.ToString();
        var target=room?.Id.ToString();
        bool Placed()=>target!=null && order.SkipWhile(c=>c.Id!=anchor).Skip(1).FirstOrDefault()?.Id==target;
        if (HttpMethods.IsPost(http.Request.Method) && target!=null && !Placed()
            && order.Any(c=>c.Id==anchor) && order.Any(c=>c.Id==target))
        {
            var changes=Order(order,anchor,target).Select(c=>new {id=c.Id,position=c.Index});
            using var move=await client.PatchAsJsonAsync(path,changes,ct);
            if (!move.IsSuccessStatusCode) return Results.Conflict(new {error="Channel move failed",move.StatusCode});
            order=await ReadOrder();
        }
        bool active;
        lock(chat.sync) active=DateTime.UtcNow-chat.seen<TimeSpan.FromSeconds(10);
        return Results.Ok(new {channel=room?.Id.ToString(),category=category.Name,below=general.Name,
            directlyBelow=Placed(),generalPosition=general.Position,chatPosition=room?.Position,
            publicRead=room!=null,memberPosting=room!=null,chat.ContentEnabled,
            gameConnected=active,verified=Placed() && chat.ContentEnabled});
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
