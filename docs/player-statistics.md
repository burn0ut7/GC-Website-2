# Player statistics

Signed-in players open [My stats](https://new.globalconflicts.net/account/player) from Explore. The account link resolves through the verified game identity. Missing links return the player to Connections. Report readers use [Players](https://new.globalconflicts.net/players) or the player links in Administration. Report writers retain the separate permission and CSRF checks for adding a record. A public play record does not grant profile access.

## Reading a profile

- Choose a period or custom dates. The overview chart shows the latest 12 missions in that period. A bar, a personal best or a history row opens one mission. The play button is available only for a retained recording with records.
- Personal bests on Overview links to the source mission. Combat shows the best range for enemy players and AI separately. The Combat columns in Administration and the player directory and the Longest kill column in mission history can be sorted by range.
- Use the magnifying glass for a stat, role, weapon or ammunition, including measurements absent from older records. The longest kill uses attacker position at impact. The longest shot uses a matched projectile's launch position and carries its weapon.
- Combat separates enemy players, AI, friendly fire, explosives and session totals. Hit locations count recorded kinetic damage events in the selected mission. One round can hit several regions. A confirmed headshot kill requires the game’s explicit credit.
- Medical shows confirmed revives separately from self-care, teammate treatments and the player's own recoveries. The distinct patient count spans assignments and missions. Recipient identities stay out of profile and mission report responses.
- Participation uses Discord colors for badges and goals. New Guy shows lifetime progress toward Member (20 eligible hours). Voter requires Member and 3 eligible hours in the last 30 days. Changing the selected dates leaves both goals alone.
- A dash indicates an unavailable measurement. A zero indicates an observed counter. Open Data coverage for mixed versions, partial snapshots and missing event batches. Survival includes only complete final records with an observed end state.

## Data flow

The website worker imports cumulative stats into `gc.mission_players`. Only the greatest accepted revision replaces the roster. Inserts and Steam observations share the projection transaction and savepoint. A failed chunk preserves the previous revision. Existing stored assignment details need no replay reimport.

Profiles read those durable rows by identity and statistics start time. Date bounds are inclusive at the start and exclusive at the end. Participation clips the time played to each boundary. Member credit uses the game phase. Voter credit also counts briefing and postgame over the last 720 hours. Both use the existing dedicated-server population and assignment rules. Migration 082 computes the same windows using the latest history and stats independently. It adds no stored aggregates.

Session totals can include other phases and friendly targets. Assignment service version 1 covers match activity, classified kills, treatments and transport. Version 2 adds match shots and deaths, placement, patient and logistics records. Version 3 adds combat records, weapon kills, damage, assists, sprint distance and aiming time. Sum ordinary counters, take maxima for distances and streaks, and count first-kill flags once per mission. The optional version 3 field `assignments[].service.confirmedRevives` is shown when explicitly reported, including a measured zero. Omission leaves the value unavailable. An older assignment alone cannot supply newer fields. Partial, capped and mixed records retain coverage metadata.

## Historical combat records

The website worker handles one completed mission per five-second mission job, after normal imports. Migrations 083 and 084 queue existing missions with final stats, a session stream and either a closed history or a completed history that explicitly reached POSTGAME after GAME. Some game hosts keep the event and history streams open until the world unloads. Data coverage identifies open logs. When a missing session batch arrives, the worker replaces the summary using the repaired log. It shares the mission lock with ingestion and deletion. The queue drains in newest-first order. Player rows with native v3 counters skip reconstruction.

Only events inside GAME count. History and event clocks are aligned by their start timestamps. Damage uses positive reported amounts and excludes bleeding, healing, regeneration and true damage. Friendly credit requires an explicit friendly relation. The worker counts shots in the database and streams character damage and death events in sequence. A linked enemy impact must match the attacker, target, body and damage sequence before it supplies distance, weapon, melee or explosive credit. An enemy player who damaged the same body in the last 60 seconds can earn an assist once per kill. The killer cannot earn an assist. A death closes a streak for that body.

First kills and streaks require continuous event batches without dropped events and a complete history. A dash remains for measurements that require native game evidence, including lethal headshots, projectile launch distance, incapacitations, vehicle kills and assists, sprint distance and time aiming. Event log labels identify recovered personal bests. Coverage counts these missions separately. An existing service version takes priority for every counter it supports, including sparse zeroes.

The compact `recorded_combat` summary belongs to the current player snapshot. It contains counts, ranges and weapon names. It stores no victim identities or individual hits. A separate nullable `longest_kill_metres` value keeps directory and mission sorting independent of event volume. Expiring the replay leaves both intact. Replacing the roster or deleting a mission removes both.

## Queries and verification

The authenticated `/api/account/game` and report-authorized `/api/admin/game` groups expose the same profile queries.

- `GET /player?identity=…` accepts optional Unix seconds `since` and `before`, or a `server` and `session` pair. Only the latter reads indexed player damage events and checks the event stream for gaps.
- `GET /player/sessions?identity=…&compact=true` returns up to 50 rows and a next offset. Search covers mission, map, outcome and host. Date, counter and `longestKillMetres` sorts select the page before resolving scenario links. Catalog matching preserves exact GUID precedence and rejects ambiguous links.
- `GET /participation?identity=…` reads current roles and the selected play window. The staff directory supports server-side sorting and paging.
- The [60-day recording policy](database.md#replay-retention) leaves mission statistics and history intact. The profile has no recurring statistics poll. Discord roles can refresh while their tab is visible.

Run the player and navigation JavaScript tests and the disposable PostgreSQL suites in `MediaTests`, `PlaytimeRoles` and `ReplayRetention`. The authenticated administration diagnostic checks the deployed assets, a profile, its history and a mission breakdown. It compares a measured range across profile, sorted history and mission detail when available. It reports booleans, aggregate counts and timings without exporting that player's values.
