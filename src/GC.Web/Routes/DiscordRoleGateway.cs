using Discord;
using Discord.WebSocket;
using GC.Infrastructure;
using Npgsql;

namespace GC.Web;

public sealed class DiscordRoleGateway(IConfiguration config, IServiceProvider services,
    ILogger<DiscordRoleGateway> logger) : BackgroundService
{
    internal SocketGuild? PollGuild { get; private set; }
    internal bool ReviewsRegistered { get; private set; }
    private DiscordSocketClient? liveClient;
    internal async Task<string?> ProfileAvatar(ulong id,CancellationToken ct)
    {
        var client=liveClient;
        if (client==null) return null;
        var user=await client.GetUserAsync(id,new RequestOptions { CancelToken=ct, RetryMode=RetryMode.AlwaysFail });
        return user?.GetAvatarUrl(ImageFormat.Png,128)?.Split('?')[0] ?? user?.GetDefaultAvatarUrl();
    }
    internal GamePresence? PublishedPresence { get; private set; }
    private long liveSince;
    internal GameAdminChanges Changes { get; } = new();
    internal bool Connected => Interlocked.Read(ref liveSince) != 0;
    // Only read Discord.Net's in-process guild while the gateway owns a live session.
    // An incomplete member download never establishes that a missing user has left.
    internal DiscordMemberRoles.Observation? LiveMember(string guild, string subject)
    {
        if (PollGuild is not { } current || !Connected || current.Id.ToString()!=guild ||
            !ulong.TryParse(subject,out var id) || id==0 || id.ToString()!=subject) return null;
        var user=current.GetUser(id);
        if (user is null) return current.HasAllMembers ? new(subject,false,[],null,null) : null;
        return new(subject,true,((IGuildUser)user).RoleIds.Where(r=>r!=current.Id)
            .Select(r=>r.ToString()).Order(StringComparer.Ordinal).ToArray(),user.Nickname,user.GlobalName ?? user.Username);
    }

    internal AccountRoles.Role[]? LiveCatalog(string guild)
    {
        if (PollGuild is not { } current || !Connected || current.Id.ToString()!=guild) return null;
        return current.Roles.OrderByDescending(r=>r.Position).ThenBy(r=>r.Id)
            .Select(r=>new AccountRoles.Role(r.Id.ToString(),r.Name,(int)r.Colors.PrimaryColor.RawValue,[])).ToArray();
    }

    public long CatalogVersion => Interlocked.Read(ref catalogVersion);
    private long catalogVersion;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var db = services.GetService<NpgsqlDataSource>();
        var token = config["Discord:BotToken"];
        if (db is null || string.IsNullOrWhiteSpace(token) || !ulong.TryParse(config["Discord:GuildId"], out var guildId)) return;
        var chat=services.GetRequiredService<GameChat>();
        var server=WebMissionLaunch.Server(config);
        var intents=GatewayIntents.Guilds | GatewayIntents.GuildMembers;
        try
        {
            if (guildId==GameChat.Guild && await chat.CheckIntent(services.GetRequiredService<IHttpClientFactory>(),token,stoppingToken))
                intents |= GatewayIntents.GuildMessages | GatewayIntents.MessageContent;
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
                services.GetService<RoleReconciliation>()?.Request();
            }
            return Task.CompletedTask;
        }
        Task State(bool available)
        {
            services.GetService<DiscordDeveloperAccess>()?.InvalidateAll();
            PublishedPresence = null;
            liveClient = available ? client : null;
            PollGuild = available ? client.GetGuild(guildId) : null;
            Interlocked.Exchange(ref liveSince, available ? DateTime.UtcNow.Ticks : 0);
            Interlocked.Increment(ref catalogVersion);
            if (available)
            {
                Changes.Invalidate();
                services.GetService<RoleReconciliation>()?.Request();
            }
            return Task.CompletedTask;
        }
        var reconciliation=services.GetRequiredService<RoleReconciliation>();
        Task Save(ulong guild, ulong user, bool member, IEnumerable<ulong> roles, string? nickname, string? accountName)
        {
            if (guild != guildId) return Task.CompletedTask;
            var assigned=roles.Where(id=>id!=guild).Select(id=>id.ToString()).ToHashSet(StringComparer.Ordinal);
            services.GetService<DiscordDeveloperAccess>()?.Invalidate(user.ToString());
            Changes.MemberChanged(user.ToString(),assigned);
            reconciliation.Observe(new(user.ToString(),member,assigned.Order(StringComparer.Ordinal).ToArray(),nickname,accountName));
            return Task.CompletedTask;
        }
        var polls = new DiscordPolls(db, client, guildId, logger, stoppingToken);
        new DiscordReviews(db, services.GetRequiredService<MediaStore>(), guildId, logger, stoppingToken).Listen(client);
        services.GetRequiredService<MediaCommands>().Listen(client,stoppingToken);
        var adminChat=services.GetRequiredService<AdminGameChat>();
        client.MessageReceived += message => adminChat.Receive(message,db,stoppingToken);
        client.MessageReceived += message => chat.Receive(message,db,logger,stoppingToken);
        client.SlashCommandExecuted += polls.Slash;
        client.SlashCommandExecuted += command =>
        {
            if (command.GuildId == GameChat.Guild && guildId == GameChat.Guild && command.CommandName == DiscordPlayers.Name)
                _ = DiscordPlayers.Reply(command, db, chat.ActiveSession(DateTime.UtcNow), logger, stoppingToken);
            return Task.CompletedTask;
        };
        client.MessageCommandExecuted += polls.Menu;
        client.GuildAvailable += g => g.Id == guildId ? State(true) : Task.CompletedTask;
        client.GuildMembersDownloaded += g =>
        {
            if (g.Id == guildId) services.GetService<RoleReconciliation>()?.Request();
            return Task.CompletedTask;
        };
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
        var nextRegistration=DateTime.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await client.LoginAsync(TokenType.Bot, token);
                await client.StartAsync();
                // Discord.Net handles resumable disconnects. Retry terminal disconnects slowly.
                do
                {
                    if (Connected)
                    {
                        if (PollGuild is {Id:GameChat.Guild} gc && DateTime.UtcNow >= nextRegistration)
                        {
                            try
                            {
                                await DiscordPlayers.Register(gc);
                                ReviewsRegistered=true;
                                nextRegistration=DateTime.MaxValue;
                            }
                            catch (Exception e)
                            {
                                nextRegistration=DateTime.UtcNow.AddMinutes(2);
                                logger.LogWarning("Discord command registration failed ({Cause})",e.GetType().Name);
                            }
                        }
                        if (PollGuild is { HasAllMembers:false } guild &&
                            download.IsCompleted && DateTime.UtcNow>=nextDownload)
                        {
                            nextDownload=DateTime.UtcNow.AddMinutes(2);
                            download=DownloadChatMembers(guild);
                        }
                        var session = Interlocked.Read(ref liveSince);
                        GamePresence next;
                        try { next = await GamePresence.ForDiscord(db,server,stoppingToken,chat.ActiveSession(DateTime.UtcNow)); }
                        catch (Exception e) when (!stoppingToken.IsCancellationRequested)
                        {
                            logger.LogWarning("Game status read failed ({Cause})",e.GetType().Name);
                            next = GamePresence.Unknown;
                        }
                        if (next != PublishedPresence && session == Interlocked.Read(ref liveSince))
                        {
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
                    }
                    await Task.Delay(TimeSpan.FromSeconds(5),stoppingToken);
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
