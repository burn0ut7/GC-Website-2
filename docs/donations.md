# Donations

[Donations](https://new.globalconflicts.net/donations.html) shows monthly running costs and a potential $175/month server upgrade in USD. The upgrade target includes current costs. Both bars use the same Patreon estimate. [Patreon](https://www.patreon.com/c/globalconflicts/) handles monthly support. The [one-time PayPal link](https://paypal.me/GlobalConflictsArmA) matches the original GC donation page. PayPal transfers are excluded from the Patreon estimate and supporter count. The web server renders the figures directly in HTML. Neither the HTML nor `GET /api/donations` returns supporter records.

## Numbers

* `Donations:Costs` sets the monthly budget. Each item has a name, whole USD cents and an optional estimate flag. The sum drives both the target and the gap. The default costs are $95.19 for the game server and $2.00 for Cloudflare.
* The progress bar uses the public monthly USD estimate from Patreon (`pledge_sum`). This estimate can differ from actual payouts. The page shows its source time in UTC. A missing estimate leaves the costs and Patreon link usable, with no misleading zero.
* When the production host receives a 403, the public estimate for this campaign can come from the GitHub release refreshed by the existing Patreon workflow. The estimate is marked older after six hours and expires after 24 hours. The stored source time survives website restarts independently of the member sync time.
* The anonymous count uses the last complete campaign sync for up to an hour. It counts active memberships with a positive entitlement and a paid last charge. A fresh public paid member count can fill in if available. If neither source is current, the page omits the count.

## Configuration

```json
{"Donations":{"Costs":[{"Name":"Game server","MonthlyCents":9519,"Estimated":false},{"Name":"Cloudflare","MonthlyCents":200,"Estimated":false}]}}
```

Apply the database migrations and runtime grants. Set `Patreon:CampaignId` for the public estimate. A server-only `Patreon:CreatorAccessToken` with `campaigns` and `campaigns.members` scopes enables the private member sync. The background service refreshes every 15 minutes and only replaces the member snapshot after validating all pages. Individual [account linking](patreon.md) is a separate integration.

## Supporter privacy

Everyone is anonymous, including linked patrons with previously saved visibility preferences. The public query reads a count and the dated public estimate only. No individual or aggregate pledge amounts, member IDs, names, avatars or dates of membership are included. The old visibility controls are retired. Stored choices and the private account API remain available for compatibility. A future public list should require explicit consent before publishing any identity.


## PayPal reminders

Choosing One-time via PayPal at /donations.html#paypal opens a dialog with optional reminder controls. Continue to PayPal works without signing in or enabling reminders. Signed-in members can also manage reminders at /account.html#paypal-reminder. The site does not receive PayPal transaction data, charge a member, or assume that a visitor donated. The first private Discord reminder is due 30 days after opting in by default. Choosing 60 or 90 days changes the interval. Changing the active interval restarts the countdown. Turning reminders off clears the due date.

Migration 079 adds the schedule to gc.donation_preferences. The authenticated /api/account/donations/paypal-reminder endpoint uses the current account and requires an antiforgery token for PUT. The website checks for due reminders every five minutes using the existing Discord bot. Only active accounts with Discord identities qualify. A fresh Patreon estimate below a target allows a specific gap in the DM. Old or missing estimates and estimates at or above both targets get a general thank-you and the requested links.

The worker reserves the next interval before delivery to avoid duplicate sends. Rate limits and server errors can retry twice at hourly intervals. Blocked or failed delivery pauses reminders and shows the user a notice. Users can re-enable reminders after checking Discord settings.
