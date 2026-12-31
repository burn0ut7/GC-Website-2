using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using GC.Infrastructure;
using Npgsql;

namespace GC.Web;

public sealed class PlaytimeRoles(IConfiguration config, IServiceProvider services, IHttpClientFactory clients,
    ILogger<PlaytimeRoles> log) : BackgroundService
{
    private const int Purple = 0x9B59B6;
    public record Report(string Status, DateTime CheckedAt, int Candidates = 0, int Changes = 0, int Failures = 0);
    public Report Latest { get; private set; } = new("waiting", DateTime.UtcNow);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var guild = config["Discord:GuildId"];
        var credential = config["Discord:BotToken"];
        if (services.GetService<NpgsqlDataSource>() is not {} db || !ulong.TryParse(guild, out var id) || id == 0 ||
            string.IsNullOrWhiteSpace(credential) || !config.GetValue("Discord:PlaytimeRolesEnabled",
                guild == config["Deployment:DiscordGuildId"])) return;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var client = clients.CreateClient("discord-roles");
                client.BaseAddress = new Uri($"https://discord.com/api/v10/guilds/{id}/");
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bot", credential);
                Latest = await Reconcile(db, client, guild!, ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                Latest = new(Failure(e), DateTime.UtcNow);
                log.LogWarning("Playtime role sync failed ({Status})", Latest.Status);
            }
            await Task.Delay(TimeSpan.FromMinutes(5), ct);
        }
    }

    private static string Failure(Exception e) => e switch
    {
        HttpRequestException { StatusCode: {} code } => $"discord_{(int)code}",
        PostgresException p => "postgres_" + p.SqlState,
        _ => e.GetType().Name
    };

    private sealed record Candidate(string Subject, string? Steam, bool Promote, bool Vote, bool Tracked);

    private static async Task<List<Candidate>> Candidates(NpgsqlConnection connection, string guild, string voter, CancellationToken ct)
    {
        await using var query = new NpgsqlCommand("""
            WITH times AS (
                SELECT d.subject,s.subject AS steam,
                    (SELECT sum(upper(m)-lower(m)) >= interval '20 hours'
                     FROM unnest(p.periods * tstzmultirange(tstzrange(NULL,now()))) m) AS promote,
                    (SELECT sum(upper(v)-lower(v)) >= interval '3 hours'
                     FROM unnest(p.voting_periods * tstzmultirange(tstzrange(now()-interval '720 hours',now()))) v) AS vote
                FROM gc.eligible_play p
                JOIN gc.external_identities s ON s.provider='steam' AND s.subject=p.steam_id
                JOIN gc.external_identities d ON d.provider='discord' AND d.user_id=s.user_id
            ), tracked AS (
                SELECT subject FROM gc.playtime_awards WHERE guild_id=$1 AND voter_tracked
                UNION SELECT subject FROM gc.discord_member_roles WHERE guild_id=$1 AND member AND $2=ANY(role_ids)
            )
            SELECT subject,steam,coalesce(promote,false) AND NOT coalesce(member_done,false),
                   coalesce(vote,false),t.subject IS NOT NULL
            FROM times FULL JOIN tracked t USING(subject)
            LEFT JOIN (SELECT subject,member_done FROM gc.playtime_awards WHERE guild_id=$1) a USING(subject)
            WHERE vote OR (promote AND NOT coalesce(member_done,false)) OR t.subject IS NOT NULL
            ORDER BY subject
            """,connection);
        query.Parameters.AddWithValue(guild);
        query.Parameters.AddWithValue(voter);
        var result = new List<Candidate>();
        await using var reader = await query.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new(reader.GetString(0),reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetBoolean(2),reader.GetBoolean(3),reader.GetBoolean(4)));
        return result;
    }

    private static async Task Save(NpgsqlConnection connection, string guild, string subject, bool done, bool tracked, CancellationToken ct)
    {
        await using var save = new NpgsqlCommand("""
            INSERT INTO gc.playtime_awards AS a(guild_id,subject,member_done,voter_tracked) VALUES($1,$2,$3,$4)
            ON CONFLICT (guild_id,subject) DO UPDATE SET member_done=a.member_done OR excluded.member_done,
                voter_tracked=excluded.voter_tracked
            """,connection);
        save.Parameters.AddWithValue(guild);
        save.Parameters.AddWithValue(subject);
        save.Parameters.AddWithValue(done);
        save.Parameters.AddWithValue(tracked);
        await save.ExecuteNonQueryAsync(ct);
    }

    internal async Task<Report> Reconcile(NpgsqlDataSource db, HttpClient client, string guild, CancellationToken ct)
    {
        // Serialize overlapping IIS instances. Npgsql resets session locks on pool return.
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var gate = new NpgsqlCommand("SELECT pg_try_advisory_lock(714824141)",connection);
        if (await gate.ExecuteScalarAsync(ct) is not true) return new("busy",DateTime.UtcNow);
        try { return await Run(connection, db, client, guild, ct); }
        finally
        {
            await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock(714824141)",connection);
            await release.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    private async Task<Report> Run(NpgsqlConnection connection, NpgsqlDataSource db, HttpClient client, string guild, CancellationToken ct)
    {
        using var catalog = await client.GetFromJsonAsync<JsonDocument>("roles",ct);
        var roles = catalog!.RootElement.EnumerateArray().ToArray();
        static string Id(JsonElement r) => r.GetProperty("id").GetString()!;
        static bool Named(JsonElement r,string name) =>
            string.Equals(r.GetProperty("name").GetString()?.Trim(),name,StringComparison.OrdinalIgnoreCase);
        var pin = config["Discord:MemberRoleId"];
        var members = roles.Where(r => string.IsNullOrWhiteSpace(pin) ? Named(r,"Member") : Id(r)==pin).ToArray();
        if (members.Length != 1 || Id(members[0]) == guild || members[0].GetProperty("managed").GetBoolean())
            return new("member_unavailable",DateTime.UtcNow);
        var member = Id(members[0]);
        await using var lookup = new NpgsqlCommand("SELECT voter_id FROM gc.playtime_roles WHERE guild_id=$1",connection);
        lookup.Parameters.AddWithValue(guild);
        var voter = await lookup.ExecuteScalarAsync(ct) as string;
        if (voter is null)
        {
            // Never adopt an unrelated Discord role by name.
            if (roles.Any(r => Named(r,"Voter"))) return new("voter_name_in_use",DateTime.UtcNow);
            using var created = await client.PostAsJsonAsync("roles",new { name="Voter",color=Purple,permissions="0" },ct);
            created.EnsureSuccessStatusCode();
            using var role = await created.Content.ReadFromJsonAsync<JsonDocument>(ct);
            voter = Id(role!.RootElement);
            await using var insert = new NpgsqlCommand("INSERT INTO gc.playtime_roles VALUES($1,$2)",connection);
            insert.Parameters.AddWithValue(guild);
            insert.Parameters.AddWithValue(voter);
            await insert.ExecuteNonQueryAsync(ct);
        }
        else if (!roles.Any(r => Id(r)==voter && Named(r,"Voter") && r.GetProperty("color").GetInt32()==Purple))
            return new("voter_changed",DateTime.UtcNow);
        if (voter == member || voter == guild || !ulong.TryParse(voter,out _)) return new("unsafe_role",DateTime.UtcNow);

        var candidates = await Candidates(connection,guild,voter,ct);
        var gateway=services.GetService<DiscordRoleGateway>();
        int changes=0, failures=0;
        string status="ready";
        foreach (var person in candidates)
        {
            if (!ulong.TryParse(person.Subject,out var userId) || userId.ToString() != person.Subject) continue;
            // The gateway can prove that no operation is needed. Re-read from
            // Discord before any change, including removals and first promotions.
            if (!person.Promote && gateway?.LiveMember(guild,person.Subject) is { Member:true } live &&
                person.Tracked==live.Roles.Contains(voter) && person.Tracked==(person.Vote && live.Roles.Contains(member))) continue;
            var path = $"members/{person.Subject}";
            try
            {
                var observed = DateTime.UtcNow;
                using var response = await client.GetAsync(path,ct);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    using var error = await response.Content.ReadFromJsonAsync<JsonDocument>(ct);
                    if (error!.RootElement.GetProperty("code").GetInt32() == 10007)
                    {
                        await DiscordMemberRoles.Save(db,guild,person.Subject,false,[],observed,ct,null,null);
                        if (person.Tracked) await Save(connection,guild,person.Subject,false,false,ct);
                        continue;
                    }
                }
                response.EnsureSuccessStatusCode();
                using var document = await response.Content.ReadFromJsonAsync<JsonDocument>(ct);
                var user = document!.RootElement;
                if (Id(user.GetProperty("user")) != person.Subject) throw new InvalidDataException();
                var assigned = user.GetProperty("roles").EnumerateArray().Select(r => r.GetString()!).ToHashSet();
                if (person.Steam is not null && await SteamAccounts.LinkedDiscordSubject(db,person.Steam,ct) != person.Subject) continue;

                if (person.Promote)
                {
                    if (!assigned.Contains(member))
                    {
                        using var grant = await client.PutAsync($"{path}/roles/{member}",null,ct);
                        if (grant.StatusCode == HttpStatusCode.Forbidden)
                        {
                            failures++;
                            status="member_forbidden";
                        }
                        else
                        {
                            grant.EnsureSuccessStatusCode();
                            assigned.Add(member);
                            changes++;
                        }
                    }
                    if (assigned.Contains(member))
                        await Save(connection,guild,person.Subject,true,person.Tracked,ct);
                }
                // A successful promotion counts immediately. Failed grants and subsequent
                // moderation must never leave a non-member with voting permissions.
                var vote = person.Vote && assigned.Contains(member);
                if (vote != assigned.Contains(voter))
                {
                    // Track before granting so an interrupted write can still expire after unlink.
                    if (vote) await Save(connection,guild,person.Subject,false,true,ct);
                    using var change = vote ? await client.PutAsync($"{path}/roles/{voter}",null,ct)
                        : await client.DeleteAsync($"{path}/roles/{voter}",ct);
                    change.EnsureSuccessStatusCode();
                    if (vote) assigned.Add(voter);
                    else assigned.Remove(voter);
                    changes++;
                }
                if (person.Tracked != vote)
                    await Save(connection,guild,person.Subject,false,vote,ct);
                var account = user.GetProperty("user");
                await DiscordMemberRoles.Save(db,guild,person.Subject,true,assigned,observed,ct,
                    user.TryGetProperty("nick",out var nick) ? nick.GetString() : null,
                    account.TryGetProperty("global_name",out var name) && name.GetString() is {} display ? display :
                        account.TryGetProperty("username",out var login) ? login.GetString() : null);
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or TaskCanceledException or JsonException)
            {
                failures++;
                status=Failure(e);
                if (e is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.Unauthorized }) break;
            }
            await Task.Delay(150,ct);
        }
        return new(status,DateTime.UtcNow,candidates.Count,changes,failures);
    }
}
