# Website development

## Page width standard

Public and protected content pages use a centered frame up to **1,620 CSS pixels** wide. Each side reserves 3% of the viewport width, with a minimum gutter of 20px and a maximum gutter of 40px. Once the frame reaches its width cap, the extra space is split evenly between the margins.

Use `<body class="field">` and put `site-page` on the main content container. For a full-width section background, apply `width: var(--field-width)` and `margin-inline: auto` to its inner content. The shared header, homepage sections and footer follow the same edges. Keep any narrower reading or form widths on elements inside the frame. The playback map fills the viewport below the shared header.

Change the site-wide cap and gutter through `--site-width` and `--site-gutter` in [dist/site.css](../dist/site.css).

## Server addon downloads

`/server-mods` lists complete Workshop packages under the `addons` directory in
`ServerMods:ProfileDirectory`. The default profile is
`C:\Users\Administrator\Documents\My Games\ArmaReforger`. Loose files, duplicate
IDs, links, nested folders and files outside the selected Workshop package are
excluded. The Windows updater is the primary option in every browser.
Desktop browsers with `showDirectoryPicker`, including Chrome and Edge, also
offer direct installation with folder permission. Firefox can display a
report and download individual ZIPs without opening an upload dialog.
Manual ZIPs stream without compression. Automatic installs stream the addon
files directly into place and leave no archive to unpack.

The default Windows download at `/server-mods/updater.cmd` combines the
[Command Prompt launcher](../scripts/GC-Mod-Launcher.cmd) and the
[MIT-licensed updater](../scripts/GC-Mod-Updater.ps1) in one readable file.
Double-clicking it starts Windows PowerShell without changing execution
policy, requesting elevation or fetching any additional code. The launcher
exits if Group Policy manages PowerShell execution. Browser installation and
manual ZIPs remain available. The standalone PowerShell script is still at
`/server-mods/updater`. It checks the last confirmed path in
`%LOCALAPPDATA%\GlobalConflicts\ModUpdater\addons.txt`, then recent Reforger
client startup logs, redirected Documents and standard game folders. The
player can confirm or replace the suggested path before each scan. The pack
prompt appears every time. Enter defaults to all mods initially. C selects
GC Workshop and its recursive dependencies, A selects all mods, and the
updater remembers the choice in `pack.txt` beside `addons.txt`. The server
reads dependencies from installed Workshop projects when the catalog changes.
An incomplete dependency tree blocks core-only updates. Removed mods are left
on disk. The M report still covers the entire server catalog. Press
**Enter** again to install all missing, changed or incomplete addons, or
type **N** to cancel. The updater starts with
the largest addons and downloads two at a time, showing combined throughput.
For files of at least 32 MiB the updater requests 4 MiB segments and writes
each one to its own offset in the same temporary file. It checks the range,
length and completed writes before replacing the installed file. Workers
share one HTTP client with up to 24 connections in total. The server can
request fewer connections through the `X-GC-Segment-Limit` response header.
Use `-MaxConnections` to set a lower ceiling or `-ParallelDownloads 1` for
one ordinary stream without segments. An interrupted update leaves a marker
so the next run can repair the addon. Run only one installer at a time.

Choosing **M** opens a read-only report on the page. The URL fragment contains
a catalog fingerprint and one status letter per server addon. It contains no
local paths, files or installed version numbers. The browser strips the
fragment from the address bar and rejects a report if the server list or
versions changed. Reports cannot authorize writes. Manual downloads always
lists every server addon, with optional search by name or Workshop ID.

One bandwidth budget covers automatic installs and ZIPs in the IIS worker.
Keep a single website worker per host. Whole addons and manual downloads have
eight slots, with at most four from one IP. The install route accepts an
optional byte `length` with `offset` and returns HTTP 206 with the exact
`Content-Range`. Segments of 4 through 64 MiB use a separate set of 48 slots
with at most 24 per IP. Both groups share the same bandwidth and request
limits. Per ten seconds the server accepts up to 384
download attempts per IP and 1,152 overall, plus 12 catalog requests per IP
and 64 overall. The site uses the connection address reported by IIS. Verify
client addresses before introducing a reverse proxy. Excess requests receive
HTTP 429 and a retry delay. Upstream protection is still needed for traffic
that would saturate the host's connection before it reaches IIS.

When multiple clients have data ready, the earliest active IP gets two shares
of the available bandwidth and each later IP gets one. An IP retains its
place across gaps of up to five seconds. Unused capacity is available to
other clients immediately. Opening multiple connections shares the same IP's
allocation. Players behind a shared public IP also share that allocation.

| Host player count | Shared cap | Configuration key |
| --- | ---: | --- |
| 0–9 | 800 Mbps | `ServerMods:QuietDownloadMbps` |
| 10 or more, offline, unknown or stale | 500 Mbps | `ServerMods:DownloadMbps` |

Set only `DownloadMbps` for a fixed limit or set both to tune the two rates.
Use whole decimal Mbps. The website checks the existing game host status every
five seconds. Samples expire after 45 seconds. Changes affect active streams.
These limits cover addon payloads. Monitor total host traffic, latency and game
performance during a busy mission when tuning them.

The authenticated site operation `check-mod-cpu` takes 32 one-second samples
on demand. Compare `modMbps` (payload granted by the limiter) with `webMs`
and `postgresMs` (CPU milliseconds across cores). One fully occupied logical
processor uses about 1,000 CPU milliseconds per second. PostgreSQL totals
include local postgres processes readable at both ends of an interval.
On 64-bit Windows the probe uses a system process snapshot. Check `observed`
(matched processes) and `unreadable` for coverage. With no matched processes
the CPU total is null. The category describes activity at the end of the
interval and cannot identify a query
that already finished. The probe itself runs one read per second.

Run `dotnet run --project scripts/tests/ServerModBandwidth` to check pacing and
`node scripts/tests/server-mods.integration.mjs http://127.0.0.1:5000` against a
running site with at least one small addon. The installer test uses a temporary
directory and leaves the real game profile untouched. Run
`node --test scripts/tests/server-mod-folder.test.mjs scripts/tests/server-mod-report.test.mjs`
for folder and report checks. With the game closed, run
`powershell.exe -NoProfile -File scripts/tests/Test-ServerModUpdater.ps1 -Origin http://127.0.0.1:5000`
for script installation, parallel downloads, update, repair and folder safety tests.

## PostgreSQL and migrations

Use a dedicated GC database. Do not point migrations at the Lobby2 telemetry
proof database. Set `ConnectionStrings__Gc` in the process environment using a
connection string from your secret store (never commit it). For production use
separate owner/migrator, web and worker database roles.

For a configured host, run setup with the deployer credential to create the named database and apply migrations:

```powershell
dotnet run --project GC.Web.csproj -- --setup-database
```

The command exits after migration; normal website/worker startup does not apply
schema changes. Concurrent migrations serialize, repeated migrations do nothing,
and changed or unknown migration versions are rejected. Do not edit an applied
migration: add the next numbered SQL file. Scripts are embedded in the assembly.

After creating `gc_web` and `gc_worker` login roles with independently managed
passwords, apply `scripts/Grant-Runtime-Access.sql` as the owner. Set each process's
`ConnectionStrings__Gc` to its own role. The grant script is repeatable but does
not create roles or save passwords. Review grants when adding tables/jobs.

- `/api/health`: process liveness only, HTTP 200.
- `/api/ready`: schema connectivity/checksums, 200 when ready; otherwise 503.
- Neither endpoint promises Discord availability or a running worker.

## Background worker

After migration, with the worker database connection in its environment:

```powershell
dotnet run --project src/GC.Worker
```

Quartz stores named jobs and triggers in `gc_jobs`. The initial idempotent
heartbeat updates `gc.worker_heartbeat` every 30 seconds. Job concurrency is two;
the job disallows overlap. Cluster coordination permits safe process overlap.
This is the scheduling foundation; no business notifications or arbitrary scripts
are scheduled. The Windows Service adapter is included but no service registration
has been performed. Retention and maintenance jobs come in later small changes.

## Discord login and private inspector

See [Discord identity, old-site review and local setup](discord-identity.md).
`/account.html` shows your linked Discord identity; `/admin` and `/api/admin/*`
require the Developer or Admin role in the community Discord server.
The server authorizes each protected request. See the [administration guide](administration.md) for reports, performance logs and moderation.
Open **Administration → Tools → Database** to search a table, sort its columns, and inspect 20 rows at a time. Open a record to filter by a field value or follow related records, such as a mission’s plays and a play’s players. Browser Back restores the previous table and filters.

Environment settings required to enable it:

- `Discord__ClientId` and `Discord__ClientSecret`
- `Auth__KeysPath`: private persistent directory outside `dist`
- For private inspector access: `Discord__GuildId`, `Discord__DeveloperRoleId` and `Discord__AdminRoleId` (optional role ID overrides), and server-only `Discord__BotToken`; no individual user allowlist.
- `ConnectionStrings__Gc`
- HTTPS listener/reverse proxy and matching `AllowedHosts`

Register the exact HTTPS callback `/auth/discord/callback` on your domain in
Discord. Visit `/auth/discord` to begin. Successful login returns to the landing
account page. `/api/me` reads the current GC identity. `/api/auth/csrf` returns the token
for cookie-authenticated writes; send it as `X-CSRF-TOKEN` to `POST /auth/logout`.

Sessions expire after 30 days without sliding renewal. Logout removes the browser cookie.
An administrator can end a member's website sessions from Accounts.
See [account settings](account-settings.md) and [Patreon integration](patreon.md) for current account features.

Secure cookies require HTTPS. Explicitly configure trusted proxy forwarding at
deployment, never trust arbitrary forwarded headers. Key files must be restricted
to the web service account. On Windows keys use that account's DPAPI protection;
backup/recovery must include a strategy for the service identity and keys. The
same setup has not been production-tested. On other OSes supply protected storage.

## Intake configuration and contract

Required environment settings:

- `Ingest__Enabled=true`
- `Ingest__ServerId`: fixed nonempty UUID identifying the sending game server
- `Ingest__ApiKey`: random secret of at least 32 characters
- `Ingest__ArchivePath`: absolute private directory outside the public web root
- `ConnectionStrings__Gc`

`POST /api/v1/ingest/{stream}/{recordingId}/{revision}` accepts raw file bytes with
`Authorization: Bearer <credential>`. Streams: `stats`, `session`, `history`,
`telemetry`. Revision is a nonnegative integer; recordingId is a nonempty UUID.
The server identity comes from configuration, not caller input. This first adapter
supports one sending server per configured endpoint deployment; multi-server
credential rotation will be a later change. Keep the archive directory controlled
by the service account and do not use junctions/symlinks into public directories.

Bodies are limited to 1 MiB for telemetry and 64 MiB for statistics/session/history, with two concurrent requests. A successful receipt is
HTTP 202 with `accepted` (durable receipt, not a processing result). Same key/content is safely repeatable;
changed content at the same revision returns 409. The archive is flushed before
the database receipt. Interrupted writes can leave orphan files; they are not
acknowledged as imported. No public archive-download route exists.

The optional worker now delivers and projects all four streams. See [the mission pipeline](mission-pipeline.md) for configuration, joined read APIs, proof and production cutover limits. The existing player-history mailbox is not replaced in this slice. See [the telemetry proof](telemetry.md) for the earlier playback-record foundation.

Production intake requires HTTPS; HTTP is permitted only in the explicit
Development environment for local integration tests.

## Shared game data contract

NuGet restores the pinned `Lobby2.Contracts` 1.1.8 package from `src/packages`. It contains the shared wire types and validators used by the website and worker. Its source revision is `2b7eaea416b5b5991340b5b58d87bd4675a154df` and its SHA-256 is `ba8eee67e4fc7270428391a0a47efabe6681ab1ff9608b626d8308ac5feeeb38`. Update the package and lock files together when changing the contract.
