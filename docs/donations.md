# Donations

The public page is `/donations.html`, available in Explore Pages. Its order is monthly goal, supporters, costs. The default budget is a **$97.19 USD per month** for the game server ($95.19) and Cloudflare ($2.00). Patreon link: https://www.patreon.com/c/globalconflicts/.

## Configuration

Apply database migrations through `020_patreon_public_earnings.sql` as schema owner and run the new grants in `scripts/Grant-Runtime-Access.sql`. Restart the web service after building. Existing user settings, links and authentication are preserved.

Set `Patreon:CampaignId` and the server-only `Patreon:CreatorAccessToken` using private local settings or environment variables. The creator token requires `campaigns` and `campaigns.members` scopes. Keep it out of source control and the browser. Replace expired/revoked credentials server-side; failures retain the last complete snapshot and become visibly stale after one hour. Individual account linking still needs the existing OAuth client configuration documented in `patreon.md`.

Configure actual monthly USD costs with a `Donations:Costs` array of objects with `Name`, `MonthlyCents`, and `Estimated`. The goal is the sum, so costs and the progress target cannot drift. Omit the array to use the default budget. Example:

```json
{"Donations":{"Costs":[{"Name":"Game server","MonthlyCents":9519,"Estimated":false},{"Name":"Cloudflare","MonthlyCents":200,"Estimated":false}]}}
```

No credentials are checked in. When campaign sync is unconfigured, the page shows unavailable totals and no fabricated donors, while the Patreon support link remains usable.

## Meaning of the numbers

The server polls Patreon API v2 every 15 minutes, fetches every page and publishes an atomic complete snapshot. Only active memberships with positive entitlement and a Paid last charge are shown. The monthly estimate uses `will_pay_amount_cents / pledge_cadence`; annual pledges are divided by their cadence. Cancelled renewals can contribute zero upcoming support even while their paid membership remains active. Unknown billing values make the affected pledge subtotal unavailable. Only monthly USD campaigns are supported; incompatible campaigns leave sync unavailable/stale.

The funding goal uses the public USD monthly earnings estimate from the configured Patreon campaign (`pledge_sum` in cents). If the host receives HTTP 403, it reads the public USD estimate for this campaign from a separate GitHub prerelease. The Refresh public Patreon estimate workflow updates it every four hours. The page shows the source timestamp, flags estimates older than six hours and stops using them after 24 hours. An unavailable estimate leaves a striped bar. Supporter rows use **upcoming gross monthly pledges**, not payments received, net payouts or an accounting ledger. Fees reduce payouts. Support history is the current pledge chain's start date from Patreon, not a verified count of successful monthly payments or lifetime tenure. No transaction history is invented.

## Privacy

Account > Profile & preferences > Donation privacy lets each signed-in person hide their identity or opt into sharing the estimated monthly amount. Default: linked website/Discord name visible, amount hidden. Full anonymity overrides amount visibility and removes the name, avatar and tenure from public responses. Unlinked patrons are anonymous. The anonymous row shows only a count. The API retains the combined monthly pledge subtotal for compatibility. The subtotal is hidden when the group contains one person or any of its amounts are unknown. It is already included in the gross pledge total. Aggregate totals can permit inference in small groups, so hidden amounts mean no per-person amount disclosure, not a mathematical secrecy guarantee.

The public API joins current profile choices on each request and sends no internal user/Patreon IDs, tokens, raw Patreon names or hidden per-person amounts. Responses are `no-store`; privacy changes take effect on the next page fetch. Names sort alphabetically, never by hidden donation amount. Unlinking Patreon removes the website identity from the list while retaining campaign totals. Discord avatars are captured on subsequent Discord sign-in; older accounts show initials until they sign in again. Image failures also show initials.

## Patreon API references

API references: https://docs.patreon.com/#get-api-oauth2-v2-campaigns-campaign_id-members and https://docs.patreon.com/#member .
