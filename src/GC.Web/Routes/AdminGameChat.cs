using Discord;
using Discord.WebSocket;
using System.Net.Http.Headers;
using System.Text.Json;

namespace GC.Web;

internal sealed class AdminGameChat(IConfiguration config, IHttpClientFactory clients,
    DiscordDeveloperAccess access, ILogger<AdminGameChat> logger)
{
    const ulong Admin=635885925003690006, Gm=1212840904394809424;
    const string Name="admin-game-chat";
    const string Topic="Messages go to in-game Admin chat. Use Discord Reply on a player post for a private in-game admin message. Replies remain visible to staff here.";
    const ulong ReadWrite=(1UL<<10)|(1UL<<11)|(1UL<<16);
    const ulong Bot=ReadWrite|(ulong)ChannelPermission.MentionEveryone;
    const ulong Deny=ReadWrite|(1UL<<35)|(1UL<<36)|(1UL<<38);
    internal sealed record Post(string Name,string Text,Guid Player);
    internal sealed record Delivery(string Name,string Text,string Author,string Target);
    record Pending(ulong Id,ulong Room,DateTime Time,Delivery Line);
    readonly object sync=new();
    readonly Queue<Pending> pending=new();
    readonly Dictionary<ulong,Guid> targets=new();
    readonly SemaphoreSlim gate=new(1);
    Guid session,batch,previous;
    DateTime seen;
    int posted;
    ulong newest;
    Delivery[]? result;

    ulong[] Roles(SocketGuild guild)
    {
        var pin=config["Discord:DeveloperRoleId"];
        var dev=guild.Roles.Where(r=>!r.IsManaged && r.Name.Trim().Equals("Developer",StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrWhiteSpace(pin)||r.Id.ToString()==pin)).ToArray();
        return guild.Id==GameChat.Guild && config["Discord:GuildId"]==guild.Id.ToString()
            && guild.GetRole(Admin)?.Name.Trim()=="Admin" && guild.GetRole(Gm)?.Name.Trim()=="Arma GM"
            && dev.Length==1 ? [Admin,Gm,dev[0].Id] : [];
    }

    static SocketCategoryChannel? Panel(SocketGuild guild)
    {
        var matches=guild.CategoryChannels.Where(c=>string.Concat(c.Name.Where(char.IsLetterOrDigit))
            .Equals("adminpanel",StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches is [var panel] ? panel : null;
    }

    static SocketTextChannel? Room(SocketGuild guild,ulong[] roles)
    {
        if(roles.Length!=3 || Panel(guild) is not {} panel ||
            guild.Channels.Where(c=>c.Name==Name).ToArray() is not [SocketTextChannel room]
            || room.CategoryId!=panel.Id || room.Topic!=Topic || room.PermissionOverwrites.Count!=5) return null;
        bool Rule(ulong id,ulong allow,ulong deny=0,PermissionTarget type=PermissionTarget.Role) =>
            room.PermissionOverwrites.Any(o=>o.TargetId==id && o.TargetType==type &&
                o.Permissions.AllowValue==allow && o.Permissions.DenyValue==deny);
        var bot=guild.CurrentUser.GetPermissions(room);
        return Rule(guild.Id,0,Deny) && roles.All(id=>Rule(id,ReadWrite))
            && Rule(guild.CurrentUser.Id,Bot,0,PermissionTarget.User) && bot.ViewChannel && bot.SendMessages
            && bot.MentionEveryone ? room : null;
    }

    internal static async Task<IResult> Setup(HttpContext http,DiscordRoleGateway gateway,AdminGameChat relay,GameChat chat,CancellationToken ct)
    {
        if(gateway.PollGuild is not {} guild || !chat.ContentEnabled) return Results.Conflict(new {error="Discord unavailable"});
        var roles=relay.Roles(guild);
        if(roles.Length!=3 || Panel(guild) is not {} panel)
            return Results.Conflict(new {error="Check staff roles and Admin Panel",roles=roles.Length,
                categories=guild.CategoryChannels.Where(c=>c.Name.Contains("admin",StringComparison.OrdinalIgnoreCase)).Select(c=>c.Name)});
        if(HttpMethods.IsPost(http.Request.Method) && !guild.Channels.Any(c=>c.Name==Name))
        {
            var rules=roles.Select(id=>new {id=id.ToString(),type=0,allow=ReadWrite.ToString(),deny="0"}).ToList();
            rules.Add(new {id=guild.Id.ToString(),type=0,allow="0",deny=Deny.ToString()});
            rules.Add(new {id=guild.CurrentUser.Id.ToString(),type=1,allow=Bot.ToString(),deny="0"});
            using var client=relay.Client();
            using var response=await client.PostAsJsonAsync($"guilds/{guild.Id}/channels",
                new {name=Name,type=0,topic=Topic,parent_id=panel.Id.ToString(),permission_overwrites=rules},ct);
            if(!response.IsSuccessStatusCode) return Results.Conflict(new {error="Channel creation failed",response.StatusCode});
            for(int i=0;i<20 && Room(guild,roles)==null;i++) await Task.Delay(250,ct);
        }
        var room=Room(guild,roles);
        lock(relay.sync) return Results.Ok(new {verified=room!=null,channel=room?.Id.ToString(),category=panel.Name,
            gameConnected=DateTime.UtcNow-relay.seen<TimeSpan.FromSeconds(10)});
    }

    HttpClient Client()
    {
        var client=clients.CreateClient("discord-aar");
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bot",config["Discord:BotToken"]);
        return client;
    }

    internal Task Receive(SocketMessage msg)
    {
        if(msg is not SocketUserMessage user || user.Source!=MessageSource.User || user.Author.IsBot ||
            user.Channel is not SocketTextChannel room || room.Name!=Name || user.Author is not SocketGuildUser author)
            return Task.CompletedTask;
        var roles=Roles(room.Guild);
        if(Room(room.Guild,roles)?.Id!=room.Id || !author.Roles.Any(r=>roles.Contains(r.Id)))
        {
            logger.LogWarning("Admin chat rejected Discord user {Actor} in {Room}",author.Id,room.Id);
            return Task.CompletedTask;
        }
        ulong? reply=null;
        if(user.Reference?.MessageId.IsSpecified==true || user.Type==MessageType.Reply)
            reply=user.Reference?.MessageId.GetValueOrDefault() ?? 0;
        QueueMessage(user.Id,room.Id,user.Timestamp.UtcDateTime,author.Id,author.DisplayName,user.CleanContent,reply,DateTime.UtcNow);
        return Task.CompletedTask;
    }

    internal bool QueueMessage(ulong id,ulong room,DateTime sent,ulong author,string name,string text,ulong? reply,DateTime now)
    {
        lock(sync)
        {
            if(id<=newest || now-sent>TimeSpan.FromSeconds(10) || now-seen>TimeSpan.FromSeconds(10)) return false;
            newest=id;
            string target="";
            if(reply.HasValue)
            {
                if(!targets.TryGetValue(reply.Value,out var player))
                {
                    logger.LogWarning("Rejected unknown Admin reply {Reference} from {Actor}",reply,author);
                    return false;
                }
                target=player.ToString();
            }
            text=GameChat.Clean(text,reply.HasValue ? 500 : 300);
            if(text.Length==0 || text.StartsWith('/')) return false;
            if(pending.Count>=24) pending.Dequeue();
            pending.Enqueue(new(id,room,sent,new(GameChat.Clean(name,48),text,author.ToString(),target)));
            previous=Guid.Empty;
            return true;
        }
    }

    internal static object Payload(Post line,bool ping,Guid batchId,int index)
    {
        var name=Format.Sanitize(GameChat.Clean(line.Name,60));
        var text=Format.Sanitize(GameChat.Clean(line.Text,860));
        var prefix=ping ? $"<@&{Gm}> " : "";
        return new {content=$"{prefix}**{name}**  {text}",flags=(int)MessageFlags.SuppressEmbeds,
            allowed_mentions=new {parse=Array.Empty<string>(),roles=ping ? new[]{Gm.ToString()} : []},
            nonce=$"{index}"+Convert.ToBase64String(batchId.ToByteArray()),enforce_nonce=true};
    }

    internal async Task<Delivery[]> Handle(SocketGuild? guild,Guid sessionId,Guid batchId,Post[] posts,CancellationToken ct)
    {
        if(guild==null) return [];
        var roles=Roles(guild);
        if(Room(guild,roles) is not {} room) return [];
        async Task<ulong> Send(Post line,bool ping,int index)
        {
            if(Room(guild,Roles(guild))?.Id!=room.Id) throw new InvalidOperationException();
            using var client=Client();
            using var response=await client.PostAsJsonAsync($"channels/{room.Id}/messages",Payload(line,ping,batchId,index),ct);
            response.EnsureSuccessStatusCode();
            var body=await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            return ulong.Parse(body.GetProperty("id").GetString()!);
        }
        try
        {
            return await Exchange(sessionId,batchId,posts,room.Id,Send,
                async actor=>await access.HasAnyRole(actor,roles.Select(x=>x.ToString()),ct,true)
                    && Room(guild,Roles(guild))?.Id==room.Id,ct);
        }
        catch(Exception e) when(!ct.IsCancellationRequested)
        {
            logger.LogWarning("Admin chat exchange failed ({Reason})",e.GetType().Name);
            return [];
        }
    }

    internal async Task<Delivery[]> Exchange(Guid sessionId,Guid batchId,Post[] posts,ulong room,
        Func<Post,bool,int,Task<ulong>> send,Func<string,Task<bool>> authorized,CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            lock(sync)
            {
                if(session!=sessionId)
                {
                    session=sessionId;
                    targets.Clear();
                    pending.Clear();
                    previous=Guid.Empty;
                    batch=Guid.Empty;
                }
                if(batch!=batchId)
                {
                    batch=batchId;
                    posted=0;
                    result=null;
                }
                seen=DateTime.UtcNow;
            }
            for(;posted<posts.Length;posted++)
            {
                var post=posts[posted];
                bool ping;
                ulong before;
                lock(sync) { ping=previous!=post.Player; before=newest; }
                var id=await send(post,ping,posted);
                lock(sync)
                {
                    if(targets.Count>=512) targets.Remove(targets.Keys.Min());
                    targets[id]=post.Player;
                    if(before==newest || id>newest) previous=post.Player;
                }
            }
            lock(sync)
            {
                if(result==null)
                {
                    var rows=new List<Delivery>();
                    while(rows.Count<4 && pending.TryDequeue(out var item))
                        if(item.Room==room && DateTime.UtcNow-item.Time<=TimeSpan.FromSeconds(10)) rows.Add(item.Line);
                    result=rows.ToArray();
                }
            }
            var allowed=new HashSet<string>();
            foreach(var group in result.GroupBy(x=>x.Author))
            {
                if(await authorized(group.Key)) allowed.Add(group.Key);
                else logger.LogWarning("Rejected Admin delivery from Discord user {Actor} in {Room}",group.Key,room);
            }
            return result.Where(x=>allowed.Contains(x.Author)).ToArray();
        }
        finally { gate.Release(); }
    }
}
