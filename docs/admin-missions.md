# In-game admin mission requests

Apply database migrations through the existing `--migrate` workflow, then reapply `scripts/Grant-Runtime-Access.sql` before using the new routes. Migration 012 adds `gc.mission_launch_requests`; migration 014 adds worker claims and outcomes. The runtime web role needs select/insert/update on that queue and column-scoped update permission on catalogue availability for PostgreSQL's shared row lock. The process worker is a separate GC Tools product, not bundled into the website.

The `/api/v1/catalog/selection` routes use the same private `GameControl:ApiKey` as voting. If no game-control key is set, an enabled Ingest configuration can supply the legacy key. The game server checks native admin login before forwarding requests. Selection launches use the same launch target as voting.

- `POST /query`: `{ "search": "", "offset": 0 }`. Searches names, tags and minimum/maximum player counts; returns 25 rows and `nextOffset` (-1 at the end). Includes unavailable and unlisted catalogue entries for admin inspection.
- `GET /{missionId}`: full description, tags, thumbnail resource and declared add-on IDs.
- `POST /launch`: `{ "requestId": "UUID", "missionId": "UUID", "requesterIdentity": "game identity" }`. The authenticated game server supplies the requester after checking native admin login. Validates current availability and scenario identity, snapshots the launch metadata, and returns `status: queued`.

Responses use `{ "version": 1, "chunks": ["..."] }`: concatenate the strings to obtain JSON. Each chunk is bounded for game RPC transport and preserves Unicode pairs. Neither description nor tag text is silently truncated.

Launch request IDs are idempotent and bound to the server, mission and requester. Concurrent queue updates serialize per server. A new request cancels that server's previous **queued** request only. Already claimed/running requests are not cancelled. A retry returns the original status; identity conflicts return 409. Network failure is not evidence that nothing was queued.

The immutable manifest records the scenario resource, normalized `requiredAddonIds`, source metadata, dependency coverage and `execution: pending-worker`. Legacy data retains `declared-only` coverage. The external worker resolves the owning addon, dependency closure and versions, validates its trusted deployment, and acknowledges execution. Do not treat partial authoring evidence as exhaustive or fall back to all installed mods. No commands or machine paths are accepted from game clients.

## Dedicated worker handoff

In **Load mission**, enter a Workshop release beside any enabled mod, including
a required mod. For example, find Global Conflicts Missions Dev and enter
`1.0.19`. Queuing a launch saves each selected version for all operators and
missions on that server. Clear a field and launch to restore Latest. Excluded
mods keep their settings. Reset reloads the default pack and shared versions
from the open dialog. Reopen the dialog if another operator has changed them.
Personal packs stay in this browser. Applying one previews its version changes
before launch. The server template stays unchanged.

Mission selection now snapshots the scenario, normalized required addon GUIDs,
source repository and catalog source fingerprint, plus dependency coverage, into the durable request.
Schema-2 authoring evidence maps nested-resource addon IDs through its loaded-addon
GUID table. The importer unions those GUIDs with explicit requirements; it does
not include every addon that happened to be loaded in the editor. Coverage remains
`authored_container_graph_partial`, not a certification of dynamic dependencies.

These machine endpoints accept the configured launch worker credential. Installations using the original Ingest setup can continue using its server-scoped credential.

- `POST /api/v1/catalog/launch-worker/claim`, body `{ "claimId": "<uuid>" }`:
  returns an assignment, 204 when no request is queued, or 409 when another claim
  owns a running request. Repeating a claim returns its original assignment.
- `POST /api/v1/catalog/launch-worker/<requestId>/result`, body containing
  `claimId`, `status` (`completed` or `failed`), `summary`, `planSha256` and
  `processId`: records a server/claim-bound outcome. Success requires a plan hash
  and process ID. An identical retry is accepted; contradictory outcomes are not.

Claims do not expire automatically. The external server worker must retain its
claim before making the request and reconcile ambiguous process ownership after
a crash. A new selection cancels queued requests but never steals a running one.
The website records the worker's outcome; it does not inspect game processes or
certify engine readiness itself. Website roles do not authorize these routes.

## Website mission launch

The mission page shows public play dates, durations, recorded player counts, status and outcomes. Winning teams use reported faction results. A winning commander is shown when command history covers the end of the play. Date and status filters apply before pagination. Detailed session links use the existing records permission. The mission header shows **Load mission** to Staff, Arma GM, Developer and Admin. Configure the corresponding Discord role IDs with `Discord:StaffRoleId`, `Discord:GameMasterRoleId`, `Discord:DeveloperRoleId` and `Discord:AdminRoleId`. Each unconfigured role must match a unique name in the guild. POST requests validate the signed-in account's role against Discord again and require the website CSRF token.

The website queues the selected catalogue ID for its configured launch server. The browser follows that request through queued, running and terminal states. The request records the website account UUID. The server identity, executable, config and mod selection come from trusted server-side configuration. Run the GC Lobby dedicated worker on that host with its `startMission` settings to use Start-GCMission. Special missions can use a separate catalogue repository and an operator-configured native mission profile.


### IIS and Reforger on the same Windows host

Run the updated website checkout's `Launch.cmd` from the signed-in Windows desktop. This starts the website worker and applies its local database grants. In the default Windows setup, **Load mission** queues the selected GC mission for this worker. The first launch opens a **GC Lobby mission** console on the signed-in desktop. Later launches clear and reuse that window. Closing it can stop the active server. The next launch opens a replacement. Each request runs a verified copy of `C:\ArmAServers\scripts\reforger\Start-GCMission.bat` with the background pause disabled and keeps its own launcher transcript. GC Lobby resolves its header from GitHub and selects the config and required mods. Its default config is `C:\steamCMD\steamapps\common\Arma Reforger Server\configs\new-modpack.json`. Keep the Windows user signed in to see the console. At worker startup and before each new mission, the shared host checks the installed batch against the GC Lobby revision approved for this worker. It downloads a replacement only when needed, verifies its SHA-256, and keeps the previous batch beside it as a .bak file. A failed repair is reported on the mission request and retried on the next launch. Managed updates that include worker changes also rebuild and restart the worker. The website records completion after the launcher returns a matching mission startup receipt.

The shared-host setup requires no pairing key or separate GC Lobby listener. Existing installations with explicit remote launch or intake settings retain their configured server routing.

### Connect a separate GC Lobby game host

1. In the website's private configuration, set `MissionLaunch__ServerId` to a stable UUID for the game server and `MissionLaunch__WorkerKey` to a randomly generated secret of at least 32 characters. The equivalent JSON keys are `MissionLaunch.ServerId` and `MissionLaunch.WorkerKey`. If intake is already enabled, use its existing server UUID. The dedicated key authorizes worker claims, progress and results only. Telemetry and recording storage are optional.
2. On the interactive Windows game host, update GC Lobby and open `external/Listen-For-Website-Missions.bat`. It accepts the shared key from `GC_MISSION_LAUNCH_KEY` or a private prompt. Keep this listener running.
3. When it receives a GC mission, the host opens a command prompt running `external/Start-GCMission.bat` with the selected header and `C:\steamCMD\steamapps\common\Arma Reforger Server\configs\new-modpack.json`. The worker keeps a transcript under `C:\GC\private\mission-launch-state`.
4. Sign in with the configured Discord launch role, open a mission, choose **Load mission**, and confirm. **Queued** means the request is waiting for the worker. **Mission loaded** means the launcher acknowledged startup. If startup fails, the worker's private state directory contains the launch log.

For GC Missions the launcher combines the GitHub Dev header's requirements with the server template's mod list and leaves Workshop versions unpinned. Reforger checks for updates, downloads missing or outdated addons, and mounts the native dependencies. For other repositories use GC Lobby's mission-specific profiles. The website supplies the selected scenario, verified world path when available, and known required addons, including the terrain. The game host owns its executable, settings, published addons and startup verification.

## Website launch packs

Open a mission and choose **Load mission**. The controls apply to this request only.
Choose a **Mod pack** to refresh the checklist. Switching packs clears manual
edits. GC missions start with Standard GC. Prop Hunt and World War II keep
the server defaults on GC missions and add their respective mods. World War II
replaces the default US and USSR factions. Native missions start with Mission
only. Reset restores the original selection.

**Mission mods** shows the scenario and selected pack additions. **GC core**
groups the server configuration with GC Core and Lobby. **Other mods** holds
the rest of the library, including installed server mods even if no mission
lists them. The website worker scans the addons folder beside the capture
profile every 30 seconds. Set `GameHost:AddonsPath` for a custom location.
Only mod IDs and labels are shared. Installation alone never enables a mod.
Search by name or Workshop ID across all groups.
Checked, grayed-out entries are required. Uncheck an editable mod to remove
it from the launch list. Reforger may still load it as a dependency.

Under **Launch options**, save up to twelve packs of enabled editable mods in
this browser. Applying a saved pack adds its mods to the current mission's roots.
**Allow missing mission mods** defaults on for GC missions and off for native
missions. Missing downloads can leave loadouts incomplete. Terrain or script
errors can still prevent startup. Use **Review mods** after a failed launch
to find the reported mod and uncheck it if editable.

Migration 047 adds the sanitized baseline to game host status. The worker reads
only mod IDs and labels for this feed. Hosts running a separate managed Python
worker need the GC Lobby launcher and worker from 97bfa5c3 or later. The local
website worker downloads and verifies its pinned launcher automatically.

## Adding missions and packs

Choose **Add** beside the catalog filters. **Mission** accepts one scenario.
**Include mod pack** copies the pack’s Workshop IDs into the mission’s required
mods when you save. The Standard GC pack here contributes Core and Lobby. Host
baseline settings still apply separately at launch.

Choose **Mod pack** to save one or more Workshop IDs or links without a
scenario. You can also pick installed server mods. The new shared pack is
selected when you return to the Mission or Game mode tab. The archive is
available under **Administration → Missions → Mission archive**.

## Game modes and seeders

On the shared Windows launcher, choose **Missions → Add → Game mode**.
Use a blank profile for any Workshop mode, choose a starter template, or import
a Reforger config. Templates are examples and create no catalog entries until
saved. Only add mods needed on every map to **Required mods**. Config import
copies every listed mod there, so move optional downloads to a pack before saving.
The first scenario identifies the public catalog entry and stays fixed when editing.
Add other maps by label and scenario ID. Each uses the same required mods and settings.
All plays share one catalog profile. The Seeder flag adds a filter and does not
start the server or schedule a switch.

Choose **Mission only** for the smallest launch. **Standard GC** includes the
host baseline plus GC Core and Lobby. The built-in **World War II** selection
adds the factions addon to a native scenario. For a full themed collection,
create a shared pack from the desired Workshop IDs. Shared packs are immediately
available to other operators, including on regular missions. Save revisions
under a new name and change the profile default to adopt them. Browser packs
remain local. Extra pack mods are active during play and can affect gameplay.

**Load mission** selects a map and a pack for this request. Reset restores both
profile defaults. Required mods stay locked. Incompatible IDs are checked against
the selected roots and again against the actual launcher configuration before
handoff. Dependencies resolved later by the engine and gameplay compatibility
still need testing. Start with the mode alone, then test each intended pack.
The website stores only the supported player limit and third-person preference,
never arbitrary launch arguments, credentials, paths or config fragments.
The player limit applies to profiles only. Blank settings inherit the host values.

Use **Edit game mode** to revise the entry, or export JSON and import it under
a different primary scenario. Shared pack references are specific to this site.
Queued launches keep the selected scenario, required mods, settings and source
revision. Standard GC resolves the host baseline at launch time. Separate remote
workers do not support these profiles. Apply migration 051 and the updated runtime
grants with the web and worker release.

### Add a Workshop mode

Choose **Missions → Add → Game mode** or go to /missions?add=mode. Select a
Workshop mod or paste a Workshop ID or link and click **Look up**. Check its
playable scenarios, then choose **Use selected scenarios**. This lookup reads
public Workshop data without installing the mod. Use **Choose server mods**
to search and check additional required mods. Shared packs have their own checklist.
The first checked scenario becomes the primary map. Review the required mods,
choose the pack and save. This adds a catalog entry without launching it.

Migration 052 adds a scenario inventory to the host's 30-second addon scan.
The picker lists all installed mods. When scenario metadata is missing, selecting
a mod queries its public Workshop listing on demand. If the host
doesn't have the mod yet, import its ServerData.json from your local Reforger
addons folder and choose the scenarios. For a mode distributed separately
from its maps, select the addon with the playable scenario and add any other
required Workshop IDs to the profile. Adding a script mod alone cannot convert
an unrelated scenario into a playable game mode.
