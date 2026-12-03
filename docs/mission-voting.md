# Mission voting catalog

## Production configuration

Enable the existing ingest service with `Ingest:Enabled=true`. Set `Ingest:ApiKey` to a random key of at least 32 characters and `Ingest:ServerId` to the existing server UUID. Set `Ingest:ArchivePath` to a private absolute path outside the webroot. Keep the existing database configuration.

Supply the API key through deployment configuration, such as `Ingest__ApiKey`. Do not commit the key or expose it to browsers.

The dedicated game server reads its private `$profile:Lobby2Voting.json` file:

```json
{
  "url": "https://catalog.example/",
  "apiKey": "<same private machine key>"
}
```

These values are illustrative placeholders. The dedicated server connects to the production website over HTTPS, including when they share a host. IIS authenticates the Arma service using the bearer key. Restrict the profile file with filesystem permissions so only the service account can read it. Keep it outside the addon, repository, and release packages.

For Workbench or dedicated staging with a local fixture, use `"allowLocalTest": true`, a URL of the form `http://127.0.0.1:<port>/`, and a disposable key. Local test mode accepts only that loopback address. Workbench and player-hosted sessions require local test mode for this integration.

## Catalog and session data

The game server uses bearer authentication for `GET api/v1/catalog/voting?offset=0`. Responses contain pages of 25; continue using the endpoint's offset pagination. The endpoint is server-only.

Voting choices come from listed available catalog headers (`.conf` files) with valid GUIDs. The launch worker resolves the winner and its required addons. A metadata `previewResource` refers to a game resource. The ballot displays a placeholder if that resource is unavailable. Existing `catalog_sessions` records in `running` or `completed` state provide session counts and the last started time in UTC.

At the end of the ballot, the game server sends `POST /api/v1/catalog/voting/launch` with `requestId` (the ballot UUID) and `missionId` (the winning catalog UUID). Equal positive tallies are resolved at random. A ballot with zero votes keeps the server in debrief.

The website rechecks catalog eligibility, queues the request for the configured dedicated launch worker, and returns the request ID and status. Retrying the same request is idempotent. A vote cannot replace a queued or running launch. The game server reads the queue result from `GET /api/v1/catalog/voting/launch/{requestId}`. Run the existing [dedicated launch worker](admin-missions.md#dedicated-worker-handoff) on the game host.

## Linked Arma GM prototype

Set `GameAdmin__DiscordRoleId` to the exact Arma GM role ID in the site's configured Discord guild. In the dedicated server's private `Lobby2Voting.json`, set `"linkedAdmin": true`. The prototype is off by default. The site checks the server-observed Steam ID against the website's Steam and Discord links and verifies the configured role using the existing Discord role service.

Eligible players receive Reforger's native session administrator role during GC Lobby. The server refreshes authorization periodically and clears its own grant on denial, expiry, or mode exit. A website connectivity failure allows up to 90 seconds from the last successful check for an existing grant. Native logout ends the automated grant for that connection. Validate Game Master and GC Lobby controls on a dedicated staging server before enabling the prototype on the live game server.
