using System.Net;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;

namespace GC.Web;

// Prefer the live guild for reads. Sensitive writes still verify with Discord REST.
// Neither the persistent role display nor a login cookie can grant access.
public sealed class DiscordDeveloperAccess(IConfiguration configuration, IHttpClientFactory clients, TimeProvider? clock = null,
    DiscordRoleGateway? gateway = null)
{
    private long retryAfterTicks;
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    // Administration, Diagnostics and editor policies all inspect the same Discord member.
    // Coalesce those reads without queuing unrelated visitors behind a Discord round trip.
    private sealed class Snapshot
    {
        internal HashSet<string>? Roles;
        internal DateTimeOffset Checked;
    }
    private readonly SemaphoreSlim[] gates = Enumerable.Range(0,64).Select(_=>new SemaphoreSlim(1,1)).ToArray();
    private readonly ConcurrentDictionary<string, Snapshot> cache = new();
    private string Key(string subject) => string.Join("|", configuration["Discord:GuildId"],
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(configuration["Discord:BotToken"] ?? ""))), subject);

    internal void Invalidate(string subject) => cache.TryRemove(Key(subject),out _);
    internal void InvalidateAll() => cache.Clear();

    public Task<bool> HasRole(string subject, CancellationToken token, string? roleSetting = null, bool fresh = false, bool exact = false)
    {
        var role = (roleSetting is null ? null : configuration[roleSetting]) ?? (exact ? null : configuration["Discord:DeveloperRoleId"]);
        return HasAnyRole(subject,[role],token,fresh);
    }

    public async Task<bool> HasAnyRole(string subject, IEnumerable<string?> roles, CancellationToken token, bool fresh)
    {
        var allowedRoles=roles.OfType<string>().Where(Snowflake).ToHashSet(StringComparer.Ordinal);
        if(allowedRoles.Count==0)return false;
        if (!fresh && gateway?.LiveMember(configuration["Discord:GuildId"]??"",subject) is { } live)
            return live.Member && allowedRoles.Overlaps(live.Roles);
        var key = Key(subject);
        var gate = gates[(uint)key.GetHashCode() % gates.Length];
        await gate.WaitAsync(token);
        try
        {
            if (!fresh && cache.TryGetValue(key, out var entry))
            {
                var matches = entry.Roles?.Overlaps(allowedRoles) == true;
                if (entry.Checked.AddSeconds(matches ? 30 : 5) > time.GetUtcNow()) return matches;
            }
            if (cache.Count >= 1024) cache.Clear();
            // Publish the empty slot before the read. A gateway update during the request
            // can evict it without a late response resurrecting the old role set.
            var current = new Snapshot();
            cache[key] = current;
            var assigned = await ReadRoles(subject, token);
            token.ThrowIfCancellationRequested();
            current.Roles = assigned;
            current.Checked = time.GetUtcNow();
            return cache.TryGetValue(key,out var accepted) && ReferenceEquals(current,accepted)
                && assigned?.Overlaps(allowedRoles) == true;
        }
        finally { gate.Release(); }
    }

    internal async Task<HashSet<string>?> ReadRoles(string subject, CancellationToken token)
    {
        var guild = configuration["Discord:GuildId"];
        var credential = configuration["Discord:BotToken"];
        if (!Snowflake(guild) || !Snowflake(subject) || string.IsNullOrWhiteSpace(credential)
            || time.GetUtcNow().Ticks < Interlocked.Read(ref retryAfterTicks)) return null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://discord.com/api/v10/guilds/{guild}/members/{subject}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bot", credential);
            using var client = clients.CreateClient("discord-roles");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var delay = response.Headers.RetryAfter?.Delta
                    ?? (response.Headers.RetryAfter?.Date - time.GetUtcNow()) ?? TimeSpan.FromSeconds(30);
                Interlocked.Exchange(ref retryAfterTicks, time.GetUtcNow().AddSeconds(Math.Clamp(delay.TotalSeconds, 1, 3600)).Ticks);
                return null;
            }
            if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound) return null;
            // Bound both body size and the full read duration, not just response headers.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            await using var body = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var buffer = new MemoryStream();
            var block = new byte[8192];
            int count;
            while ((count = await body.ReadAsync(block, deadline.Token)) > 0)
            {
                if (buffer.Length + count > 128 * 1024) return null;
                buffer.Write(block, 0, count);
            }
            using var document = JsonDocument.Parse(buffer.ToArray());
            var root = document.RootElement;
            if (response.StatusCode == HttpStatusCode.NotFound)
                return root.GetProperty("code").GetInt32() is 10007 or 10013 ? [] : null;
            // Verify the response belongs to the requested, server-verified Discord identity.
            if (root.GetProperty("user").GetProperty("id").GetString() != subject) return null;
            return root.GetProperty("roles").EnumerateArray().Select(value => value.GetString()!)
                .ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException
            or JsonException or InvalidOperationException or KeyNotFoundException or FormatException or IOException)
        {
            return null;
        }
    }

    private static bool Snowflake(string? value) => value is { Length: > 0 and <= 20 }
        && value.All(c => c is >= '0' and <= '9') && value.Any(c => c != '0');
}
