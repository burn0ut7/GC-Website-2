using Discord;
using Discord.WebSocket;
using GC.Infrastructure;
using Npgsql;

namespace GC.Web;

public sealed class DiscordRoleGateway(IConfiguration config, IServiceProvider services,
    ILogger<DiscordRoleGateway> logger) : BackgroundService
{
    internal SocketGuild? PollGuild { get; private set; }
    private DiscordSocketClient? liveClient;
    internal async Task<string?> ProfileAvatar(ulong id,CancellationToken ct)
    {
        var client=liveClient;
        if (client==null) return null;
        var user=await client.GetUserAsync(id,new RequestOptions { CancelToken=ct, RetryMode=RetryMode.AlwaysFail });
        return user?.GetAvatarUrl(ImageFormat.Png,128)?.Split('?')[0] ?? user?.GetDefaultAvatarUrl();
    }
    internal GamePresence? PublishedPresence { get; private set; }
    internal GameChatStatus ChatStatus { get; } = new();
    private long liveSince;
    internal GameAdminChanges Changes { get; } = new();
    internal bool Connected => Interlocked.Read(ref liveSince) != 0;
    public DateTime FreshSince(DateTime now)
    {
        var ticks = Interlocked.Read(ref liveSince);
        return ticks == 0 ? now.AddSeconds(-30) : new DateTime(Math.Max(ticks, now.AddMinutes(-30).Ticks), DateTimeKind.Utc);
    }

    public long CatalogVersion => Interlocked.Read(ref catalogVersion);
    private long catalogVersion;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var db = services.GetService<NpgsqlDataSource>();
        var token = config["Discord:BotToken"];
        if (db is null || string.IsNullOrWhiteSpace(token) || !ulong.TryParse(config["Discord:GuildId"], out var guildId)) return;
        var chat=services.GetRequiredService<GameChat>();
        var intents=GatewayIntents.Guilds | GatewayIntents.GuildMembers;
        try
        {
            if (guildId==GameChat.Guild && await chat.CheckIntent(services.GetRequiredService<IHttpClientFactory>(),token,stoppingToken))
                intents |= GatewayIntents.GuildMessages | GatewayIntents.MessageContent | GatewayIntents.GuildMessageTyping;
        }
        catch(Exception e) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning("Discord chat intent check failed ({Cause})",e.GetType().Name);
        }
        using var client = new DiscordSocketClient(new DiscordSocketConfig {
            GatewayIntents = intents,
            AlwaysDownloadUsers = false, MessageCacheSize = 0
        });
        bool Relevant(SocketRole role) => role.Id.ToString() == config["GameAdmin:DiscordRoleId"]
            || role.Id.ToString() == config["Discord:MemberRoleId"]
            || role.Name.Trim().Equals("Arma GM", StringComparison.OrdinalIgnoreCase)
            || role.Name.Trim().Equals("Member", StringComparison.OrdinalIgnoreCase)
            || role.Name.Trim().Equals("New Guy", StringComparison.OrdinalIgnoreCase);
        Task Catalog(SocketRole role, SocketRole? previous)
        {
            if (role.Guild.Id == guildId)
            {
                Interlocked.Increment(ref catalogVersion);
                if (Relevant(role) || (previous != null && Relevant(previous))) Changes.Invalidate();
            }
            return Task.CompletedTask;
        }
        Task State(bool available)
        {
            PublishedPresence = null;
            liveClient = available ? client : null;
            PollGuild = available ? client.GetGuild(guildId) : null;
            Interlocked.Exchange(ref liveSince, available ? DateTime.UtcNow.Ticks : 0);
            Interlocked.Increment(ref catalogVersion);
            if (available) Changes.Invalidate();
            return Task.CompletedTask;
        }
        async Task Save(ulong guild, ulong user, bool member, IEnumerable<ulong> roles, string? nickname, string? accountName)
        {
            if (guild != guildId) return;
            var assigned = roles.Select(id => id.ToString()).ToHashSet(StringComparer.Ordinal);
            Changes.MemberChanged(user.ToString(), assigned);
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                await DiscordMemberRoles.Save(db, guild.ToString(), user.ToString(), member,
                    assigned, DateTime.UtcNow, deadline.Token, nickname, accountName);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                // Reconcile missed updates on the next display read.
                Interlocked.Exchange(ref liveSince, DateTime.UtcNow.Ticks);
                logger.LogWarning("Discord role update could not be saved ({Cause}).", e.GetType().Name);
            }
        }
        var polls = new DiscordPolls(db, client, guildId, logger, stoppingToken);
        var adminChat=services.GetRequiredService<AdminGameChat>();
        client.MessageReceived += message => adminChat.Receive(message,db,stoppingToken);
        client.MessageReceived += message => chat.Receive(message,db,logger,stoppingToken);
        client.UserIsTyping += (_,channel) => ChatStatus.Typing(channel.Id,PollGuild);
        client.SlashCommandExecuted += polls.Slash;
        client.MessageCommandExecuted += polls.Menu;
        client.GuildAvailable += g => g.Id == guildId ? State(true) : Task.CompletedTask;
        client.GuildUnavailable += g => g.Id == guildId ? State(false) : Task.CompletedTask;
        client.Disconnected += _ => State(false);
        client.RoleCreated += role => Catalog(role, null);
        client.RoleUpdated += (previous, role) => Catalog(role, previous);
        client.RoleDeleted += role => Catalog(role, null);
        client.UserJoined += u => Save(u.Guild.Id, u.Id, true, ((IGuildUser)u).RoleIds, u.Nickname, u.GlobalName ?? u.Username);
        client.UserLeft += (g,u) => Save(g.Id, u.Id, false, [], null, null);
        client.GuildMemberUpdated += (_,u) => Save(u.Guild.Id, u.Id, true,
            ((IGuildUser)u).RoleIds, u.Nickname, u.GlobalName ?? u.Username);
        // A partial cache could make a shared nickname appear unique. Request only
        // the GC guild, outside the gateway event handler that processes chunks.
        async Task DownloadChatMembers(SocketGuild guild)
        {
            try { await guild.DownloadUsersAsync(); }
            catch (Exception e)
            {
                logger.LogWarning("Game chat member download failed ({Cause})",e.GetType().Name);
            }
        }
        Task download=Task.CompletedTask;
        var nextDownload=DateTime.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await client.LoginAsync(TokenType.Bot, token);
                await client.StartAsync();
                var startedTyping=false;
                var nextActivity=DateTime.MinValue;
                // Discord.Net handles resumable disconnects. Retry terminal disconnects slowly.
                do
                {
                    if (Connected)
                    {
                        if (chat.ContentEnabled && PollGuild is {Id:GameChat.Guild,HasAllMembers:false} guild &&
                            download.IsCompleted && DateTime.UtcNow>=nextDownload)
                        {
                            nextDownload=DateTime.UtcNow.AddMinutes(2);
                            download=DownloadChatMembers(guild);
                        }
                        var session = Interlocked.Read(ref liveSince);
                        GamePresence next;
                        try { next = await GamePresence.Read(db,stoppingToken,chat.ActiveSession(DateTime.UtcNow)); }
                        catch (Exception e) when (!stoppingToken.IsCancellationRequested)
                        {
                            logger.LogWarning("Game status read failed ({Cause})",e.GetType().Name);
                            next = GamePresence.Unknown;
                        }
                        if (next != PublishedPresence && session == Interlocked.Read(ref liveSince) && DateTime.UtcNow>=nextActivity)
                        {
                            nextActivity=DateTime.UtcNow.AddSeconds(10);
                            try
                            {
                                await next.Publish(client,PublishedPresence);
                                if (session == Interlocked.Read(ref liveSince)) PublishedPresence = next;
                            }
                            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
                            {
                                PublishedPresence = null;
                                logger.LogWarning("Discord presence update failed ({Cause})",e.GetType().Name);
                            }
                        }
                        if (chat.ContentEnabled && session==Interlocked.Read(ref liveSince) && GameChat.Channel(PollGuild) is {} room)
                        {
                            try
                            {
                                var text=GameChatStatus.Format(next,chat.ActiveSession(DateTime.UtcNow));
                                await ChatStatus.Update(room,text,startedTyping,stoppingToken);
                            }
                            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
                            {
                                logger.LogWarning("Discord game-chat status update failed ({Cause})",e.GetType().Name);
                            }
                        }
                    }
                    startedTyping=await ChatStatus.Wait(stoppingToken);
                }
                while (client.ConnectionState != ConnectionState.Disconnected);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                logger.LogWarning("Discord role listener unavailable ({Cause}). Check bot credentials and Server Members Intent.", e.GetType().Name);
            }
            finally { await State(false); await client.StopAsync(); }
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }
    }
}
