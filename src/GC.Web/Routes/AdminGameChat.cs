using Discord;
using Discord.WebSocket;
using System.Net.Http.Headers;
using Discord.Rest;
using Npgsql;
using GC.Infrastructure;
using System.Text.Json.Serialization;

namespace GC.Web;

internal sealed partial class AdminGameChat(IConfiguration config, IHttpClientFactory clients,
    DiscordDeveloperAccess access, ILogger<AdminGameChat> logger)
{
    const ulong Admin=635885925003690006, Gm=1212840904394809424;
    const string Name="admin-game-chat";
    const string HookName="GC Lobby Admin";
    const ulong RelayBot=Bot|(ulong)ChannelPermission.ManageWebhooks;
    const string Topic="Messages go to in-game Admin chat. Use Discord Reply on a player post for a private in-game admin message. Replies remain visible to staff here.";
    const ulong ReadWrite=(1UL<<10)|(1UL<<11)|(1UL<<16);
    const ulong Bot=ReadWrite|(ulong)ChannelPermission.MentionEveryone;
    const ulong Deny=ReadWrite|(1UL<<35)|(1UL<<36)|(1UL<<38);
    internal sealed record Post(string Name,string Text,Guid Player,string? SteamId=null);
    internal sealed record Delivery(string Name,string Text,string Author,string Target,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? Id=null);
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
            .Equals("adminpen",StringComparison.OrdinalIgnoreCase)).ToArray();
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
            && (Rule(guild.CurrentUser.Id,Bot,0,PermissionTarget.User) || Rule(guild.CurrentUser.Id,RelayBot,0,PermissionTarget.User))
            && bot.ViewChannel && bot.SendMessages
            && bot.MentionEveryone ? room : null;
    }

    internal static async Task<IResult> Setup(HttpContext http,DiscordRoleGateway gateway,AdminGameChat relay,GameChat chat,CancellationToken ct)
    {
        if(gateway.PollGuild is not {} guild || !chat.ContentEnabled) return Results.Conflict(new {error="Discord unavailable"});
        var roles=relay.Roles(guild);
        if(roles.Length!=3 || Panel(guild) is not {} panel)
            return Results.Conflict(new {error="Check staff roles and Admin Pen",roles=roles.Length,
                categories=guild.CategoryChannels.Where(c=>c.Name.Contains("admin",StringComparison.OrdinalIgnoreCase)).Select(c=>c.Name)});
        if(HttpMethods.IsPost(http.Request.Method) && !guild.Channels.Any(c=>c.Name==Name))
        {
            var rules=roles.Select(id=>new {id=id.ToString(),type=0,allow=ReadWrite.ToString(),deny="0"}).ToList();
            rules.Add(new {id=guild.Id.ToString(),type=0,allow="0",deny=Deny.ToString()});
            rules.Add(new {id=guild.CurrentUser.Id.ToString(),type=1,allow=RelayBot.ToString(),deny="0"});
            using var client=relay.Client();
            using var response=await client.PostAsJsonAsync($"guilds/{guild.Id}/channels",
                new {name=Name,type=0,topic=Topic,parent_id=panel.Id.ToString(),permission_overwrites=rules},ct);
            if(!response.IsSuccessStatusCode) return Results.Conflict(new {error="Channel creation failed",response.StatusCode});
            for(int i=0;i<20 && Room(guild,roles)==null;i++) await Task.Delay(250,ct);
        }
        var room=Room(guild,roles);
        if(room==null) return Results.Conflict(new {verified=false,error="Check private Admin channel"});
        bool Valid()=>Room(guild,relay.Roles(guild))?.Id==room.Id && guild.CurrentUser.GetPermissions(room).ManageWebhooks;
        var setup=HttpMethods.IsPost(http.Request.Method);
        if(setup && !Valid())
        {
            using var client=relay.Client();
            using var edit=await client.PutAsJsonAsync($"channels/{room.Id}/permissions/{guild.CurrentUser.Id}",
                new {type=1,allow=RelayBot.ToString(),deny="0"},ct);
            if(!edit.IsSuccessStatusCode) return Results.Conflict(new {error="Cannot manage Admin webhook",edit.StatusCode});
            for(int i=0;i<20 && !Valid();i++) await Task.Delay(250,ct);
        }
        var hook=await GameChat.OwnedHook(room,HookName,Valid,setup,ct);
        bool? probe=null,linkedAvatar=null,linkedTarget=null;
        if(hook!=null)
        {
            var db=http.RequestServices.GetRequiredService<NpgsqlDataSource>();
            linkedAvatar=await GameChat.CheckLinkedAvatar(db,gateway,ct);
            // Check the reverse mapping without returning account identifiers or contacting a player.
            await using var sample=db.CreateCommand("""
                SELECT d.subject FROM gc.external_identities d
                JOIN gc.external_identities s ON s.user_id=d.user_id AND s.provider='steam'
                WHERE d.provider='discord' LIMIT 1
                """);
            if(await sample.ExecuteScalarAsync(ct) is string subject && ulong.TryParse(subject,out var member))
                linkedTarget=await SteamAccounts.LinkedSteamId(db,member,ct) is {} steam &&
                    await SteamAccounts.LinkedDiscordSubject(db,steam,ct)==subject;
            if(setup && http.Request.Query["probe"]=="true")
            {
                var factory=http.RequestServices.GetRequiredService<IHttpClientFactory>();
                var (line,role)=FormatPost(new("GC Relay Test","Temporary Admin chat test.",Guid.NewGuid()),false);
                var avatar=guild.CurrentUser.GetAvatarUrl(ImageFormat.Png,128)?.Split('?')[0] ?? guild.CurrentUser.GetDefaultAvatarUrl();
                var sent=await GameChat.PostLine(factory,hook,line,ct,avatar,role,Valid);
                try
                {
                    await Task.Delay(1200,ct);
                    var message=await ((IMessageChannel)room).GetMessageAsync(sent.Id,CacheMode.AllowDownload,new RequestOptions {CancelToken=ct});
                    probe=sent.Matched && sent.MentionsMatched && sent.UsedAvatar && message?.Author.Id==hook.Id &&
                        !string.IsNullOrEmpty(message.Author.AvatarId);
                }
                finally
                {
                    using var client=factory.CreateClient("game-chat-webhook");
                    using var deleted=await client.DeleteAsync($"webhooks/{hook.Id}/{hook.Token}/messages/{sent.Id}");
                    if(!deleted.IsSuccessStatusCode) throw new InvalidOperationException("Admin probe cleanup failed.");
                }
            }
        }
        lock(relay.sync) return Results.Ok(new {verified=hook!=null && Valid(),webhookReady=hook!=null,linkedAvatar,linkedTarget,probe,
            channel=room.Id.ToString(),category=panel.Name,
            adminDirect=relay.capable,gameConnected=DateTime.UtcNow-relay.seen<TimeSpan.FromSeconds(10)});
    }

    HttpClient Client()
    {
        var client=clients.CreateClient("discord-aar");
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bot",config["Discord:BotToken"]);
        return client;
    }

    internal Task Receive(SocketMessage msg,NpgsqlDataSource db,CancellationToken ct)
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
        if(reply==null && IsAddressed(user.Content))
            return Direct(user.Id,room.Id,user.Timestamp.UtcDateTime,author.Id,author.DisplayName,user.Content,
                ((IMessage)user).MentionedUserIds,(id,token)=>SteamAccounts.LinkedSteamId(db,id,token),
                notice=>author.SendMessageAsync(notice,allowedMentions:AllowedMentions.None,
                    options:new RequestOptions {CancelToken=ct,RetryMode=RetryMode.AlwaysFail}),ct);
        if(!QueueMessage(user.Id,room.Id,user.Timestamp.UtcDateTime,author.Id,author.DisplayName,user.CleanContent,reply,DateTime.UtcNow)
            && reply!=null)
            return NotifyPrivate(notice=>author.SendMessageAsync(notice,allowedMentions:AllowedMentions.None),Unavailable);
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

    internal static (GameChat.Line Line,string? Role) FormatPost(Post post,bool ping)
    {
        var name=GameChat.Clean(post.Name,79);
        var text=Format.Sanitize(GameChat.Clean(post.Text,860));
        return (new(name.Length==0 ? "GC Player" : name,ping ? $"<@&{Gm}> {text}" : text),ping ? Gm.ToString() : null);
    }

    internal async Task<Delivery[]> Handle(DiscordRoleGateway gateway,NpgsqlDataSource db,Guid sessionId,Guid batchId,Post[] posts,bool direct,Receipt[]? receipts,CancellationToken ct)
    {
        if(gateway.PollGuild is not {} guild) return [];
        var roles=Roles(guild);
        if(Room(guild,roles) is not {} room) return [];
        bool Valid()=>Room(guild,Roles(guild))?.Id==room.Id && guild.CurrentUser.GetPermissions(room).ManageWebhooks;
        RestWebhook? hook=null;
        async Task<ulong> Send(Post post,bool ping,int index)
        {
            var avatar=await GameChat.Avatar(post.SteamId,db,gateway,ct);
            hook ??= await GameChat.OwnedHook(room,HookName,Valid,false,ct)
                ?? throw new InvalidOperationException("Admin webhook unavailable.");
            var (line,role)=FormatPost(post,ping);
            var sent=await GameChat.PostLine(clients,hook,line,ct,avatar,role,Valid);
            return sent.Id;
        }
        try
        {
            return await Exchange(sessionId,batchId,posts,room.Id,Send,
                async actor=>await access.HasAnyRole(actor,roles.Select(x=>x.ToString()),ct,true)
                    && Room(guild,Roles(guild))?.Id==room.Id,ct,direct,receipts);
        }
        catch(Exception e) when(!ct.IsCancellationRequested)
        {
            logger.LogWarning("Admin chat exchange failed ({Reason})",e.GetType().Name);
            return [];
        }
    }

    internal async Task<Delivery[]> Exchange(Guid sessionId,Guid batchId,Post[] posts,ulong room,
        Func<Post,bool,int,Task<ulong>> send,Func<string,Task<bool>> authorized,CancellationToken ct,bool direct=false,Receipt[]? receipts=null)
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
                UpdateDirect(direct,receipts);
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
            lock(sync)
                return result.Where(x=>allowed.Contains(x.Author) && Ready(x)).ToArray();
        }
        finally { gate.Release(); }
    }
}
