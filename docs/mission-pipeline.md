# Four-stream mission pipeline

The website worker owns private delivery and projection; the public website never reads a game profile. Lobby2 publishes closed files followed by literal `.ready` markers. The worker archives the original bytes and commits a PostgreSQL receipt before removing a marker. It retains source payloads until the managed backup job verifies coverage and reconciles acknowledged files. The game holds no SQL credentials and clients make no integration calls.

A history snapshot reporting zero connected players appears as **Last seen empty**. A new occupied snapshot resumes the usual status, and an explicit terminal history report takes precedence. Older captures without a population field retain their previous interpretation.

Other sessions reporting running or pregame become incomplete after 30 minutes without a new receipt from a linked stream. This is a capture status based on website receipt time. A fresh upload can reopen the session and a terminal history report supersedes the timeout. An interrupted, crashed or completed history report keeps its recorded state. Recording receipts awaiting validation also stop displaying pending after 30 minutes of silence. The worker continues processing late data.

## Enable on a test profile

Apply migrations through 005 with the schema owner, then apply `scripts/Grant-Runtime-Access.sql`. Use separate `gc_web` and `gc_worker` runtime logins. The worker needs:

- `ConnectionStrings__Gc`: worker connection string.
- `Delivery__Enabled=true`, `Missions__Enabled=true`, `Telemetry__Enabled=true`.
- `Delivery__ProfilePath`: absolute private server profile directory.
- `Ingest__ArchivePath`: absolute private archive directory, outside all public roots.
- `Ingest__ServerId`: the UUID already in `Lobby2History/server-id.txt`.

Run the published GC.Worker application. No HTTP credential is needed for same-host delivery; it calls the same intake implementation directly. REST intake remains available for a separate trusted server. On the shared Windows host, the worker enables delivery, session/statistics projection and replay projection by default when the installed GC mission launcher and private archive are configured. It reads the launcher's default game profile at `C:\Users\Administrator\Documents\My Games\ArmaReforger\profile`. Explicit worker settings take precedence. Without a configured server ID it uses the identity the game writes in that profile, and waits for it on first launch. Other installations enable the jobs explicitly. Persisted jobs also check their enable flags at execution.

Restrict profile/archive access to the game and worker service accounts. The web service needs archive read access for telemetry; REST intake additionally needs archive write access. Do not grant browser users file access. Directory links are unsupported. Configure reverse-proxy request limits for the documented body limits if REST ingestion is enabled.

## Records and reads

All four canonical contracts live in Lobby2's `integrations/Contracts`; the website consumes its immutable package. Statistics/session/history JSON is bounded at 64 MiB per batch; telemetry stays at 1 MiB. The larger bound accommodates cumulative statistics rather than forcing high-frequency telemetry limits onto them.

| Stream | Indexed in this slice | Original bytes |
| --- | --- | --- |
| Statistics | Latest cumulative player counters, revision and completion | Retained, including assignments, roles, ammo, population and deaths |
| Session events | Sequence, time, type, actor/target and event detail | Retained |
| Mission history | Metadata, phases, outcomes, sampled performance | Retained, including commander intervals |
| Telemetry | Recording/mission link and bounded replay record access | Retained JSON or native L2TB |

Counters use the latest snapshot, never a sum of revisions. Missing optional values stay absent. Data not yet indexed is retained, not represented as zero. Session and statistics clocks have different origins. Sampled FPS is not continuous frame timing.

Machine-authenticated routes use the existing server-scoped bearer credential:

- `GET /api/v1/missions?after=<mission UUID>`: 50 mission IDs per page.
- `GET /api/v1/missions/{mission}`: stream status, coverage, event totals, performance and recording IDs.
- `GET /api/v1/missions/{mission}/players?after=<identity>`: 50 player snapshots per page.
- `GET /api/v1/missions/{mission}/events?afterSequence=0&type=joined`: up to 100 events and approximately 2 MiB; an individual oversized additive event returns 422 instead of skipping it.
- Existing `/api/v1/recordings/{recording}` and `/records` supply telemetry summaries/windows.

Approved Discord administrators have equivalent mission reads at `/api/admin/missions/{server}` and its mission subpaths. This does not broaden ordinary member access. OAuth still needs local configuration. No public statistics or playback UI is added.

Missing streams, gaps, drops, unclosed streams and rejected receipts remain explicit. Mission lists contain projected missions; pending-only missions are not listed yet. A summary can return pending receipts for a known mission ID. Up to 50 recording IDs are returned with `moreRecordings`; a full recording-list endpoint is future work. Restart pagination if live data changes.

## Failure behavior

Delivery attempts eight files per stream per poll, with persistent retry delays for bad/unavailable sources. Invalid files keep their ready marker and a `gc.delivery_failures` record. Unpublished files are ignored. Lost acknowledgement repeats safely; changed bytes at an existing revision conflict. An archive file left before a receipt commit can be reused on retry. Database failure leaves source markers unacknowledged.

Projection uses receipt locks and per-mission serialization. Session event conflicts roll back the whole batch. Out-of-order revisions are accepted without replacing a newer player snapshot. Receipts distinguish accepted/projected/rejected/failed; acknowledgement means durable receipt, not valid projection. Storage read failures retry five times before becoming failed; operator repair/requeue is not yet exposed as a public action.

## Cutover and limits

This is an opt-in foundation, not a production cutover. Do not run the old StatsIngest consumer and GC delivery against the same output folders. Their common lock prevents simultaneous file access, but whichever consumer acknowledges first determines which database receives the file.

The older `--serve-profile` importer also answers Lobby2's player-history mailbox, used by the new-player indicator. GC.Worker does not replace that reader yet. Keep the existing live service unchanged. Before cutover, migrate historical data and port that mailbox query, preserving unknown/incomplete history semantics. Never call an empty new database authoritative zero history. Already acknowledged historical files require a deliberate backfill; this worker only consumes ready files.

Source files and archives currently grow without retention or total-disk quotas. Establish monitored disk budgets, backups and retention before continuous production ingestion. High-player-count throughput, deployment permissions/TLS and dedicated-server load remain unproven. Automated database tests currently use an isolated administrator-owned test database, not production service identities.

## Future website-to-server work

Use a typed, server-owned command mailbox or authenticated server polling. Bind commands to server and mission, with an ID, expiry, allowed action, version and acknowledgement. Game-server code revalidates authority and current mission state before acting; retries are idempotent. Browser requests terminate at the website. No game clients receive web credentials or make these calls. Do not add arbitrary script execution, direct browser-to-game control, or a general command bus before a concrete use case warrants it. Mission voting and new commands are outside this slice.

## Evidence

A controlled Workbench session on 2026-11-02 passed through lobby, slotting, briefing, game and production mission end. Its private copied outputs contained 50 batches: 4 statistics, 8 session, 14 history, 24 native telemetry. End-to-end comparison verified 10 session events, 27 telemetry records, latest player counters and sampled performance against source files. This is a small functional capture, not a high-load or visual playback proof. Originals and ready markers were preserved. No private captures are committed.

## Interactive local gameplay proof — 2026-11-02

A real Arland Workbench session was captured using production Lobby2 collectors.
The user performed the shooting and additional movement; optional test controls
arranged initial walking/stance transitions and a native AI target. No production
Lobby2 changes were needed. An exploratory firing helper did not produce a shot
and was removed; attempted commands were not counted as successful gameplay.

Main mission: `01a19d23-b7fd-8dbd-8400-000000531b11`.
Recording: `01a19d23-ffa0-88cc-8400-0000005602c8`.
Server: `01a17ddf-a453-8e07-8400-00000044d8c3`.

The local website database received 59 published batches: 4 statistics, 26 session,
7 history and 22 telemetry. Every receipt is projected. Final player counters:
59 shots, 3 AI kills, 117.4885 metres walked. Telemetry contains 495 records:
374 states, 59 shots, 26 damage, 3 deaths, 7 spawns, 9 equipment, 7 seat and
10 appearance events; states include standing, crouching and prone.

The recording is closed, contiguous and complete with zero dropped records.
The website runtime database role successfully read its summary and all 495
records through the production paginated Recordings.Range implementation. Counts
and record types match decoded original L2TB files. This is a functional embedded
Workbench proof, not dedicated-server/multiplayer load or visual playback proof.

Only this session's files were copied to a private intake directory. Delivery and
projection ran once through the same production implementations used by the worker;
a continuous worker/service was not installed. All 118 original payload/marker
files remained unchanged. The local website now points to the private archive.
The earlier automated diagnostic session was also imported separately (64 batches).

To inspect: sign in with Developer access, open Administration, choose Database
tables > mission players for final counters, session events for event details, or
open the recording from Latest batches to read bounded telemetry windows. Match
rows using the mission/recording IDs above. Current pagination is across all data.

For another manual capture: start the Lobby2 scenario, select a slot and enter the
game, enable telemetry with authenticated server-admin access, perform the actions,
end the mission and disable telemetry, then stop Play so session/history close.
Copy the completed session's four streams and server-id.txt into a private intake
folder and run the configured delivery/projection worker against that copy. Do not
point both old and new importers at the live Workbench output folders.

## Tutorial playtime

On each connection the dedicated server posts a fresh `visitId` UUID and an optional `missionId` to `/api/v1/players/{identity:guid}/first-visit` using its game-control Bearer key. The response echoes `visitId`. The legacy `firstVisit` field means that the player should see the tutorial on this connection.

The website requires a completed, complete stats capture with players on the configured `Ingest:ServerId`. It sums recorded `playSeconds` for the Reforger identity across retained missions on that server, including the latest projected in-progress stats. Deleted sessions are excluded. A total below 900 seconds qualifies. Rejoins, skips and retries consume no eligibility. Each request reads the latest available stats, so late uploads can change a later answer.

Run `scripts/tests/FirstVisit` with a connection string for a disposable loopback PostgreSQL database named `gc_first_visit_test`.
