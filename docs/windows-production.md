# Run GC Website 2 alongside the legacy site

Use the existing Windows server and give Website 2 its own HTTPS hostname, IIS site, application pool and PostgreSQL database. The public website is served directly at `https://new.globalconflicts.net`. Use this hostname for the IIS binding and all production sign-ins. The game writes capture files, a separate Windows service delivers them, and IIS serves the website. Capture can begin before anyone signs into the new site.

## 1. Establish who captures each mission

- Identify the actual dedicated server profile, game version, running importer/service, database destination and backup location. Record the last complete mission and the server UUID from `Lobby2History/server-id.txt`. Keep the same UUID across service restarts.
- On the deployed GC Lobby scenario, verify **Collection Enabled** and **Playback Telemetry Enabled** before starting the world. Current GC Lobby source defaults both on. Run a short mission through lobby, briefing, match and after-action report, then close it normally. Confirm the profile produces closed payloads in `Lobby2Stats`, `Lobby2SessionLogs`, `Lobby2History` and `Lobby2Telemetry`. Check recording completeness and dropped records.
- If StatsIngest or another consumer already owns these folders, keep it running. Rehearse Website 2 against a private copy containing matched, completed payloads and their literal `.ready` markers plus the same server ID. Obtain the copy from a controlled capture before acknowledgment or a consistent snapshot. Two consumers on the live folders can split the records between databases.
- If a legacy service supplies player-history mailbox replies, its replacement and historical backfill are prerequisites for transferring ownership. A production rollout that needs both databases continuously updated requires a verified second delivery path with independent acknowledgments. A one-time copy validates the new stack only. Previously acknowledged payloads need an explicit backfill and reconciliation.
- If the live profile has no consumer, confirm disk headroom and preserve closed payloads and markers while preparing PostgreSQL and the worker. Active collection on the game server is the prerequisite for recovering a website outage.

## 2. Prepare Windows and PostgreSQL

Back up the current IIS configuration and legacy data. Record the old site's bindings, application pool, login callback and one working page. Use a clean checkout of Website 2 on a build machine with the .NET 10 SDK. Publish both applications:

```powershell
dotnet publish GC.Web.csproj -c Release -o artifacts/web
dotnet publish src/GC.Worker -c Release -o artifacts/worker
```

Install the x64 .NET 10 Hosting Bundle on the IIS server after IIS is installed. Coordinate any required IIS restart with the legacy site's operator. Copy the complete published folders to separate deployment directories, for example `C:\GC\Web2\web` and `C:\GC\Web2\worker`. Check that the web output includes `web.config` and `dist`. Keep archive, key ring and backups outside both deployment directories. [Microsoft IIS deployment guide](https://learn.microsoft.com/en-us/aspnet/core/tutorials/publish-to-iis?view=aspnetcore-10.0)

Install PostgreSQL as a persistent service or use a managed instance reachable privately by both applications. On a shared host use loopback and password authentication. For a remote database, restrict inbound access to the required hosts and validate its TLS certificate. In psql as the PostgreSQL administrator, create the following once, using distinct passwords at the prompts. Check existing role names first on a shared cluster.

```sql
CREATE ROLE gc_owner LOGIN;
CREATE ROLE gc_web LOGIN;
CREATE ROLE gc_worker LOGIN;
\password gc_owner
\password gc_web
\password gc_worker
ALTER ROLE gc_owner CREATEDB; -- initial database provisioning only
```

In a short-lived deployment shell supply `ConnectionStrings__Gc` from private configuration with the owner credential. Connection string shape: `Host=127.0.0.1;Database=gc_website2;Username=gc_owner;Password=<secret>`. From the repository, with the published web files present, run:

```powershell
dotnet .\artifacts\web\GC.Web.dll --setup-database
if ($LASTEXITCODE -ne 0) { throw 'Migration failed' }
psql -h 127.0.0.1 -U gc_owner -d gc_website2 -v ON_ERROR_STOP=1 -f .\scripts\Grant-Runtime-Access.sql
if ($LASTEXITCODE -ne 0) { throw 'Runtime grants failed' }
Remove-Item Env:ConnectionStrings__Gc
```

After initial creation, the PostgreSQL administrator can revoke CREATEDB with `ALTER ROLE gc_owner NOCREATEDB`. See [database locations, backup and restore](database.md). Repeat migration and grants for each schema upgrade after taking a backup. Give IIS the gc_web connection and the worker the gc_worker connection. Keep the owner password with the deployer.

## 3. Publish the second hostname in IIS

1. At the DNS provider verify the `new` A record points to the website server. Publish IPv6 only if the server is reachable over IPv6. Obtain a certificate covering the exact new hostname and configure renewal.
2. In IIS Manager create a dedicated application pool, e.g. GCWeb2, with No Managed Code, 64-bit enabled and Load User Profile enabled for Windows DPAPI. Create a new website using that pool and the published **web** directory. Add an HTTPS binding on port 443 with `new.globalconflicts.net`, Require Server Name Indication, and its certificate. Check any existing wildcard/default bindings. Serve the published application at this binding. Remove any forwarding rule on this hostname that sends visitors to another site.
3. Give the pool identity read/execute on the web deployment, modify on its private persistent key directory and read on the capture archive. Configure Application Initialization, pool start mode AlwaysRunning, idle timeout zero and site preload so Patreon refreshes run between visits. The capture worker starts separately.
4. Put the website's settings in one ACL-protected `appsettings.json` beside GC.Web.dll, outside dist. The website binary contains the built-in defaults. Use `GameControl.ApiKey` for the same private key as `website.apiKey` in the Reforger server's `GCLobby.json`. Service-scoped environment variable overrides use double underscores for nested keys, for example `GameControl__ApiKey`. Restrict secret files to administrators and their consuming identity, and preserve them across deployments.

If upgrading from a deployment that used `appsettings.Local.json`, retain the Discord credentials and other required values in the private `appsettings.json`. When only the older file exists, rename it. When both exist, edit the canonical file to keep the intended values. Updates leave the operator files in place.

For a first installation, copy the tracked `docs/examples/appsettings.example.json` from the repository or published web folder to `C:\GC\Web2\web\appsettings.json`. Edit the copy on the server. For the worker, copy `docs/examples/appsettings.Worker.example.json` to `C:\GC\Web2\worker\appsettings.Worker.Local.json` and complete the settings in section 5. On later deployments, preserve both private files. The applications read these JSON files directly. They also accept process environment variables, which take precedence over JSON. An `environment.env` file is not loaded.

| Web setting | Production value |
| --- | --- |
| AllowedHosts | new.globalconflicts.net |
| ConnectionStrings__Gc | Dedicated gc_web connection |
| Auth__KeysPath | C:\GC\Web2\data\keys |
| Ingest__ArchivePath | C:\GC\Web2\data\archive |
| Maps__StoragePath | C:\GC\Web2\data\maps |
| Ingest__Enabled | false for direct worker delivery |
| Discord__ClientId, Discord__ClientSecret | Community application's OAuth credentials |
| Discord__GuildId, Discord__DeveloperRoleId, Discord__AdminRoleId, Discord__BotToken | Discord server ID, optional Developer and Admin role IDs, and bot credential |
| Patreon__PublicOrigin, Steam__PublicOrigin | https://new.globalconflicts.net |
| Patreon__ClientId, Patreon__ClientSecret, Patreon__CampaignId | Patreon v2 client and numeric GC campaign ID |
| Patreon__CreatorAccessToken | Campaign owner's server-only credential for donation totals |

GitHub release packages use the repository variable `GC_DISCORD_GUILD_ID` as a fallback when IIS has no valid guild ID. A valid host setting takes precedence. The bot credential stays on the host.

Recycle only the new pool after configuration changes. Open the old site and the new site's `/api/health` and `/api/ready` over public HTTPS. Expect 200 from both new endpoints. A working landing page alone can conceal a missing database.

### Checkout deployment with Launch.cmd

For the Git-based installation at `C:\www\GC-Website-2`, use the existing HTTPS binding for `new.globalconflicts.net:443` and a dedicated application pool running as ApplicationPoolIdentity. Point the site at `artifacts\web` under the checkout. Run **Launch.cmd as administrator** under the Windows account that initialized the managed PostgreSQL cluster. The first successful launch registers the manual website updater. For each production launch, the launcher holds the IIS deployment lock while updating the checkout from GitHub main and starting the release. An incompatible settings edit or a failed GitHub check stops the launch before the build. The checkout lock keeps concurrent updaters out while visitors continue using the serving site. The launcher displays maintenance only from the IIS slot switch through revision and database readiness verification. It then checks the public homepage, Events and After Action Report. The launcher checks the published DLL revision, the IIS binding, the public site revision and database readiness. The managed database and worker still use the launcher after a server restart.

The launcher verifies the machine-wide .NET 10 runtime, ASP.NET Core runtime, IIS module and IIS configuration section. If any are missing, it installs or repairs the Microsoft Hosting Bundle using the signed installer and its published SHA-512 checksum. If Windows requests a reboot, restart the server and run Launch.cmd again. The checkout launcher uses the configured HTTPS binding and certificate.

The launcher builds the web and worker, runs the existing managed database migration, and publishes the web application to alternating `artifacts\iis\blue` and `artifacts\iis\green` folders. IIS starts the web application, and the worker runs in the background. Configure private web settings in the checkout's `appsettings.json`. IIS reads the checkout-root private file each time the web process starts. After editing Discord credentials, recycle the dedicated website application pool and check /api/auth/status. Give that pool read access to the private file. The launcher generates an access-controlled IIS settings file with the web database login and storage defaults. IIS takes only provisioned database and storage values from the generated snapshot. It checks the local HTTPS binding and database readiness after switching the site, restoring the previous published path if readiness fails.

Older checkouts can stop at launch because Git previously tracked `appsettings.json`. From PowerShell in the website checkout, run the following once. The repair advances the checkout and preserves operator files. The website reads its operator settings from `appsettings.json`.

```powershell
git fetch origin main
if ($LASTEXITCODE) { throw 'Fetch failed.' }
$repair = Join-Path $env:TEMP ("gc-checkout-" + [guid]::NewGuid() + ".ps1")
git show FETCH_HEAD:scripts/Repair-IisCheckout.ps1 | Set-Content -Encoding UTF8 -LiteralPath $repair
if ($LASTEXITCODE) { throw 'Could not extract the checkout repair.' }
powershell.exe -NoProfile -ExecutionPolicy Bypass -File $repair
if ($LASTEXITCODE -eq 0) { .\Launch.cmd }
```

On the managed game host, run **Launch.cmd once as the Windows account that provisioned PostgreSQL** to enroll full updates. Use an already elevated command prompt. The updater and worker use passwordless S4U scheduled tasks and can run while the account is signed out. Enrollment writes machine-encrypted database settings under the protected updater installation directory. The limited worker task receives only its own database login.

For website submission launches, sign in to Windows on the game host using that same account. The worker starts the **GC Website Desktop Mission** task in that account's interactive session. The dedicated server writes its live output to a visible console there. If the account is signed out, sign in and retry the submission.

On each push to main, the updater verifies the GitHub package digest, fast-forwards the checkout and runs the same launcher used by Launch.cmd. For packaged updates limited to website code, assets, documentation or IIS cutover scripts, the launcher checks the serving revision and readiness, stages the package with the existing protected settings, and switches IIS. PostgreSQL and the worker keep running. The post-switch checks include a database-backed Events API request. For releases with other changes, the launcher applies database migrations and runtime grants, rebuilds the worker, installs the matching IIS package with the host settings, and starts the worker in its own scheduled task. GitHub verifies the live revision, database readiness, Discord Member role lookup and a worker heartbeat after the launcher finishes. See `.local/managed-release.log` for launcher output. **Explore > Diagnostics > Refresh from GitHub** requests the same update. The separate managed PostgreSQL recovery task checks the cluster at startup and every two minutes.

### Manually requested website operations

On a checkout installation, enrollment registers the dedicated IIS recycle task and the launcher starts the GitHub catalog worker. In GitHub Actions, select **GC site operations**, choose `main`, and manually dispatch `update`, `restart`, or `refresh-missions` when needed. The CLI equivalent is `gh workflow run site-operations.yml --ref main -f operation=refresh-missions`.

The workflow sends a short-lived GitHub identity token to a fixed HTTPS POST route under `/api/operations`. The site checks the repository ID, branch, workflow identity, audience and dispatch event type. The publishing workflow dispatches the same update operation automatically. Restart recycles the dedicated website pool. Mission refresh wakes the catalog worker, which imports the configured repositories. The workflow checks the public revision, process instance or catalog timestamps as appropriate. Normal ten-minute reconciliation also runs if a worker is offline when notified.

### Remote diagnostics

Set `Discord:DiagnosticsRoleId` and `Discord:OperatorRoleId` to dedicated Discord role IDs in the private checkout settings and recycle the website pool. Assign the diagnostics role to the maintainer first. Existing Developer membership alone grants neither permission. An operator can also read diagnostics. After signing in, open **Explore > Diagnostics**.

The page reports the running version, database readiness, the worker's last recorded heartbeat (UTC), and 30 recent sanitized events from the site's Windows event source. A working login session and identity database are required. The operator action checks Discord membership afresh, validates the CSRF token and signals the existing updater. Its event records the operator's GC account ID. With the manual updater installed, another button press can retry a rejected release after its failure is resolved. Refresh the page to see later events.

Rerun the current updater installer on the checkout server to enable detailed release check, switch, verification and rollback events. The previously installed updater still supports the existing notification and error events.

### Manual website updates

For a separately managed release installation, once the site is serving HTTPS and `/api/ready` reports ready, enable updates once from elevated 64-bit Windows PowerShell on the server. Use the actual IIS site name. Both installer scripts ship in the published web folder.

```powershell
cd C:\GC\Web2\web
.\scripts\Install-IisUpdates.ps1 -SiteName 'GCWeb2' -PublicOrigin 'https://new.globalconflicts.net'
```

IIS serves the installed version immediately. The operator button signals a Windows scheduled task to compare its installed commit with GitHub `main`. GitHub Actions publishes a website ZIP for each commit. When the commits differ, the task downloads that commit's package, checks its SHA-256 digest and assembly version, and expands it beside the current release before switching the site's physical path. This keeps network and download time off the startup path. Activation restarts the application. The task verifies the running commit and database readiness and switches back if verification fails.

Keep private settings at the original `C:\GC\Web2\web\appsettings.json` location, or set the dedicated pool's `GC_WEB_CONFIG_PATH` to an absolute private JSON file. The installer pins an existing private file there across releases. Put site-specific IIS settings on the site or pool and use absolute paths for persistent keys, archives and imported maps. The versioned web folders contain the published application and its stock `web.config`. The worker and database migrations have separate deployment steps.

The scheduled task and Application event source are named `GC Website Update - <IIS site name>`. The task runs outside the application pool under SYSTEM and stores releases beneath `%ProgramFiles%\GC Website Updates\<IIS site name>`. Keep write access there restricted to administrators and SYSTEM. Event 101 records update errors. To retry a release that failed readiness, fix the cause, remove that site's `failed-version.txt` and run the scheduled task. To hold a version, disable the task before recycling the site. Keep the original settings directory and the current and rollback releases when reclaiming disk space.

## 4. Connect Discord and Patreon

In the [Discord Developer Portal](https://discord.com/developers/applications), open the community-owned application. Under OAuth2 add `https://new.globalconflicts.net/auth/discord/callback` as the callback for this website. Website login requests identify. Install the application's bot into the intended guild for membership lookups. Use the existing bot token if already installed. Role lookup needs neither Administrator nor Manage Roles. In Discord enable Developer Mode and copy the server ID and the Developer and Admin role IDs. Assign these roles only to people trusted with the website's privileged operations, including data removal. For each unset role ID, the website resolves the unique matching role name in that server.

Visit `/account.html`, sign in as an ordinary member and confirm the private admin API denies access. With a Developer-role account verify the inspector opens. Remove the role from a test account and verify access expires after the positive cache window (30 seconds). Confirm legacy login still works. A first Discord login creates a Website 2 account; legacy records require an explicit identity migration. [Discord identity details](discord-identity.md)

In the [Patreon client portal](https://www.patreon.com/portal/registration/register-clients), register the exact redirect `https://new.globalconflicts.net/auth/patreon/callback` on the campaign's v2 client. Retrieve the numeric campaign ID using the owner's campaigns endpoint. Account linking uses identity and identity.memberships. The separate creator token for campaign-wide totals needs campaigns and campaigns.members. From a signed-in website account link a consenting test patron under Connected accounts. Check status and timestamp, then check `/donations.html` after a refresh cycle (about 15 minutes). Confirm amount visibility and anonymity preferences before announcing the page. Replace the default $100 estimated budget with approved costs through Donations:Costs. [Patreon setup](patreon.md) · [Donation totals and privacy](donations.md)

## 5. Run the capture worker continuously

For the same-host setup, use a dedicated Windows service identity with Log on as a service, read/execute on the worker deployment, access to read payloads and create locks/remove acknowledged markers in the selected outboxes, and modify access to the archive. Configure the worker independently, e.g. with a private `appsettings.Worker.Local.json` beside its executable and the explicit content root below. Start with the rehearsal profile.

```json
{
  "ConnectionStrings": { "Gc": "Host=127.0.0.1;Database=gc_website2;Username=gc_worker;Password=<secret>" },
  "Delivery": { "Enabled": true, "ProfilePath": "C:\\GCData\\RehearsalProfile" },
  "Missions": { "Enabled": true },
  "Telemetry": { "Enabled": true },
  "Ingest": {
    "ServerId": "<UUID from this profile's Lobby2History/server-id.txt>",
    "ArchivePath": "C:\\GC\\Web2\\data\\archive"
  }
}
```

On the worker host, in elevated PowerShell, register the published executable once. Supply the provisioned Windows service identity in the credential prompt. Configure recovery in Services to restart on first and subsequent failures. If the game runs on another host, place the worker with the game and provision private database and archive connectivity; use an archive path accessible to each identity on its respective host.

```powershell
New-Service -Name 'GC Worker' -DisplayName 'GC Website Capture Worker' -StartupType Automatic -Credential (Get-Credential) -BinaryPathName '"C:\GC\Web2\worker\GC.Worker.exe" --contentRoot "C:\GC\Web2\worker"'
Start-Service 'GC Worker'
Get-Service 'GC Worker'
```

Direct delivery needs no public intake token. It archives closed files and commits receipts before acknowledging ready markers. Mission and telemetry jobs project receipts for the website. After the rehearsal succeeds and ownership is clear, stop the new worker, switch its ProfilePath and ServerId to the approved live profile, and restart it. Keep the game writing throughout. [Pipeline behavior and cutover limits](mission-pipeline.md)

## 6. Prove capture and recovery before announcing the URL

- In the inspector, match the rehearsal mission and recording IDs. Check statistics, session events, mission history and telemetry individually. Confirm receipts become projected, the recording closes and counters match the source. An HTTP 202 or fresh heartbeat alone proves less than this.
- On the rehearsal profile, stop the worker while the game writes a batch. Verify the marker remains. Restart, verify the backlog drains and the batch appears once. Stop only the Website 2 IIS pool during another capture and verify the worker keeps archiving. Restore the pool and verify the mission appears. Reboot during a maintenance window and confirm automatic recovery without an interactive login.
- Monitor the 30-second heartbeat in gc.worker_heartbeat, oldest pending marker during active missions, accepted receipts awaiting projection, rejected/failed receipts, gc.delivery_failures, and disk space on both profile and archive volumes. Alert staff when the worker misses several heartbeats or backlog age keeps growing. Check the first real event under normal player load.
- Schedule off-host PostgreSQL backups and coordinated snapshots of archive bytes, outstanding profile files, persistent keys and recoverable service identity/configuration. Choose retention and alert thresholds from actual event volume. Rehearse a restore into isolation and open a known recording under the restored site's identity. Preserve source data until reconciliation and restore succeed.
- To roll back a web release, stop only the Website 2 pool and restore a schema-compatible build. Keep capture running. For a worker rollback, stop delivery while the game buffers files and verify disk capacity. Record the last acknowledged batch before changing consumer ownership. Never restore an old database over new receipts without reconciling the archive and intervening deliveries.
