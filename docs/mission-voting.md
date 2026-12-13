# Mission voting catalog

## Production configuration

Set `GameControl.ApiKey` in the website's private `appsettings.json`, or `GameControl__ApiKey` in the website service environment, to a random key of at least 32 characters. Use the same key in the game profile below. It authorizes mission voting, in-game mission selection, and linked-admin checks. On the same Windows host, these launch requests use the same local queue as the website's **Load mission** button. An external launch worker uses the existing `MissionLaunch` configuration. Sites with private ingest configured can keep using the ingest key for these routes when no separate game-control key is set.

The dedicated game server and GC Lobby launcher read their private
`$profile:GCLobby.json` file:

```json
{
  "admins": {
    "00000000-0000-0000-0000-000000000001": "Example admin"
  },
  "website": {
    "url": "https://new.globalconflicts.net/",
    "apiKey": "<same private machine key>"
  }
}
```

Use your actual Arma identity UIDs in `admins`. An empty object clears the
configured list. Omitting it uses the base Reforger server config. The dedicated
server connects to the production website over HTTPS, including when they
share a host. Restrict the profile file to the account running Arma and the
launcher. Keep it outside the addon, repository, and release packages.

When the addon and launcher have been updated, migrate by copying the
`admins` object from `GC_ServerAdmins.json` and moving the contents of
`Lobby2Voting.json` into `website`. The updated consumers read their legacy
files only while `GCLobby.json` is absent. Restart the Arma server after editing.
For the same-host Windows worker, run the updated checkout's `Launch.cmd` to
refresh its pinned launcher before switching files.

For Workbench or dedicated staging with a local fixture, use
`"allowLocalTest": true` inside `website`, a URL of the form
`http://127.0.0.1:<port>/`, and a disposable key. Local test mode accepts only
that loopback address. Workbench and player-hosted sessions require local test
mode for this integration.

## Catalog and session data

At world startup the dedicated server can fetch `GET /api/v1/catalog/selection/snapshot?offset=0` with its game-control bearer token. Each version 1 page contains up to 100 missions and 512 KiB. Parallel arrays of JSON strings carry admin summaries (`rows`), admin `details`, and `ballots`. An empty ballot string excludes that mission from voting. Keep admin data on the server and check admin access before serving it.

Follow `nextOffset` until -1, passing `&revision=<revision>` on every continuation. Only install the complete set. A 409 means the revision expired and the download must restart. The website shares builds for one minute and retains revisions for five minutes. Launch requests always recheck current eligibility in the database.

Older game servers can still request `GET /api/v1/catalog/voting?offset=0` with bearer authentication. The server-only endpoint serves 25 ballot cards per page from the same cache.

Voting choices come from listed available catalog headers (`.conf` files) with valid GUIDs. The launch worker resolves the winner and its required addons. A metadata `previewResource` refers to a game resource. The ballot displays a placeholder if that resource is unavailable. Existing `catalog_sessions` records in `running` or `completed` state provide session counts and the last started time in UTC.

At the end of the ballot, the game server sends `POST /api/v1/catalog/voting/launch` with `requestId` (the ballot UUID) and `missionId` (the winning catalog UUID). Equal positive tallies are resolved at random. A ballot with zero votes keeps the server in debrief.

The website rechecks catalog eligibility, queues the request for the configured launch worker, and returns the request ID and status. The local Windows worker's ballot includes missions from the GC Missions repository it supports. Retrying the same request is idempotent. A vote cannot replace a queued or running launch. The game server reads the queue result from `GET /api/v1/catalog/voting/launch/{requestId}`. Separate hosts can use the existing [dedicated launch worker](admin-missions.md#dedicated-worker-handoff).

## Linked Arma GM

The website resolves a unique **Arma GM** role in its Discord guild. An optional website-only `GameAdmin__DiscordRoleId` pins an exact role. Missing or ambiguous roles cannot grant access. Keep Discord settings and database credentials out of `GCLobby.json`. GC Lobby checks linked-admin eligibility automatically when its website connection is configured. Remove any old `linkedAdmin` field from the profile. The site checks the server-observed Steam ID against its Steam and Discord links and verifies the configured role using the existing Discord role service.

With `?watch=1` the authenticated lookup includes an opaque `watch` GUID alongside the membership and eligibility decision. The dedicated server posts `{"watches":[...]}` (up to 256 IDs, 16 KiB) to `/api/v1/players/game-admin/changes/` with the same game credential. This request waits up to 35 seconds and returns `{"version":1,"changed":[...]}`. Idle waits do no SQL or Discord lookups. Use a single web process with Discord Server Members Intent enabled and allow chunked POSTs and 50-second timeouts through the proxy. A restart or Discord reconnect triggers reconciliation. Missing or evicted IDs count as changed.

Only the lookup authorizes the native session administrator role. A Steam link or Discord change wakes the server for a new decision. Existing grants and membership labels have no timed expiry. During an outage a revoked admin can retain access until notification and successful revalidation or the end of the connection. Native logout prevents auto-login until reconnect. A legacy game client without `watch=1` still receives the original response.
