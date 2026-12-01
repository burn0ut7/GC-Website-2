using System.Text.Json;

namespace GC.Web;

// The goal uses public campaign data even while private supporter records are syncing.
public sealed class PatreonCampaignTotals(IHttpClientFactory clients, IConfiguration config)
{
    public sealed record Totals(long? EarningsCents, int? PaidMembers, DateTimeOffset? CheckedAt, bool Stale = false,
        [property: System.Text.Json.Serialization.JsonIgnore] string? Lookup = null);
    private readonly SemaphoreSlim gate = new(1);
    private string? cachedCampaign;
    private Totals cached = new(null, null, null);
    private DateTimeOffset retryAt;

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
            if (now < retryAt) return cached;
            using var client = clients.CreateClient("patreon");
            using var response = await client.GetAsync($"https://www.patreon.com/api/campaigns/{campaign}?fields%5Bcampaign%5D=pledge_sum,pledge_sum_currency,earnings_visibility,paid_member_count", ct);
            if (response.StatusCode == System.Net.HttpStatusCode.Forbidden && !string.IsNullOrEmpty(config["Patreon:CreatorAccessToken"]))
            {
                cached = await CreatorTotals(client, campaign!, config["Patreon:CreatorAccessToken"]!, now, ct);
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
            var reason = e switch { HttpRequestException h when h.StatusCode.HasValue => $"{h.Data["stage"] ?? "public"}_http_{(int)h.StatusCode}",
                HttpRequestException h => h.HttpRequestError.ToString(), OperationCanceledException => "timeout", _ => e.Data["stage"] as string ?? "invalid_response" };
            cached = cached.CheckedAt > DateTimeOffset.UtcNow.AddHours(-1) ? cached with { Stale = true, Lookup = reason } : new(null, null, null, Lookup: reason);
        }
        finally { gate.Release(); }
        return cached;
    }

    private static async Task<Totals> CreatorTotals(HttpClient client, string id, string token, DateTimeOffset now, CancellationToken ct)
    {
        async Task<JsonDocument> Fetch(string path)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://www.patreon.com/api/oauth2/" + path);
            request.Headers.Authorization = new("Bearer", token);
            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                var stage = path.StartsWith("v2/") ? "creator_settings" : "creator_totals";
                var error = new HttpRequestException("Patreon creator request failed", null, response.StatusCode);
                error.Data["stage"] = stage;
                throw error;
            }
            try { return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct)); }
            catch (JsonException e)
            {
                e.Data["stage"] = path.StartsWith("v2/") ? "creator_settings_non_json" : "creator_totals_non_json";
                throw;
            }
        }
        using var info = await Fetch($"v2/campaigns/{id}?fields%5Bcampaign%5D=currency,is_monthly");
        var resource = info.RootElement.GetProperty("data");
        var settings = resource.GetProperty("attributes");
        if (resource.GetProperty("id").GetString() != id || settings.GetProperty("currency").GetString() != "USD"
            || !settings.GetProperty("is_monthly").GetBoolean())
            return new(null, null, now, Lookup: "no_public_monthly_usd_estimate");

        using var campaigns = await Fetch("api/current_user/campaigns?include=&fields%5Bcampaign%5D=pledge_sum,earnings_visibility");
        if (!campaigns.RootElement.TryGetProperty("data", out var campaignList) || campaignList.ValueKind != JsonValueKind.Array)
            return new(null, null, now, Lookup: "creator_campaign_list_missing");
        foreach (var item in campaignList.EnumerateArray())
        {
            if (item.GetProperty("id").GetString() != id || !item.GetProperty("type").ValueEquals("campaign")) continue;
            var attrs = item.GetProperty("attributes");
            if (attrs.TryGetProperty("earnings_visibility", out var visibility) && visibility.ValueEquals("public")
                && attrs.TryGetProperty("pledge_sum", out var value) && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt64(out var cents) && cents >= 0)
                return new(cents, null, now, Lookup: "creator_api_ok");
        }
        return new(null, null, now, Lookup: "creator_api_no_public_estimate");
    }
}
