using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using GC.Infrastructure;
using Npgsql;

namespace GC.Web;

// A display snapshot only. Protected routes still enforce AdministratorHandler.
public sealed class AccountRoles(IConfiguration configuration, IHttpClientFactory clients, DiscordRoleGateway gateway)
{
    public sealed record Role(string Id, string Name, int Color, string[] Access);
    public sealed record Snapshot(string Status, Role[] Roles, DateTime? ChangedAt = null, string? Detail = null, string? DisplayName = null, bool Cached = false);
    private static Snapshot Unavailable(string detail) => new("unavailable", [], Detail: detail);

    private readonly SemaphoreSlim[] memberGates = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1)).ToArray();
    private readonly SemaphoreSlim catalogGate = new(1);
    private Role[] catalog = [];
    private string? catalogGuild;
    private long catalogVersion = -1;
    private DateTime catalogUntil;
    private long retryAfterTicks;

    // Directory badges can use a bounded last-known snapshot while the bot reconnects.
    // AdministratorHandler and game permissions use separate live checks.
    internal DateTime FreshSince => DateTime.UtcNow.AddDays(-1);

    private async Task<Snapshot> Present(DiscordMemberRoles.Membership membership,Role[] roles,bool cached,CancellationToken token)
    {
        if (!membership.Member) return new("not_member",[],membership.ChangedAt,DisplayName:membership.DisplayName,Cached:cached);
        var assigned=membership.RoleIds.ToHashSet();
        var readers=await AdminMenuIds(token,roles);
        var eventManagers=await EventManagerIds(false,token,roles);
        var access=SiteNavigation.Pages.Where(p=>p.Policy==AdminMenuRequirement.Policy).Select(p=>p.Label).ToArray();
        var assignedRoles=roles.Where(r=>assigned.Contains(r.Id))
            .Select(r=>r with { Access=[.. (readers.Contains(r.Id) ? access : Array.Empty<string>()),
                .. (eventManagers.Contains(r.Id) ? new[] { "Manage events" } : Array.Empty<string>())] }).ToArray();
        return new("ok",assignedRoles,membership.ChangedAt,DisplayName:membership.DisplayName,Cached:cached);
    }

    // No Discord HTTP call on sign-in or first paint. A missing cache is a normal cold start.
    internal async Task<Snapshot?> Display(NpgsqlDataSource db,string subject,CancellationToken token)
    {
        if (configuration["Discord:GuildId"] is not { Length:>0 } guild) return null;
        try
        {
            var saved=await DiscordMemberRoles.Read(db,guild,subject,FreshSince,token);
            var live=gateway.LiveMember(guild,subject);
            var roles=gateway.LiveCatalog(guild);
            if (live is not null && roles is not null)
            {
                if (saved is null || saved.Member!=live.Member || !saved.RoleIds.SequenceEqual(live.Roles))
                    saved=new(live.Member,live.Roles,saved is null ? null : DateTime.UtcNow,saved?.DisplayName ?? "");
                return await Present(saved,roles,false,token);
            }
            if (saved is null) return null;
            roles ??= await RoleReconciliation.Catalog(db,guild,token);
            if (roles is null && saved.RoleIds.Length!=0) return null;
            return await Present(saved,roles??[],true,token);
        }
        catch(Exception e) when (e is NpgsqlException or TimeoutException or JsonException) { return null; }
    }

    public async Task<Snapshot> Read(NpgsqlDataSource db, string subject, CancellationToken token, bool force = false)
    {
        var guild = configuration["Discord:GuildId"];
        var credential = configuration["Discord:BotToken"];
        if (!ulong.TryParse(guild, out var guildId) || guildId == 0)
            return Unavailable("The website needs a valid Discord server ID (Discord:GuildId).");
        if (string.IsNullOrWhiteSpace(credential))
            return Unavailable("The Discord bot token is missing from the website configuration (Discord:BotToken).");
        var gate = memberGates[(int)((uint)subject.GetHashCode() % memberGates.Length)];
        await gate.WaitAsync(token);
        try
        {
            if (!force && await Display(db,subject,token) is { } snapshot) return snapshot;
            var observed = DateTime.UtcNow;
            var membership = force ? null : await DiscordMemberRoles.Read(db,guild,subject,FreshSince,token);
            if (membership is null)
            {
                using var member = await Fetch($"guilds/{guild}/members/{subject}", credential, token);
                if (member is not null && member.RootElement.GetProperty("user").GetProperty("id").GetString() != subject)
                    throw new InvalidDataException("Unexpected member identity.");
                var ids = member?.RootElement.GetProperty("roles").EnumerateArray().Select(r => r.GetString()!).ToArray() ?? [];
                var user = member?.RootElement.GetProperty("user");
                var nickname = member is not null && member.RootElement.TryGetProperty("nick", out var nick) ? nick.GetString() : null;
                var globalName = user is {} u && u.TryGetProperty("global_name", out var global) ? global.GetString() : null;
                await DiscordMemberRoles.Save(db, guild, subject, member is not null, ids, observed, token, nickname, globalName ?? user?.GetProperty("username").GetString());
                membership = await DiscordMemberRoles.Read(db, guild, subject, DateTime.UnixEpoch, token);
            }
            if (membership is null) return Unavailable("Your linked Discord membership could not be saved. Try again.");
            var roles = membership.RoleIds.Length==0 ? [] : await Catalog(guild, credential, token, force);
            if (roles.Length!=0) await RoleReconciliation.StoreCatalog(db,guild,roles,observed,token);
            return await Present(membership,roles,false,token);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException
            or InvalidOperationException or KeyNotFoundException or IOException or InvalidDataException or FormatException)
        {
            token.ThrowIfCancellationRequested();
            return Unavailable(error switch
            {
                HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } => "Discord rejected the website’s bot token.",
                HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.NotFound } =>
                    "The Discord bot cannot access the configured server. Check the server ID and bot membership.",
                HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => "Discord has asked the website to wait. Try again shortly.",
                OperationCanceledException => "Discord took too long to respond. Try again.",
                HttpRequestException => "The website could not reach the Discord roles service. Try again.",
                _ => "The website could not read the role data returned by Discord."
            });
        }
        finally { gate.Release(); }
    }

    internal async Task<string> CheckMemberRole(CancellationToken token)
    {
        var guild = configuration["Discord:GuildId"];
        if (!ulong.TryParse(guild, out var id) || id == 0) return "missing_guild";
        var credential = configuration["Discord:BotToken"];
        if (string.IsNullOrWhiteSpace(credential)) return "missing_bot_token";
        Role[] catalog;
        try { catalog = await Catalog(guild!, credential, token); }
        catch (HttpRequestException e) { return e.StatusCode is {} code ? $"discord_{(int)code}" : "discord_unreachable"; }
        var configured = configuration["Discord:MemberRoleId"];
        var matches = string.IsNullOrEmpty(configured)
            ? catalog.Count(role => role.Name.Trim().Equals("Member", StringComparison.OrdinalIgnoreCase))
            : catalog.Count(role => role.Id == configured);
        return matches == 1 ? "verified" : "missing_or_ambiguous_role";
    }

    internal Task<string[]> SessionReadIds(CancellationToken token)
    {
        var memberId=configuration["Discord:MemberRoleId"];
        var ids = new List<string?> { memberId };
        var names = new List<string>();
        if (string.IsNullOrWhiteSpace(memberId)) names.Add("Member");
        AddSessionStaffRoles(ids,names);
        if (configuration["Discord:StaffRoleId"] is { Length: > 0 } staff) ids.Add(staff);
        else names.Add("Staff");
        return ResolveRoleIds(ids,names.ToArray(),false,token);
    }

    internal Task<string[]> AdministratorIds(bool fresh, CancellationToken token, Role[]? knownRoles = null)
    {
        var names = new List<string>();
        var admin = configuration["Discord:AdminRoleId"];
        var developer = configuration["Discord:DeveloperRoleId"];
        if (string.IsNullOrWhiteSpace(admin)) names.Add("Admin");
        if (string.IsNullOrWhiteSpace(developer)) names.Add("Developer");
        return ResolveRoleIds([admin, developer], names.ToArray(), fresh, token, knownRoles);
    }

    internal sealed record LobbyRoles(string? Admin, string? Member, int? NewGuyColor, bool CatalogAvailable, Role? ArmaGm,
        int? MemberColor, int? VoterColor);

    internal async Task<LobbyRoles> Lobby(CancellationToken token,NpgsqlDataSource? displayOnly=null)
    {
        var admin = configuration["GameAdmin:DiscordRoleId"];
        var member = configuration["Discord:MemberRoleId"];
        var guild = configuration["Discord:GuildId"];
        var credential = configuration["Discord:BotToken"];
        Role[] roles = [];
        if (!string.IsNullOrWhiteSpace(guild) && !string.IsNullOrWhiteSpace(credential))
        {
            try
            {
                roles=displayOnly==null ? await Catalog(guild,credential,token)
                    : gateway.LiveCatalog(guild) ?? await RoleReconciliation.Catalog(displayOnly,guild,token) ?? [];
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException
                or InvalidDataException or IOException or InvalidOperationException or KeyNotFoundException or FormatException)
            {
                token.ThrowIfCancellationRequested();
            }
        }
        string? Resolve(string? pin, string name)
        {
            if (!string.IsNullOrWhiteSpace(pin))
                return ulong.TryParse(pin, out var id) && id != 0 ? pin : null;
            var matches = roles.Where(r => r.Name.Trim().Equals(name,StringComparison.OrdinalIgnoreCase)).ToArray();
            return matches.Length == 1 ? matches[0].Id : null;
        }
        // Only the swatch comes from New Guy. Never use its assignment to classify a player.
        var colors = roles.Where(r => r.Name.Trim().Equals("New Guy",StringComparison.OrdinalIgnoreCase))
            .Select(r => r.Color).ToArray();
        var memberId = Resolve(member,"Member");
        var memberRole = roles.FirstOrDefault(r=>r.Id==memberId);
        var voterId = Resolve(null,"Voter");
        // The game admin permission can be configured independently of the Discord GM badge.
        var gmId = Resolve(configuration["Discord:GameMasterRoleId"],"Arma GM");
        return new(Resolve(admin,"Arma GM"), memberRole?.Id,
            colors is [> 0 and <= 0xFFFFFF] ? colors[0] : null, roles.Length > 0, roles.FirstOrDefault(r=>r.Id==gmId),
            memberRole?.Color, roles.FirstOrDefault(r=>r.Id==voterId)?.Color);
    }

    public Task<string[]> ReportWriterIds(bool fresh, CancellationToken token,Role[]? knownRoles=null)
    {
        var ids = new List<string?>();
        var names = new List<string>();
        AddSessionStaffRoles(ids,names);
        return ResolveRoleIds(ids,names.ToArray(),fresh,token,knownRoles);
    }

    private void AddSessionStaffRoles(List<string?> ids, List<string> names)
    {
        if (configuration["Discord:GameMasterRoleId"] is { Length: > 0 } gm) ids.Add(gm);
        else names.Add("Arma GM");
        var admin = configuration["Discord:AdminRoleId"];
        var developer = configuration["Discord:DeveloperRoleId"];
        if (string.IsNullOrWhiteSpace(admin)) names.Add("Admin");
        if (string.IsNullOrWhiteSpace(developer)) names.Add("Developer");
        ids.Add(admin);
        ids.Add(developer);
    }

    internal Task<string[]> EventManagerIds(bool fresh, CancellationToken token, Role[]? knownRoles = null)
    {
        var ids = new List<string?>();
        var names = new List<string>();
        AddEventStaffRoles(ids, names);
        return ResolveRoleIds(ids, names.ToArray(), fresh, token, knownRoles);
    }

    internal Task<string[]> MediaModeratorIds(bool fresh, CancellationToken token)
    {
        var ids = new List<string?>();
        var names = new List<string>();
        AddEventStaffRoles(ids, names);
        if (configuration["Discord:StaffRoleId"] is { Length: > 0 } staff) ids.Add(staff);
        else names.Add("Staff");
        return ResolveRoleIds(ids, names.ToArray(), fresh, token);
    }

    private void AddEventStaffRoles(List<string?> ids, List<string> names)
    {
        void AddRole(string setting, params string[] aliases)
        {
            if (configuration[setting] is { Length: > 0 } id) ids.Add(id);
            else names.AddRange(aliases);
        }
        AddRole("Discord:DeveloperRoleId", "Developer");
        AddRole("Discord:AdminRoleId", "Admin");
        AddRole("Discord:GameMasterRoleId", "Game Master", "Game Masters", "Arma GM");
        AddRole("Discord:PublicRelationsRoleId", "Public Relations", "PR");
    }

    internal Task<string[]> AdminMenuIds(CancellationToken token,Role[]? knownRoles=null)
    {
        var ids = new List<string?>();
        var names = new List<string>();
        foreach(var role in new[]{"Staff","Admin","GameMaster"})
        {
            if(configuration[$"Discord:{role}RoleId"] is { Length: > 0 } id) ids.Add(id);
            else names.Add(role=="GameMaster"?"Arma GM":role);
        }
        return ResolveRoleIds(ids,names.ToArray(),false,token,knownRoles);
    }

    internal Task<string[]> ReportReaderIds(CancellationToken token,Role[]? knownRoles=null,bool fresh=false)
    {
        var ids = new List<string?>();
        var names = new List<string>();
        AddSessionStaffRoles(ids,names);
        if (configuration["Discord:StaffRoleId"] is { Length: > 0 } staff) ids.Add(staff);
        else names.Add("Staff");
        return ResolveRoleIds(ids,names.ToArray(),fresh,token,knownRoles);
    }

    private async Task<string[]> ResolveRoleIds(List<string?> ids,string[] names,bool fresh,CancellationToken token,Role[]? knownRoles=null)
    {
        if(names.Length>0 && configuration["Discord:GuildId"] is { Length: >0 } guild && configuration["Discord:BotToken"] is { Length: >0 } credential)
        {
            try
            {
                var roles=knownRoles ?? await Catalog(guild,credential,token,fresh);
                ids.AddRange(roles.Where(r=>names.Contains(r.Name.Trim(),StringComparer.OrdinalIgnoreCase)).GroupBy(r=>r.Name.Trim(),StringComparer.OrdinalIgnoreCase)
                    .Where(group=>group.Count()==1).Select(group=>group.Single().Id));
            }
            catch(Exception error) when(error is HttpRequestException or OperationCanceledException or JsonException
                or InvalidDataException or IOException or InvalidOperationException or KeyNotFoundException or FormatException)
            {
                token.ThrowIfCancellationRequested();
            }
        }
        return ids.OfType<string>().ToArray();
    }

    private async Task<Role[]> Catalog(string guild, string credential, CancellationToken token, bool fresh=false)
    {
        await catalogGate.WaitAsync(token);
        try
        {
            var version = gateway.CatalogVersion;
            if (!fresh && gateway.LiveCatalog(guild) is { Length:>0 } live) return live;
            if (!fresh && catalogGuild==guild && catalogVersion == version && catalogUntil > DateTime.UtcNow) return catalog;
            using var document = await Fetch($"guilds/{guild}/roles", credential, token)
                ?? throw new InvalidDataException("Role catalog unavailable.");
            catalog = document.RootElement.EnumerateArray().OrderByDescending(r => r.GetProperty("position").GetInt32())
                .ThenBy(r => ulong.Parse(r.GetProperty("id").GetString()!, System.Globalization.CultureInfo.InvariantCulture))
                .Select(r => new Role(r.GetProperty("id").GetString()!, r.GetProperty("name").GetString()!,
                    r.GetProperty("color").GetInt32(), []))
                .ToArray();
            catalogGuild=guild;
            catalogVersion = version;
            catalogUntil = DateTime.UtcNow.AddMinutes(1);
            return catalog;
        }
        finally { catalogGate.Release(); }
    }

    private async Task<JsonDocument?> Fetch(string path, string credential, CancellationToken token)
    {
        if (Interlocked.Read(ref retryAfterTicks) > DateTime.UtcNow.Ticks) throw new HttpRequestException("Discord rate limit.", null, HttpStatusCode.TooManyRequests);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://discord.com/api/v10/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bot", credential);
        using var client = clients.CreateClient("discord-roles");
        client.MaxResponseContentBufferSize = 512 * 1024;
        using var response = await client.SendAsync(request, token);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            using var error = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
            if (error.RootElement.GetProperty("code").GetInt32() is 10007 or 10013) return null;
        }
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var delay = response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromSeconds(30);
            Interlocked.Exchange(ref retryAfterTicks, DateTime.UtcNow.AddSeconds(Math.Clamp(delay.TotalSeconds, 1, 3600)).Ticks);
        }
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
    }

    public static void Map(WebApplication app) => app.MapGet("/api/account/roles", async Task<IResult>
        (HttpContext context, AccountRoles roles) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id)) return Results.Unauthorized();
        var database = context.RequestServices.GetService<NpgsqlDataSource>();
        if (database is null) return Results.StatusCode(503);
        var discord = await Accounts.DiscordIdentity(database, id, context.RequestAborted);
        if (discord is null) return Results.Unauthorized();
        return Results.Ok(await roles.Read(database, discord.Value.Subject, context.RequestAborted));
    }).RequireAuthorization();
}
