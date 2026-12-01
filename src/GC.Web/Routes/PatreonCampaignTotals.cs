using System.Text.Json;

namespace GC.Web;

// The goal uses public campaign data even while private supporter records are syncing.
public sealed class PatreonCampaignTotals(IHttpClientFactory clients)
{
    public sealed record Totals(long? EarningsCents, int? PaidMembers, DateTimeOffset? CheckedAt, bool Stale = false);
    private readonly SemaphoreSlim gate = new(1);
    private string? cachedCampaign;
    private Totals cached = new(null, null, null);
    private DateTimeOffset retryAt;

    public async Task<Totals> Read(string? campaign, CancellationToken ct)
    {
        if (!PatreonClient.ValidId(campaign)) return new(null, null, null);
        await gate.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (cachedCampaign != campaign)
            {
                cachedCampaign = campaign;
                cached = new(null, null, null);
                retryAt = default;
            }
            if (now < retryAt) return cached;
            using var client = clients.CreateClient("patreon");
            using var response = await client.GetAsync($"https://www.patreon.com/api/campaigns/{campaign}?fields%5Bcampaign%5D=pledge_sum,pledge_sum_currency,earnings_visibility,paid_member_count", ct);
            if ((int)response.StatusCode is 403 or 404) cached = new(null, null, null);
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            var root = document.RootElement;
            var data = root.GetProperty("data");
            if (data.GetProperty("id").GetString() != campaign || data.GetProperty("type").GetString() != "campaign")
                throw new JsonException("Campaign mismatch");
            var attributes = data.GetProperty("attributes");
            int? paid = attributes.TryGetProperty("paid_member_count", out var count) && count.ValueKind == JsonValueKind.Number
                && count.TryGetInt32(out var n) && n >= 0 ? n : null;
            cached = new(DonationSync.PublicEarnings(root, campaign!), paid, now);
            retryAt = now.AddMinutes(15);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            retryAt = DateTimeOffset.UtcNow.AddMinutes(1);
            cached = cached.CheckedAt > DateTimeOffset.UtcNow.AddHours(-1) ? cached with { Stale = true } : new(null, null, null);
        }
        finally { gate.Release(); }
        return cached;
    }
}
