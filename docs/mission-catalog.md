# Mission catalogue

Open `/missions`. Definitions come from the configured GitHub repositories; a played session remains a separate identity. The catalogue currently polls each source on worker startup and every ten minutes. This is bounded eventual consistency, not an instant webhook. `Launch.cmd` starts both the website and the worker when the private worker config exists.

## Startup and download sizes

The web process can serve a saved public catalogue while it rebuilds play history. The saved copy must match the current listed mission revision and be less than ten minutes old. The usual stale indicator applies after two minutes. Changes to download sizes update the response without recalculating play history. Increase `CatalogBrowseCache.Format` when changing the public response incompatibly.

The web process saves validated public Workshop releases in `gc.workshop_addon_cache`. It rebuilds packs from the current catalogue roots on startup. A restart preserves each release’s original ten-minute freshness window. Renewal begins after eight minutes. A failed renewal leaves the original expiry unchanged.

While the first Workshop check runs, the site keeps serving the matching public snapshot until it reaches two minutes of age or the mission revision changes. A cold install can display sizes from installed projects immediately. The public snapshot is never used to authorize launches or verify installation.

An exact total requires a complete dependency graph and known sizes. A lower bound is marked ≥. If both live and installed lookups fail, a previous Workshop observation up to 24 hours old can contribute to an estimate marked ≈. Estimates cannot verify dependency coverage. Missions without verified runtime roots have no total. Launch checks and server inventory still use their own authoritative sources.

## Configuration

Copy `docs/examples/appsettings.Worker.example.json` to `appsettings.Worker.Local.json` in the website root. Set its database connection using a worker account. The file is gitignored and must stay private. The worker's working directory must be this root (including when installed as a Windows service). Environment variables override the file. Apply migrations with the schema-owner account, then `scripts/Grant-Runtime-Access.sql` using the correct runtime role names.

`Catalog.Sources` contains repository and branch. In GitHub mode the list follows the configured repositories and hides the local test library after successful sync. GC mod catalogs prefer `dev`, including installations previously configured for `master`. When GitHub reports that `dev` does not exist, the importer tries `main`. The standalone training repository may use `master` if both branches are absent. Mission headers, companion catalogs, worlds and addon metadata come from the same commit. No GitHub token or webhook setup is needed for these public repositories. Private repositories are not supported in this slice. Do not enable multiple copies with different source configurations; source advisory locks prevent simultaneous refreshes but do not arbitrate configuration differences.

Enable `Missions.Enabled` with the private `Ingest.ArchivePath` to project received statistics/history and backfill team details from existing validated archives. Delivery and telemetry projection retain their separate configuration switches; catalogue synchronization does not enable file delivery implicitly.

## Metadata and updates

The importer pins a complete GitHub tree to a commit, reads `Missions/**/*.conf` and the paired `.conf.meta`, and stores native scenario/world GUIDs. The actual path wins over stale `Name` paths inside meta files. Each validated snapshot replaces that repository's active listing in a single transaction. Headers removed from GitHub disappear from the mission list, search, filters and ballots. Their records remain available by direct link with launching disabled. A returning scenario with the same GUID recovers the same catalogue ID. The worker also reconciles previously listed archives on an unchanged source commit. Failed fetches, empty or truncated snapshots and duplicate IDs leave the last successful list intact and expose an error in `/api/catalog/status`.

An invalid individual header/sidecar produces a visible source issue. Its previous valid definition is retained, if present; a new malformed header is omitted. A valid mission header missing its .conf.meta is listed by name with launch disabled until its native identity arrives. Duplicate native scenario IDs or a truncated tree reject the snapshot. Importer version changes reparse cached definitions.

Metadata comes from the native Lobby2 `m_GC_Catalog` block, existing GC `m_GC_Metadata`, and optional authored sidecars named `Example.conf.metadata.json`. Explicit sidecar fields override header values; omitted fields preserve header values. Recognized title prefixes are only the legacy mission-type fallback:

```json
{"tags":["Infantry","Night","Combined arms"]}
```

The mission archive preserves the old website's manually maintained tags alongside its other historical metadata. Current tags and player limits still come from the live catalogue sources. Native header player counts remain unknown when absent. Mission descriptions preserve Enfusion string continuations.

## Old website history

The 29 December 2026 snapshot uses the old website's public mission lists, Reforger mission details and server chart. It contains no accounts, participant lists, votes or notes. Open `/missions/archive` or read `/api/catalog/archive?game=reforger`. Use `game=arma3` for the separate PBO archive.

- Reforger has 285 entries. The 268 reviewed links contribute 967 plays to current missions. The 16 retired missions keep 50 plays in the archive. A merged Stashed Cache alias points to its surviving entry without contributing a second copy.
- Each link requires the repository, the target scenario GUID and the old world GUID. The original path agreed at import. Loose Ends had no old scenario GUID, so its unique world and matching path identified the pinned scenario. A future rename preserves the link. Changing either GUID requires review.
- Of 1,017 plays, 384 have individual records. The earlier 633 survive as 197 totals with a last known day. The detail page shows each earlier total once and omits it from time-window queries. `lastPlayedDay` takes precedence over the ordering timestamp. A title match in the old server chart flags possible activity without adding plays.
- The [Arma 3 archive](/missions/archive?game=arma3) has 831 missions and 1,874 dated plays. Search by name, terrain, tag, era or ID and filter by type, terrain and player count. Select a mission title to see its history. The snapshot contains records only. No Arma 3 entry affects Reforger totals.

Migrations 056–058 are additive and run under the existing migration lock and checksum ledger. The seed verifies the totals in the migration transaction. It creates no server sessions, recordings or launch requests. Keep the published snapshot immutable. Apply any later correction in a new migration using the game, source ID and source event ID. Compare archive totals with the sum of `legacyPlayCount` on `/api/catalog/browse` for the currently linked subset. The legacy snapshot is independent of the worker's repository sync.

The catalogue and game ballot count a current session once when it is completed or a populated interval in its latest statistics overlaps the GAME phase. Last played shows a short month, day and year in the catalogue and mission summary. Timed plays keep their full timestamp for sorting and show the local calendar date. Historical day-only values stay on their recorded day across time zones. The individual play list keeps known times and also shows idle or incomplete captures with no play credit. Average durations, participants and recent media activity still use current records only.

## Finding missions to play

The type filter excludes Training, Testing and Broken by default. Untyped headers from the training repository are treated as Training. Choose All types to include all three. Clear restores the defaults.

**New missions** opens `/missions?history=new`. It shows regular GC missions first seen by this website in the past 30 days with no confirmed play. The first import of each repository and entries found in the old catalogue are excluded. The Added column shows the original catalogue day and sorts newest first. Repository edits and restores with the same GUID preserve that date. A mission may appear before its pack reaches the server. Missing headers and add-ons keep their warnings.

A session without a confirmed play stays visible with the number of sessions. A title seen only on the old server chart has a separate label. These signals do not establish a play. The New missions view keeps them visible so GMs can investigate. First picks applies the stricter checks below.

- `/missions?history=first` shows regular GC missions with no recorded plays or unresolved activity, the correct installed header and all declared add-ons present. `history=none` broadens the search. `history=review` isolates zeroes with session or chart evidence. Missing records cannot prove a mission was never played.
- **Recently updated** opens `/missions?history=updated` and sorts regular missions by Last updated, newest first. Migration 059 seeds the prior 30 days from changes merged into dev. Later dates reflect the catalog sync that detected a changed header, companion file or world layer. Initial additions, parser-only rebuilds and play history do not count.
- The Mods menu compares verified dependencies with the server installation and the GC Workshop pack independently. Installed mods and In pack require full coverage. Missing mods and Not in pack require at least one missing or extra mod respectively. `/missions?server=new` shows missions using a Workshop ID first seen in the past 30 days. The initial successful scan establishes a baseline without assigning installation dates. Updates and reinstalls keep the original date.
- `/api/catalog/installations` reads the last scan of the configured server's GC Missions Dev resource index. The website checks it every minute and matches the scenario GUID and path. A failed or incomplete scan keeps the previous observations. The page suspends installation filters when the scan is stale or unavailable. Unknown add-on coverage cannot qualify for First picks. This check does not launch a mission.

## Session links and access

New Lobby2 history includes `scenarioResource`, read from the native mission header. Exact scenario GUID links a session to a definition; older history may link through a unique world GUID. Ambiguous matches remain unlinked. Names and display names never establish identity. A mission world can have multiple scenario definitions.

Statistics retain the latest cumulative snapshot, including assignment intervals and roles. Session history contains commander intervals, factions, explicit outcome and winners; unknown outcomes remain unknown. A participating team not listed among explicit winners is labelled “Did not win.” Player counters shown in team lists are labelled session totals because a player may switch teams. Arma player identity links data within a session; Discord account association still needs a verified Arma account-linking flow.

The catalogue and basic play counts are public. Session lists, session details and playback are available to signed-in users with the GC Discord Member role or the configured Developer role. The website resolves Member by its unique role name, or by `Discord:MemberRoleId` when configured. Player administration keeps its existing permissions. No authentication is bypassed by a replay link. The link selects its exact recording even when older than the first recording page.

## Server API

The server uses the existing HTTPS machine credential configured under `Ingest` (`Enabled`, `ApiKey`, `ServerId`, `ArchivePath`). Send `Authorization: Bearer <server-key>`; never place this key in a player client or public browser script.

- `GET /api/v1/catalog?search=&tag=&offset=0`: up to 50 definitions, `scenarioId`, metadata, counts and `nextOffset`.
- `GET /api/v1/catalog/{id}`: full definition.
- `GET /api/v1/catalog/status`: source commit/check/error/issue state.
- `GET /api/v1/catalog/{id}/sessions?offset=0`: only the authenticated server's sessions.
- Existing `/api/v1/missions/{sessionId}`, `/players`, `/events` retain session semantics and server scope.

The website queues the native scenario resource from GitHub for an available mission. Operators publish the add-on separately. The game-server worker reports the launch outcome. Archived entries and headers awaiting a native scenario ID appear with `available:false`.

## Local test library

The default worker imports the GitHub sources, including on installations with the old local-only `Catalog:Enabled=false` setting. Set `Catalog:Mode` to `local` only for an explicit local test library. In that mode: The worker reads the paths in `Catalog:LocalMission:Manifest`, and `Header` at startup and every ten minutes. Refresh mission metadata in Workbench after editing the mission. The list and detail page use the same imported record.

To reproduce after applying migrations, run the website executable with the schema-owner connection and arguments `--import-local-mission data/mission-catalog/arland-lobby.json --replace-mission-list`. Run from the checkout. This hides prior entries and upserts the test definition without changing its identity on repeat imports. Omit the replacement flag to add a definition without hiding others.

The manifest is authored test metadata. Tags Testing/Lobby2 describe this test entry; author and capacity are unknown. World GUID comes from Lobby2 worlds/examples/arland/Arland_Lobby.ent.meta. The local world-only definition keeps scenarioId null and available false: the server must not offer it as a launchable scenario. Its authored metadata now comes from Lobby2 `Configs/Missions/ArlandLobby.conf`, an unlisted authoring example; this local import does not invent a launchable scenario GUID. Public UI shows Test mission rather than Archived. Once a real mission header is authored, import its actual scenario identity.

Legacy Workbench history using the exact authored $Lobby2 world alias can match this definition. Alias matches must be unique across all stored definitions; names and terrain names are never used for matching. Hidden definitions continue participating in ambiguity checks. Session statistics and history use the same Member access policy. Summaries count recorded sessions, distinct player identities, recordings and cumulative player counters without synthesizing missing values.

## Categorized authored metadata

Local manifests and repository .conf.metadata.json sidecars support:

```json
{
  "missionType": "COOP",
  "objectives": ["Convoy", "Search & Rescue"],
  "mods": ["Lobby2"],
  "assetTypes": ["Infantry", "Helicopters"],
  "tags": ["Night"]
}
```

Mission types: COOP (CO-OP), TVT, COTVT, TRNG (Training), LOL, TEST (Testing), BROKEN. Objective suggestions include Defense, Attack & Defend, Assault, Convoy, HVT, Sweep, Hostage, Delay, Search & Rescue. Multiple objectives are allowed; custom authored objective labels are supported. Categories remain distinct in metadata while all values join the tag filter. Native mission header description and player capacity retain their existing source; local manifests use description and maxPlayers. Missing data is shown as Not specified, never inferred from a prior session population.

Arland Lobby is labelled TEST. Its objectives and assets are unspecified pending authored or verified exported metadata; Lobby2 is known from its owning addon. Mods here are authored metadata, not an exhaustive dependency scan. The experimental Lobby2 placed-content scanner is not automatically run by this website importer.

## Native Lobby2 / GC contract (version 1)

Lobby2 `GC_MissionHeader.m_GC_Catalog` exposes mission type, objectives, minimum/recommended players, era, player equipment, mod names, and Factions (`m_aFactions`). Header `m_iPlayerCount` supplies maximum capacity when explicitly serialized. Manual Tags, Map Name, Required Addon IDs and mission grouping fields are hidden legacy serialization fields, not authoring inputs. Existing saved data remains readable for compatibility. New faction entries override old `m_aForces` when present. Description, detailed rules and preview-resource references use standard header fields. Preview resources are retained as resource references; this slice does not convert game images for the browser.

The importer also reads existing GC `m_GC_Metadata`: forces, era, special player-used assets and mission groups. Legacy opposing forces are **not** automatically labelled playable. New force entries carry optional playable/AI-only status and intended player slots; these describe the mission and do not modify its actual slot configuration.

The normalized JSON contract below also retains legacy fields for older imports. The website no longer displays manual tags, declared addon IDs or mission groups. Map names are resolved from the mission world against the same registered map identities as playback; unknown or conflicting matches remain unknown. Only map names and world suffixes are exposed publicly, not protected replay assets. A registry lookup failure does not block the mission list. Faction display merges declared details with configured/placed factions from saved metadata, without inferring player slots. Mod names are not treated as addon IDs; complete transitive dependencies remain unimplemented.

The normalized JSON fields accepted by repository sidecars and local manifests are:

```json
{
  "schemaVersion": 1,
  "missionType": "COOP",
  "map": "Arland",
  "minPlayers": 12,
  "recommendedPlayers": 24,
  "era": "1980s",
  "objectives": ["Convoy", "Search & Rescue"],
  "assetTypes": ["Trucks"],
  "mods": ["Lobby2"],
  "requiredAddonIds": ["6A115D5DFF7ED870"],
  "forces": [{"faction":"US","forceType":"MOTORIZED","playable":true,"slots":32}],
  "missionGroup": {"id":"Convoy variants","similarity":0.75},
  "tags": ["Night"]
}
```

Counts must be positive when supplied, ordered minimum <= recommended <= maximum when each is known, and at most 10,000. Native optional counts use zero for unspecified; JSON uses omission/null. Force `playable` omission/null means unknown, not AI. Similarity ranges from zero to one. Objective labels are suggestions, not a closed enum. Unknown versions, invalid counts/types, duplicate native fields and unresolved config inheritance are rejected with the existing source-issue/last-good-version behavior.

Repository publication: save and commit the mission `.conf` plus its `.conf.meta`; the existing worker fetches it on startup/every ten minutes when `Catalog.Enabled` is true. No manual website import button is needed. Standard and subclassed serialized mission headers are supported. Inherited configs must be published as resolved headers; the importer is not an Enfusion resource inheritance engine.

Compact headers mark `m_bExternalCatalog 1` and keep their roster, faction, asset and start-time summary in a sibling `<header>.conf.catalog`. GitHub import reads both at the same commit and rejects missing or mismatched summaries. The server reads the runtime addon GUIDs in the header. Catalogue dependencies for compact headers use those runtime roots and authored requirements. GC Missions Dev entries without a verified runtime list stay visible with a dependency status and are unavailable for launch or voting. Editor captures never supply required add-ons. Replay events remain keyed to their session. When a mission-level force composition is absent, a consistent authored force style supplies its searchable composition tag. Mixed and unspecified force styles supply no such tag.

In legacy headers, generated world content is optional and embedded in the native mission header as `m_GC_GeneratedMetadata GC_GeneratedMissionMetadata`. Its fields include `m_iSchemaVersion`, `m_sWorld`, `m_sCaptureScope`, limits, factions, slot rows, detected assets, addon provenance and starting-time evidence. The header hash covers generated changes. The importer verifies world identity/version and retains a bounded summary under `metadata.generated`; prefab detail rows are excluded from public catalogue responses. Native attributed defaults (including zero slot indexes and false booleans) are respected. Header reads are bounded to 8 MiB. Detected assets never become player equipment, player capacity, objective tags or complete required dependencies. The collector covers one mission subscene and excludes runtime spawners and other subscenes. Save/refresh before publishing; a repository commit does not prove the scan was refreshed. Old `.ent.metadata.json` files are no longer fetched. Refresh existing missions in Workbench, verify the embedded data, then remove those exports.

TilW conditions, hidden objectives and game-ending instructions are not copied into public metadata or guessed into semantic objective tags. Effective time/weather extraction, transitive addon dependency resolution and historical definition-version snapshots remain separate work. Existing session history/outcomes/statistics are preserved independently.

### Local Arland proof

Run from the website checkout using the schema-owner connection:

```powershell
dotnet artifacts/build/web/bin/Release/net10.0/GC.Web.dll --import-local-mission data/mission-catalog/arland-lobby.json --mission-header "C:\Users\Gray\Documents\My Games\ArmaReforgerWorkbench\addons\Lobby2\Configs\Missions\Gray\ArlandLobby.conf"
```

Generated content is read directly from the supplied native header. `--mission-content` is retired and rejected. These are explicit local CLI file inputs, never remote-controlled server paths. The manifest retains stable local identity and historical world aliases; the header supplies mission metadata. This updates Arland without listing old repository missions or deleting history. Explicit local mode skips repository synchronization.

### World-derived slots (2026-11-03)
GC catalogue minimum/recommended counts and manual forces are retired. Player Count on the mission header supplies capacity. The optional world sidecar now contains playerSlots (group, index, faction, prefab, name, loadoutFaction); website intake validates these and mission details lists them. Mission and slot metadata retain faction keys. The catalogue returns English display names in `metadata.factionNames`, indexed by those keys. English names come from faction configurations and English string tables; a metadata sidecar can supply mission-specific labels. The mission mods page lists required mods and additional captured add-ons. Loadout prefab references are authored choices, not resolved runtime variants or full inventory snapshots. Regenerate with Save Mission and Metadata; Ctrl+S alone does not refresh the sidecar.
