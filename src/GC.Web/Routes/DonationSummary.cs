using System.Globalization;
using System.Text.Encodings.Web;
using static GC.Web.DonationRoutes;

namespace GC.Web;

internal static class DonationSummary
{
    static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");
    internal static string Money(decimal cents) => (cents / 100m).ToString("C2", Us);
    static string Icon(string path) =>
        $"""<svg aria-hidden="true" width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="{path}"/></svg>""";

    static string CostLine(Cost cost)
    {
        var icon = Icon(cost.Name switch {
            "Game server" => "M5 3h14a2 2 0 0 1 2 2v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2Zm0 10h14a2 2 0 0 1 2 2v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4a2 2 0 0 1 2-2ZM7 7h1M7 17h1",
            "Cloudflare" => "M6.5 18a4.5 4.5 0 0 1-.9-8.9 6.5 6.5 0 0 1 12.7 1A4 4 0 1 1 18 18Z",
            _ => "M5 3h14v18l-3.5-2-3.5 2-3.5-2L5 21ZM9 8h6M9 12h4"
        });
        return $"""<div><dt>{icon}{HtmlEncoder.Default.Encode(cost.Name)}</dt><dd>{(cost.Estimated ? "Est. " : "")}{Money(cost.MonthlyCents)}</dd></div>""";
    }

    internal static string Render(DonationPage? data)
    {
        if (data is null) return """<p>Monthly costs unavailable. <a href="/donations.html">Retry</a></p>""";
        var goal = data.GoalCents;
        var estimate = data.Campaign;
        var amount = $"""<div class="funding-amount"><strong>{Money(goal)}</strong> monthly goal</div>""";
        var progress = "";
        var difference = "";
        var source = """Patreon estimate unavailable · <a href="/donations.html">Retry</a>""";
        if (estimate.EarningsCents is { } cents && estimate.CheckedAt is { } at)
        {
            amount = $"""<div class="funding-amount"><strong>{Money(cents)}</strong> <span>of {Money(goal)}</span></div>""";
            difference = cents < goal ? $"{Money(goal - cents)} to go" : cents == goal ? "Goal met" : $"{Money(cents - goal)} over goal";
            progress = FormattableString.Invariant($"""
                <progress value="{Math.Min(cents,goal)}" max="{goal}" aria-label="Estimated monthly funding" aria-valuetext="{Money(cents)} of {Money(goal)}"></progress>
                """);
            var date = at.UtcDateTime;
            source = $"""Patreon estimate · <time datetime="{date:O}">{date.ToString("MMM d, HH:mm", Us)} UTC</time>""";
            if (estimate.Stale) source = "Last " + source;
        }
        var upgrade = "";
        if (data.UpgradeGoalCents is { } target)
        {
            var bar = estimate.EarningsCents is { } projected && estimate.CheckedAt is not null
                ? FormattableString.Invariant($"""<progress value="{Math.Min(projected,target)}" max="{target}" aria-label="Estimated progress toward a server upgrade" aria-valuetext="{Money(projected)} of {Money(target)}"></progress>""")
                : "";
            upgrade = $"""
                <section class="upgrade-goal" aria-labelledby="upgrade-title">
                  <div><h2 id="upgrade-title">Potential server upgrade</h2><strong>{Money(target)} / month</strong></div>
                  {bar}
                  <p>At this level of ongoing support, we could explore a faster server. The target includes current costs.</p>
                </section>
                """;
        }
        var supporters = "";
        if (data.Funding.SupporterCount is { } count)
        {
            var people = Icon("M15 20v-1a5 5 0 0 0-5-5H7a5 5 0 0 0-5 5v1M12 7.5a3.5 3.5 0 1 1-7 0 3.5 3.5 0 1 1 7 0ZM16 4.3a3.5 3.5 0 0 1 0 6.4M18 14.5a5 5 0 0 1 4 4.9v.6");
            supporters = $"""<span class="funding-members">{people}{count:N0} anonymous {(count == 1 ? "supporter" : "supporters")}</span>""";
        }
        return $"""
            <h2 class="base-goal">Monthly running costs · USD</h2>
            <div class="funding-totals">{amount}<strong class="funding-gap">{difference}</strong></div>
            {progress}
            <div class="funding-meta">{supporters}<span>{source}</span></div>
            {upgrade}
            <p class="funding-note">Both goals use Patreon’s monthly estimate. One-time PayPal gifts are separate and don’t appear in the bars.</p>
            <section class="funding-costs" aria-labelledby="costs-title">
              <div><h2 id="costs-title">Where it goes</h2><span>USD</span></div>
              <dl>{string.Concat(data.Costs.Select(CostLine))}</dl>
            </section>
            """;
    }
}
