using Discord;
using Discord.WebSocket;
using GC.Infrastructure;
using Npgsql;

namespace GC.Web;

public sealed class DiscordRoleGateway(IConfiguration config, IServiceProvider services,
    ILogger<DiscordRoleGateway> logger) : BackgroundService
{
    internal SocketGuild? PollGuild { get; private set; }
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
        using var client = new DiscordSocketClient(new DiscordSocketConfig {
            GatewayIntents = GatewayIntents.Guilds | GatewayIntents.GuildMembers,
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
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await client.LoginAsync(TokenType.Bot, token);
                await client.StartAsync();
                // Discord.Net handles resumable disconnects. Retry terminal disconnects slowly.
                do { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); }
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
