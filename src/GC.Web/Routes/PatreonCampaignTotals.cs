using System.Text.Json;

namespace GC.Web;

// The goal uses public campaign data even while private supporter records are syncing.
public sealed class PatreonCampaignTotals(IHttpClientFactory clients)
{
    public sealed record Totals(long? EarningsCents, int? PaidMembers, DateTimeOffset? CheckedAt, bool Stale = false,
        [property: System.Text.Json.Serialization.JsonIgnore] string? Lookup = null);
    private readonly SemaphoreSlim gate = new(1);
    private string? cachedCampaign;
    private Totals cached = new(null, null, null);
    private DateTimeOffset retryAt;
    private sealed record Publication(string Campaign, Totals Totals);
    private volatile Publication? publication;

    // Public page requests never wait on Patreon, GitHub, or a queued refresh.
    public Totals? Current(string? campaign)
        => publication is { } entry && entry.Campaign == campaign ? At(entry.Totals, DateTimeOffset.UtcNow) : null;

    internal static Totals At(Totals value, DateTimeOffset now)
    {
        if (value.CheckedAt is not { } time) return value;
        if (time > now || time < now.AddHours(-24)) return new(null, null, null, Lookup: "estimate_expired");
        return time < now.AddHours(-6) ? value with { Stale = true } : value;
    }

    private sealed record Estimate(string Campaign, string Currency, long? EarningsCents, DateTimeOffset CheckedAt);

    private async Task<Totals> PublishedEstimate(string campaign, CancellationToken ct)
    {
        // Separate client for GitHub's release redirect. No Patreon credentials are sent.
        using var client = clients.CreateClient("public-estimate");
        client.Timeout = TimeSpan.FromSeconds(5);
        client.MaxResponseContentBufferSize = 4096;
        const string url = "https://github.com/burn0ut7/GC-Website-2/releases/download/patreon-public-estimate/estimate.json";
        var estimate = JsonSerializer.Deserialize<Estimate>(await client.GetByteArrayAsync(url, ct), JsonSerializerOptions.Web);
        var now = DateTimeOffset.UtcNow;
        if (estimate is null || estimate.Campaign != campaign || estimate.Currency != "USD"
            || estimate.EarningsCents is not >= 0 || estimate.CheckedAt > now || estimate.CheckedAt < now.AddHours(-24))
            return new(null, null, null, Lookup: "estimate_unavailable");
        return new(estimate.EarningsCents, null, estimate.CheckedAt, estimate.CheckedAt < now.AddHours(-6), "published_estimate");
    }

    public async Task<Totals> Read(string? campaign, CancellationToken ct)
    {
        if (!PatreonClient.ValidId(campaign)) return new(null, null, null, Lookup: "campaign_not_configured");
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
            if (now < retryAt) return At(cached, now);
            using var client = clients.CreateClient("patreon");
            using var response = await client.GetAsync($"https://www.patreon.com/api/campaigns/{campaign}?fields%5Bcampaign%5D=pledge_sum,pledge_sum_currency,earnings_visibility,paid_member_count", ct);
            if ((int)response.StatusCode == 403 && campaign == "5074062")
            {
                cached = await PublishedEstimate(campaign, ct);
                retryAt = now.AddMinutes(15);
                return cached;
            }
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
            var earnings = DonationSync.PublicEarnings(root, campaign!);
            cached = new(earnings, paid, now, Lookup: earnings.HasValue ? "ok" : "no_public_usd_estimate");
            retryAt = now.AddMinutes(15);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            retryAt = DateTimeOffset.UtcNow.AddMinutes(1);
            var reason = e switch { HttpRequestException h when h.StatusCode.HasValue => $"public_http_{(int)h.StatusCode}",
                HttpRequestException h => h.HttpRequestError.ToString(), OperationCanceledException => "timeout", _ => "invalid_response" };
            cached = cached.CheckedAt > DateTimeOffset.UtcNow.AddHours(-1) ? cached with { Stale = true, Lookup = reason } : new(null, null, null, Lookup: reason);
        }
        finally
        {
            if (!ct.IsCancellationRequested) publication = new(campaign!, cached);
            gate.Release();
        }
        return cached;
    }
}
