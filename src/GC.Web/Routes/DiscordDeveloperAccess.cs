using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace GC.Web;

// Discord remains the authority. Server-only results expire after 30 seconds;
// expired grants are never used when verification fails. Cookies carry no role grant.
public sealed class DiscordDeveloperAccess(IConfiguration configuration, IHttpClientFactory clients, TimeProvider? clock = null)
{
    private long retryAfterTicks;
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, (bool Allowed, DateTimeOffset Until)> cache = new();

    public Task<bool> HasRole(string subject, CancellationToken token, string? roleSetting = null, bool fresh = false, bool exact = false)
    {
        var role = (roleSetting is null ? null : configuration[roleSetting]) ?? (exact ? null : configuration["Discord:DeveloperRoleId"]);
        return HasAnyRole(subject,[role],token,fresh);
    }

    public async Task<bool> HasAnyRole(string subject, IEnumerable<string?> roles, CancellationToken token, bool fresh)
    {
        var allowedRoles=roles.OfType<string>().Where(Snowflake).ToHashSet(StringComparer.Ordinal);
        if(allowedRoles.Count==0)return false;
        var key = string.Join("|", configuration["Discord:GuildId"], string.Join(",",allowedRoles.Order(StringComparer.Ordinal)),
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(configuration["Discord:BotToken"] ?? ""))), subject);
        await gate.WaitAsync(token);
        try
        {
            if (!fresh && cache.TryGetValue(key, out var entry) && entry.Until > time.GetUtcNow()) return entry.Allowed;
            var allowed = (await ReadRoles(subject, token))?.Overlaps(allowedRoles) == true;
            token.ThrowIfCancellationRequested();
            if (cache.Count >= 1024) cache.Clear();
            cache[key] = (allowed, time.GetUtcNow().AddSeconds(allowed ? 30 : 5));
            return allowed;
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
