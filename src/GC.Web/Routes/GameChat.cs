using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Discord;
using Discord.Rest;
using Discord.WebSocket;
using GC.Infrastructure;
using Npgsql;

namespace GC.Web;

// One live GC Lobby server. Never backfill Discord history or store chat in the database.
internal sealed class GameChat
{
    internal const ulong Guild=635885194288562206, Member=746545788930359358;
    const string Name="game-chat";
    const string Topic="Live link to GC Lobby Global chat. Your Discord display name and text are shared in-game with players who can use Global.";
    const ulong Read=(1UL<<10)|(1UL<<16), Access=Read|(1UL<<11);
    const ulong BotAccess=Access|(1UL<<13);
    const ulong RelayAccess=BotAccess|(ulong)ChannelPermission.ManageWebhooks;
    const string HookName="GC Lobby Global";
    const ulong Post=(1UL<<11)|(1UL<<35)|(1UL<<36)|(1UL<<38);
    internal sealed record Line(string Name,string Text,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWriting)]
        string? SteamId=null)
    {
        [JsonIgnore] internal string[]? MentionIds { get; init; }
    }
    internal sealed record Request(Guid Session,Guid Batch,Line[] Messages,AdminGameChat.Post[]? AdminMessages=null,
        bool AdminDirect=false,AdminGameChat.Receipt[]? AdminReceipts=null);
    internal sealed record Reply(Guid Batch,Line[] Messages);

    readonly object sync=new();
    readonly Queue<(DateTime Time,ulong Id,Line Line)> inbox=new();
    readonly SemaphoreSlim sending=new(1,1);
    Guid session;
    Reply? last;
    Guid sendingSession, sendingBatch;
    int nextLine;
    volatile string? lastAvatarStatus;
    DateTime seen;
    ulong newest;
    ulong lastDelivered;
    readonly Dictionary<ulong,DateTime> notices=new();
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
            && roles.Any(o=>o.TargetType==PermissionTarget.User && o.TargetId==c.Guild.CurrentUser.Id
                && o.Permissions.AllowValue is Access or BotAccess or RelayAccess && o.Permissions.DenyValue==0);
    }

    internal Guid? ActiveSession(DateTime now)
    {
        lock(sync) return now-seen<=TimeSpan.FromSeconds(10) ? session : null;
    }

    static SocketTextChannel? Channel(SocketGuild? guild)
    {
        var matches=guild?.TextChannels.Where(c=>c.Name==Name).ToArray();
        return matches is [var room] && Correct(room) ? room : null;
    }

    internal static bool OldStatus(ulong bot,ulong author,MessageSource source,string text)
        => author==bot && source==MessageSource.Bot && text.StartsWith("**Global chat · ",StringComparison.Ordinal)
            && text.Contains("** — ",StringComparison.Ordinal);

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
        JsonElement[] channels=[];
        async Task<Position[]> ReadOrder()
        {
            channels=await client.GetFromJsonAsync<JsonElement[]>(path,ct) ?? [];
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
                    new {id=guild.CurrentUser.Id.ToString(),type=1,allow=RelayAccess.ToString(),deny="0"}
                };
                using var response=await client.PostAsJsonAsync($"guilds/{Guild}/channels",
                    new {name=Name,type=0,topic=Topic,parent_id=category.Id.ToString(),position=general.Position+1,
                    permission_overwrites=rules,rate_limit_per_user=2},ct);
                if (!response.IsSuccessStatusCode) return Results.Conflict(new {error="Channel creation failed",response.StatusCode});
                for(int i=0;i<20 && Channel(guild)==null;i++) await Task.Delay(250,ct);
            }
        }
        var room=Channel(guild);
        bool CanRemove()=>Channel(guild) is {} channel && guild.CurrentUser.GetPermissions(channel).ManageMessages;
        bool CanHook()=>Channel(guild) is {} channel && guild.CurrentUser.GetPermissions(channel).ManageWebhooks;
        if (room!=null && HttpMethods.IsPost(http.Request.Method) && (!CanRemove() || !CanHook()))
        {
            using var edit=await client.PutAsJsonAsync($"channels/{room.Id}/permissions/{guild.CurrentUser.Id}",
                new {type=1,allow=RelayAccess.ToString(),deny="0"},ct);
            if (!edit.IsSuccessStatusCode) return Results.Conflict(new {error="Cannot manage game-chat webhook",edit.StatusCode});
            for (int i=0;i<20 && (!CanRemove() || !CanHook());i++) await Task.Delay(250,ct);
        }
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
        var hook=room!=null && CanHook() ? await FindHook(room,HttpMethods.IsPost(http.Request.Method),ct) : null;
        var db=http.RequestServices.GetRequiredService<NpgsqlDataSource>();
        var directory=GameChatMentions.FromGuild(guild);
        var mentionHash=http.Request.Query["mentionHash"].ToString();
        var mentionMatch=mentionHash.Length==64 ? directory?.Check(mentionHash) ?? "incomplete" : null;
        // Dry-run a real name without sending or disclosing any member's identity.
        bool mentionsReady=directory!=null && guild.Users.Where(u=>!u.IsBot).Any(u=>
            Format(new("Test","@"+u.Username),directory).MentionIds is [var id] && id==u.Id.ToString());
        bool? probe=null,linkedAvatar=null,authorAndText=null,avatarAccepted=null,avatarVisible=null,mentionVerified=null;
        if (HttpMethods.IsPost(http.Request.Method) && http.Request.Query["probe"]=="true" && hook!=null && room!=null)
        {
            linkedAvatar=await CheckLinkedAvatar(db,gateway,ct);
            // The live probe can only mention our own bot, never a human or a role.
            var testNames=new GameChatMentions();
            testNames.Add(guild.CurrentUser.Id,"RelayTest");
            var example=Format(new("GC Relay Test","Temporary game chat mention test for @RelayTest."),testNames);
            var avatar=guild.CurrentUser.GetAvatarUrl(ImageFormat.Png,128)?.Split('?')[0]
                ?? guild.IconUrl?.Split('?')[0] ?? guild.CurrentUser.GetDefaultAvatarUrl();
            var result=await PostLine(clients,hook,example,ct,avatar);
            try
            {
                authorAndText=result.Matched;
                avatarAccepted=result.UsedAvatar;
                avatarVisible=result.HasAvatar;
                if (!result.HasAvatar && result.UsedAvatar)
                {
                    // Allow Discord to finish fetching the CDN image before reading back.
                    await Task.Delay(1200,ct);
                    var message=await ((IMessageChannel)room).GetMessageAsync(result.Id,CacheMode.AllowDownload,new RequestOptions {CancelToken=ct});
                    avatarVisible=message?.Author.Id==hook.Id && !string.IsNullOrEmpty(message.Author.AvatarId);
                }
                mentionVerified=result.MentionsMatched && example.MentionIds is [var recipient] && recipient==guild.CurrentUser.Id.ToString();
                probe=result.Matched && result.UsedAvatar && avatarVisible==true && mentionVerified==true;
            }
            finally { await room.DeleteMessageAsync(result.Id); }
        }
        var active=chat.ActiveSession(DateTime.UtcNow);
        var status=await GamePresence.Snapshot(db,ct,active);
        var presence=status.Presence;
        var appId=guild.CurrentUser.Id.ToString();
        var commandsPath=$"applications/{appId}/guilds/{Guild}/commands";
        // Preserve the distinction between null (everyone) and "0" (administrators only).
        var commands=await client.GetFromJsonAsync<JsonElement[]>(commandsPath,ct) ?? [];
        var playersCommand=commands.SingleOrDefault(c=>c.GetProperty("type").GetInt32()==1 &&
            c.GetProperty("name").GetString()==DiscordPlayers.Name);
        var playersRegistered=playersCommand.ValueKind==JsonValueKind.Object;
        var commandId=playersRegistered ? playersCommand.GetProperty("id").GetString() : null;
        var baseline=guild.EveryoneRole.Permissions.RawValue | guild.GetRole(Member).Permissions.RawValue;
        var visible=channels.Where(c=>c.GetProperty("type").GetInt32()==0)
            .Select(c=>new {id=c.GetProperty("id").GetString(),
                bits=DeveloperPermissions.ChannelPermissions(baseline,c,Member.ToString())})
            .Where(c=>(c.bits & Access)==Access).ToArray();
        var enabled=visible.Where(c=>(c.bits & (ulong)ChannelPermission.UseApplicationCommands)!=0).ToArray();
        // Report only public command IDs and rule categories, never individual member IDs.
        using var permissions=await client.GetAsync($"{commandsPath}/permissions",ct);
        var overrides=permissions.IsSuccessStatusCode
            ? await permissions.Content.ReadFromJsonAsync<JsonElement[]>(ct) : null;
        var playersAccess=new {
            commandId,requiredPermissions=playersRegistered && playersCommand.TryGetProperty("default_member_permissions",out var mask)
                ? mask.GetString() : null,
            memberPostingChannels=visible.Length,memberCommandChannels=enabled.Length,
            generalEnabled=enabled.Any(c=>c.id==anchor),gameChatEnabled=enabled.Any(c=>c.id==target),
            permissionsStatus=(int)permissions.StatusCode,
            restrictions=overrides?.Where(r=>r.GetProperty("id").GetString()==appId ||
                r.GetProperty("id").GetString()==commandId).Select(r=>new {
                scope=r.GetProperty("id").GetString()==appId ? "app" : "players",
                rules=r.GetProperty("permissions").EnumerateArray().Select(p=>new {
                    target=ulong.Parse(p.GetProperty("id").GetString()!) switch {
                        Guild=>"everyone",Guild-1=>"all channels",Member=>"Member",
                        var id when id==general.Id=>"general",var id when id==room?.Id=>"game-chat",_=>"other"},
                    type=p.GetProperty("type").GetInt32(),allow=p.GetProperty("permission").GetBoolean()
                })})
        };
        var playerReply=await DiscordPlayers.Read(db,status,ct);
        // Retire the previous bot's status line only during explicit channel setup.
        int? statusNotices=null;
        if (room!=null)
        {
            var options=new RequestOptions { CancelToken=ct };
            var recent=await room.GetMessagesAsync(100,options:options).FlattenAsync();
            var notices=recent.Where(m=>OldStatus(guild.CurrentUser.Id,m.Author.Id,m.Source,m.Content)).ToArray();
            statusNotices=notices.Length;
            if (HttpMethods.IsPost(http.Request.Method) && http.Request.Query["probe"]!="true")
                foreach (var notice in notices)
                {
                    if (Channel(guild)?.Id!=room.Id) break;
                    await room.DeleteMessageAsync(notice.Id,options);
                    statusNotices--;
                }
        }
        return Results.Ok(new {channel=room?.Id.ToString(),category=category.Name,below=general.Name,
            directlyBelow=Placed(),generalPosition=general.Position,chatPosition=room?.Position,
            publicRead=room!=null,memberPosting=room!=null,chat.ContentEnabled,
            gameConnected=active.HasValue,serverOffline=presence==GamePresence.Offline,
            playersRegistered,playersAccess,playerListAvailable=playerReply[0]!=DiscordPlayers.Unavailable,presence.Players,
            bot=guild.CurrentUser.Username,botStatus=gateway.PublishedPresence?.Status.ToString(),
            playing=gateway.PublishedPresence?.Playing,presence.Phase,activity=gateway.PublishedPresence?.Text,
            statusNotices,
            mentionsReady,mentionMatch,mentionVerified,chat.lastAvatarStatus,
            canRemove=CanRemove(),canHook=CanHook(),webhookReady=hook!=null,probe,linkedAvatar,authorAndText,avatarAccepted,avatarVisible,
            verified=Placed() && chat.ContentEnabled && CanRemove() && hook!=null && probe!=false});
    }

    internal static string Clean(string? raw,int limit)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var value=Regex.Replace(raw,@"[\p{Cc}\p{Cf}\s]+"," ").Trim().Replace('<','‹').Replace('>','›');
        if(value.Length<=limit) return value;
        return value[..(char.IsHighSurrogate(value[limit-1]) ? limit-1 : limit)]+"…";
    }

    internal Task Receive(SocketMessage msg,NpgsqlDataSource db,ILogger logger,CancellationToken ct)
    {
        if (msg is SocketUserMessage user && user.Source==MessageSource.User && !user.Author.IsBot
            && user.Channel is SocketTextChannel room && room.Name==Name && Channel(room.Guild)?.Id==room.Id
            && user.Author is SocketGuildUser author && author.Roles.Any(r=>r.Id==Member))
        {
            var now=DateTime.UtcNow;
            var queued=Enqueue(user.Id,user.Timestamp.UtcDateTime,new(author.DisplayName,user.CleanContent),now);
            if (queued.HasValue)
                _=CheckOffline(user,room,db,queued.Value,now,logger,ct);
        }
        return Task.CompletedTask;
    }

    // Null means ignore. A recent poll may be the last one before shutdown,
    // so recheck undelivered messages when their delivery window ends.
    internal bool? Enqueue(ulong id,DateTime sent,Line line,DateTime now)
    {
        var text=Clean(line.Text,300);
        if (now-sent>TimeSpan.FromSeconds(10)) return null;
        lock(sync)
        {
            if (id<=newest) return null;
            newest=id;
            if (now-seen>TimeSpan.FromSeconds(10)) return false;
            if (text.Length==0) return null;
            if(inbox.Count>=24) inbox.Dequeue();
            inbox.Enqueue((sent,id,new(Clean(line.Name,48),text)));
            return true;
        }
    }

    internal async Task<bool> ShouldRemove(ulong id,DateTime received,Func<Task<GamePresence>> status)
    {
        // A poll that started before the Discord event may still have collected
        // the message. Check the delivery watermark as well as the poll time.
        bool Pending() { lock(sync) return seen<received && id>lastDelivered; }
        return Pending() && await status()==GamePresence.Offline && Pending();
    }

    async Task CheckOffline(SocketUserMessage message,SocketTextChannel room,NpgsqlDataSource db,
        bool queued,DateTime received,ILogger logger,CancellationToken ct)
    {
        try
        {
            if (queued) await Task.Delay(TimeSpan.FromSeconds(10),ct);
            if (!await ShouldRemove(message.Id,received,()=>GamePresence.Read(db,ct))
                || Channel(room.Guild)?.Id!=room.Id) return;

            var options=new RequestOptions { CancelToken=ct };
            try { await message.DeleteAsync(options); }
            catch (Discord.Net.HttpException e) when (e.HttpCode==System.Net.HttpStatusCode.NotFound) { return; }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Offline chat deletion failed ({Cause})",e.GetType().Name);
            }
            await Notify(message.Author.Id,DateTime.UtcNow,
                () => message.Author.SendMessageAsync("The Arma Reforger server is offline. Your #game-chat message wasn’t delivered to the game. Please resend it when the server is online.",
                    options:options,allowedMentions:AllowedMentions.None));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) { logger.LogWarning("Offline chat check failed ({Cause})",e.GetType().Name); }
    }

    internal async Task Notify(ulong author,DateTime now,Func<Task> direct)
    {
        lock(sync)
        {
            foreach (var id in notices.Where(p=>p.Value<=now).Select(p=>p.Key).ToArray()) notices.Remove(id);
            if (!notices.TryAdd(author,now.AddSeconds(30))) return;
        }
        await direct();
    }

    static Task<RestWebhook?> FindHook(SocketTextChannel room,bool create,CancellationToken ct)
        => OwnedHook(room,HookName,()=>Channel(room.Guild)?.Id==room.Id,create,ct);

    internal static async Task<RestWebhook?> OwnedHook(SocketTextChannel room,string name,Func<bool> valid,bool create,CancellationToken ct)
    {
        if (room.Guild.Id!=Guild || !valid()) return null;
        var options=new RequestOptions { CancelToken=ct };
        bool Owned(RestWebhook h)=>h.Type==WebhookType.Incoming && h.Name==name &&
            h.GuildId==Guild && h.ChannelId==room.Id && h.Creator?.Id==room.Guild.CurrentUser.Id &&
            !string.IsNullOrEmpty(h.Token);
        var hooks=(await room.GetWebhooksAsync(options)).Where(h=>h.Name==name).ToArray();
        if (!valid()) return null;
        if (hooks.Length==0 && create)
        {
            await room.CreateWebhookAsync(name,options:options);
            return await OwnedHook(room,name,valid,false,ct);
        }
        return hooks is [var hook] && Owned(hook) ? hook : null;
    }

    internal static Line Format(Line line,GameChatMentions? directory=null)
    {
        var name=Clean(line.Name,79);
        var (text,users)=GameChatMentions.Render(Clean(line.Text,300),directory);
        return new(name.Length==0 ? "GC Player" : name,text,
            SteamAccounts.ValidId(line.SteamId) ? line.SteamId : null) { MentionIds=users };
    }

    internal static async Task<bool> CheckLinkedAvatar(NpgsqlDataSource db,DiscordRoleGateway gateway,CancellationToken ct)
    {
        // Check a link privately. Never use a player's photo on a synthetic post.
        await using var sample=db.CreateCommand("""
            SELECT s.subject FROM gc.external_identities s
            JOIN gc.external_identities d ON d.user_id=s.user_id AND d.provider='discord'
            WHERE s.provider='steam' AND d.avatar_hash IS NOT NULL LIMIT 1
            """);
        if (await sample.ExecuteScalarAsync(ct) is string steam)
            return await Avatar(steam,db,gateway,ct)!=null;
        return false;
    }

    internal static Task<string?> Avatar(string? steam,NpgsqlDataSource db,DiscordRoleGateway gateway,CancellationToken ct)
        => ResolveAvatar(steam,(id,token)=>SteamAccounts.LinkedDiscordSubject(db,id,token),gateway.ProfileAvatar,ct);

    internal static async Task<string?> ResolveAvatar(string? steam,Func<string,CancellationToken,Task<string?>> linked,
        Func<ulong,CancellationToken,Task<string?>> profile,CancellationToken ct)
    {
        if (!SteamAccounts.ValidId(steam)) return null;
        // Resolve each send afresh so unlinking takes effect on the next message.
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            var subject=await linked(steam!,timeout.Token);
            if (!ulong.TryParse(subject,out var id) || id==0) return null;
            return await profile(id,timeout.Token);
        }
        catch (Exception e) when (!ct.IsCancellationRequested &&
            e is OperationCanceledException or TimeoutException or NpgsqlException or HttpRequestException or Discord.Net.HttpException)
        {
            return null;
        }
    }

    internal static object Payload(Line line,string? avatar=null,string? role=null)
    {
        var post=new Dictionary<string,object> {
            ["username"]=line.Name,["content"]=line.Text,
            ["allowed_mentions"]=new {parse=Array.Empty<string>(),users=line.MentionIds ?? [],roles=role==null ? Array.Empty<string>() : new[]{role}},
            ["flags"]=(int)MessageFlags.SuppressEmbeds
        };
        if (avatar!=null) post["avatar_url"]=avatar;
        return post;
    }

    internal static async Task<(ulong Id,bool Matched,bool HasAvatar,bool UsedAvatar,bool MentionsMatched)> PostLine(IHttpClientFactory clients,RestWebhook hook,Line line,CancellationToken ct,string? avatar,string? role=null,Func<bool>? valid=null)
    {
        using var client=clients.CreateClient("game-chat-webhook");
        if(valid!=null && !valid()) throw new InvalidOperationException("Chat channel changed.");
        var path=$"webhooks/{hook.Id}/{hook.Token}?wait=true";
        using var response=await client.PostAsJsonAsync(path,Payload(line,avatar,role),ct);
        // A rejected image must not drop the text. Never resend an ambiguous result.
        if (avatar!=null && response.StatusCode==System.Net.HttpStatusCode.BadRequest)
            return await PostLine(clients,hook,line,ct,null,role,valid);
        response.EnsureSuccessStatusCode();
        var message=await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        if (message.GetProperty("channel_id").GetString()!=hook.ChannelId.ToString() ||
            message.GetProperty("webhook_id").GetString()!=hook.Id.ToString())
            throw new InvalidOperationException("Unexpected game chat webhook response.");
        return (ulong.Parse(message.GetProperty("id").GetString()!),
            message.GetProperty("author").GetProperty("username").GetString()==line.Name &&
            message.GetProperty("content").GetString()==line.Text,
            message.GetProperty("author").TryGetProperty("avatar",out var image) && !string.IsNullOrEmpty(image.GetString()),
            avatar!=null,
            message.TryGetProperty("mentions",out var mentions) &&
            mentions.EnumerateArray().Select(m=>m.GetProperty("id").GetString()).ToHashSet().SetEquals(line.MentionIds ?? []) &&
            message.GetProperty("mention_roles").EnumerateArray().Select(r=>r.GetString()).ToHashSet().SetEquals(role==null ? [] : [role]) && !message.GetProperty("mention_everyone").GetBoolean());
    }

    internal async Task<Reply> Exchange(Request request,Func<Line,Task> send,DateTime now,CancellationToken ct,
        Func<GameChatMentions?>? members=null)
    {
        await sending.WaitAsync(ct);
        try
        {
            lock(sync)
            {
                if(session!=request.Session || now-seen>TimeSpan.FromSeconds(10)) inbox.Clear();
                if(session==request.Session && last?.Batch==request.Batch) return last;
            }
            // Lobby retries the same batch after a failed request. Resume after
            // each confirmed Discord post even if the second player hit a limit.
            if (sendingSession!=request.Session || sendingBatch!=request.Batch)
            {
                sendingSession=request.Session;
                sendingBatch=request.Batch;
                nextLine=0;
            }
            var directory=request.Messages.Any(m=>m.Text?.Contains('@')==true) ? members?.Invoke() : null;
            for (;nextLine<request.Messages.Length;nextLine++)
            {
                var line=Format(request.Messages[nextLine],directory);
                if (line.Text.Length>0) await send(line);
            }
            lock(sync)
            {
                seen=now;
                session=request.Session;
                var lines=new List<Line>();
                while(lines.Count<4 && inbox.TryDequeue(out var item))
                {
                    if(now-item.Time>TimeSpan.FromSeconds(10)) continue;
                    lines.Add(item.Line);
                    lastDelivered=item.Id;
                }
                return last=new(request.Batch,lines.ToArray());
            }
        }
        finally { sending.Release(); }
    }

    internal async Task<IResult> Handle(HttpContext http,DiscordRoleGateway gateway)
    {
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
        var admin=request.AdminMessages;
        if(request.AdminReceipts is {Length:>32} || admin is {Length:>2} || admin?.Any(x=>x==null || x.Player==Guid.Empty ||
            string.IsNullOrWhiteSpace(x.Name) || string.IsNullOrWhiteSpace(x.Text))==true) return Results.BadRequest();
        var room=Channel(gateway.PollGuild);
        if(room==null || !ContentEnabled)
        {
            // Acknowledge only empty polls. Leave queued deliveries and real batches untouched.
            bool replay;
            lock(sync) replay=session==request.Session && last?.Batch==request.Batch;
            if(!replay && request.Messages.Length==0 && admin is not {Length:>0} && request.AdminReceipts is not {Length:>0})
                return Results.Ok(new {request.Batch,messages=Array.Empty<Line>(),
                    adminMessages=Array.Empty<AdminGameChat.Delivery>(),relayAvailable=false});
            http.Response.Headers.RetryAfter="5";
            return Results.StatusCode(503);
        }
        RestWebhook? hook=null;
        async Task Send(Line line)
        {
            hook ??= await FindHook(room,false,ct) ?? throw new InvalidOperationException("Game chat webhook unavailable.");
            var avatar=await Avatar(line.SteamId,http.RequestServices.GetRequiredService<NpgsqlDataSource>(),gateway,ct);
            var sent=await PostLine(http.RequestServices.GetRequiredService<IHttpClientFactory>(),hook,line,ct,avatar);
            lastAvatarStatus=line.SteamId==null ? "no_steam_id" : avatar==null ? "unresolved" :
                !sent.UsedAvatar ? "image_rejected" : sent.HasAvatar ? "confirmed" : "image_unconfirmed";
        }
        var reply=await Exchange(request,Send,DateTime.UtcNow,ct,()=>GameChatMentions.FromGuild(room.Guild));
        if(admin==null) return Results.Ok(reply);
        var adminMessages=await http.RequestServices.GetRequiredService<AdminGameChat>()
            .Handle(gateway,http.RequestServices.GetRequiredService<NpgsqlDataSource>(),request.Session,request.Batch,admin,request.AdminDirect,request.AdminReceipts,ct);
        return Results.Ok(new {reply.Batch,reply.Messages,adminMessages});
    }
}
