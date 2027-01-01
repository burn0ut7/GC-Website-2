# Player statistics

Anyone can browse [Players](https://new.globalconflicts.net/players), the [leaderboard](https://new.globalconflicts.net/players?view=leaderboard) and gameplay profiles. The directory opens first and shows current community status. Guests can see game names, game identities, gameplay statistics, mission history and combat activity. Account links, eligibility, private Discord roles, media ownership and moderation records remain restricted.

Signed-in players open [My stats](https://new.globalconflicts.net/account/player) for their own account details. A missing verified game link returns the player to Connections. Report readers keep the extra directory and profile fields. Adding a record requires report write permission and a valid CSRF token.

## Leaderboard

- Choose a category, then select a column to rank by it. Select it again to reverse. Shift-click adds a second or third sort. The sort button offers the same controls on touch screens. **Columns** searches profile stats and recorded weapons, ammunition, roles and factions. Pick up to eight columns or use the chart button to rank by a stat immediately.
- Filter by period, minimum missions and numeric ranges on the selected columns. These filters change the ranking population. Searching for a player keeps their original rank. Equal values across all sort keys share a place and skip the following place. Missing primary measurements stay unranked at the bottom in either direction.
- Select two to four players across pages and choose **Compare**. Search inside the comparison to see stats beyond the selected columns. Highlighting identifies the highest measured value, including for losses. Open a player to see the source missions. A verified account has a **Your rank** shortcut. A profile's leaderboard shortcut selects that player for comparison.
- K/D divides enemy player and AI kills by all match deaths, including friendly and environmental deaths. Player K/D and AI K/D use kills and deaths against that enemy type only. Each ratio uses the same finished, complete missions for both counts. The **K/D missions** column shows the sample size. A zero denominator leaves a dash. Rank ties use the displayed precision for ratios and survival.
- Deathless rate is the share of K/D missions without a recorded match death. Survival instead requires a known end state. A player can die and respawn in one mission. Historical data may support just one of these measurements.
- A category can start on a measured column when an older period lacks newer counters. All columns remain selectable. A measured zero ranks ahead of missing data. Session totals include other phases. The leaderboard combines weapons and ammunition by resource GUID across folder changes and role time by displayed role name across factions. Role time and selections describe use of that role. They do not attribute all of a player's kills to it.

### Design references

[Battlefield 6](https://www.ea.com/games/battlefield/battlefield-6/news/battlefield-6-game-update-2-1-2-0) and [PUBG](https://www.pubg.com/en/news/11057) keep a player's standing available outside the top results. PUBG also supports weapon filters. That informed **Your rank** and the weapon breakdowns. [Tarkov Stats](https://tarkovstats.online/compare) places player comparison next to rankings. Here, selections stay available across searches and pages.

[Reforger Ops](https://reforgerops.net/en/guides/arma-reforger-player-ranking-stats) separates team kills from scoring kills. [My Squad Stats](https://mysquadstats.com/season-leaderboards) surfaces support work, team kills and streaks alongside K/D. [HLL Rank](https://hllrank.com/about) breaks down roles and recent time windows. GC gives combat, medical, movement and role comparisons their own measures so players can choose what matters to them.

## Reading a profile

- Choose a period or custom dates. The overview chart shows the latest 12 missions in that period. A bar, a personal best or a history row opens one mission. The play button is available only for a retained recording with records.
- Personal bests on Overview links to the source mission. Combat shows the best range for enemy players and AI separately. The Combat columns in Administration and the player directory and the Longest kill column in mission history can be sorted by range.
- Use the magnifying glass for a stat, role, weapon or ammunition, including measurements absent from older records. The longest kill uses attacker position at impact. The longest shot uses a matched projectile's launch position and carries its weapon.
- Combat separates enemy players, AI, friendly fire, explosives and session totals. Hit locations count recorded kinetic damage events in the selected missions. The direction and measure controls switch between hits, damage and credited kills or deaths. One round can hit several regions. A confirmed headshot kill requires the game’s explicit credit.
- Medical shows confirmed revives separately from self-care, teammate treatments and the player's own recoveries. The distinct patient count spans assignments and missions. Recipient identities stay out of profile and mission report responses.
- Participation uses Discord colors for badges and goals. New Guy shows lifetime progress toward Member (20 eligible hours). Voter requires Member and 3 eligible hours in the last 30 days. Changing the selected dates leaves both goals alone.
- A dash indicates an unavailable measurement. A zero indicates an observed counter. Open Data coverage for mixed versions, partial snapshots and missing event batches. Survival includes only complete final records with an observed end state.

## GM events

Open a player's **GM events** tab to see actions they initiated. The tab appears only when the selected period or mission contains matching events. Media and Records also depend on visible content. Staff who can write a first record can use the plus button in the header. Use browser history to return from a mission to the same filters.

The table shows local date and time, mission, elapsed session time, action, target when available, and result. Search by mission or filter by action and result. Choose **Game Master only** to isolate editor actions and GM mode requests from other administration. Action counts cover the matching missions and result across all pages. **Viewed** identifies a log or tools panel that actually opened. A request or a recorded event by itself does not establish that the action succeeded.

The source is the Lobby session log. The website matches the original actor's game identity, including GMs without a slot. It includes Game Master actions and the focused administration events used by Lobby and Discord. It skips automatic grants, chat, routine slot changes and deleted sessions. Multiple batches for a mission share one session clock. Personal history continues to work after replay expiry.

Public summaries omit chat, coordinates, moderation targets, private reasons, account links and raw audit fields. Readers with mission audit access can open the corresponding entry and, when available, the Discord message. Discord still enforces channel membership. Viewing a profile never sends a message.

## Mission reports

[Play history](https://new.globalconflicts.net/sessions) opens a report at `/sessions/{server}/{mission}`. The overview shows the outcome, player count, match duration, highlights and combat activity. Match time adds the GAME phases. The session clock also covers preparation and after action. Each activity bar opens the same half-open time interval in the timeline.

- Players can sort the roster by combat, medical, movement and role statistics. A name opens only that participant's mission. Switching to another participant keeps the selected category. A measured mission total opens its contributors. The longest streak and longest distances use maxima. The website counts each patient once across medics.
- Activity shows kills and deaths from the selected player's perspective. Each row shows the other player or AI unit, elapsed time, weapon and hit location when available. Select a row and choose All exchanges to isolate the pair in that mission. Hits dealt and Hits received show individual kinetic impacts. All combat includes other recorded damage. The session timeline also covers events outside the match.
- Playback looks up labels using `sessionEventSequence`. The recorded playback sequence has a different origin. Selecting a unit shows its recorded kills, deaths and hits, with buttons that seek to those events. A missing index leaves playback available.
- The report uses a match summary and category tabs inspired by [PUBG's match report](https://pubg.com/en/news/6717?category=patch_notes), player drill-downs like [Halo's post-game report](https://support.halowaypoint.com/hc/en-us/articles/4408175405716-Halo-Infinite-Support-Glossary), and named highlights like [Battlefield's squad performance panel](https://www.ea.com/games/battlefield/news/battlefield-2042-update-notes-4-2-0). The controls, navigation and stat definitions are shared with My Stats and Administration.

## Data flow

The website worker imports cumulative stats into `gc.mission_players`. Only the greatest accepted revision replaces the roster. Inserts and Steam observations share the projection transaction and savepoint. A failed chunk preserves the previous revision. Existing stored assignment details need no replay reimport.

Profiles read those durable rows by identity and statistics start time. Date bounds are inclusive at the start and exclusive at the end. Participation clips the time played to each boundary. Member credit uses the game phase. Voter credit also counts briefing and postgame over the last 720 hours. Both use the existing dedicated-server population and assignment rules. Migration 082 computes the same windows using the latest history and stats independently. It adds no stored aggregates.

Session totals can include other phases and friendly targets. Assignment service version 1 covers match activity, classified kills, treatments and transport. Version 2 adds match shots and deaths, placement, patient and logistics records. Version 3 adds combat records, weapon kills, damage, assists, sprint distance and aiming time. Sum ordinary counters, take maxima for distances and streaks, and count first-kill flags once per mission. The optional version 3 field `assignments[].service.confirmedRevives` is shown when explicitly reported, including a measured zero. Omission leaves the value unavailable. An older assignment alone cannot supply newer fields. Partial, capped and mixed records retain coverage metadata.

## Historical combat records

The website worker handles one completed mission per five-second mission job, after normal imports. Migrations 083 and 084 queue existing missions with final stats, a session stream and either a closed history or a completed history that explicitly reached POSTGAME after GAME. Some game hosts keep the event and history streams open until the world unloads. Data coverage identifies open logs. When a missing session batch arrives, the worker replaces the summary using the repaired log. It shares the mission lock with ingestion and deletion. The queue drains in newest-first order. Player rows with native v3 counters skip reconstruction.

Only events inside GAME count. History and event clocks are aligned by their start timestamps. Damage uses positive reported amounts and excludes bleeding, healing, regeneration and true damage. Friendly credit requires an explicit friendly relation. The worker counts shots in the database and streams character damage and death events in sequence. A linked enemy impact must match the attacker, target, body and damage sequence before it supplies distance, weapon, melee or explosive credit. An enemy player who damaged the same body in the last 60 seconds can earn an assist once per kill. The killer cannot earn an assist. A death closes a streak for that body.

First kills and streaks require continuous event batches without dropped events and a complete history. A dash remains for measurements that require native game evidence, including lethal headshots, projectile launch distance, incapacitations, vehicle kills and assists, sprint distance and time aiming. Event log labels identify recovered personal bests. Coverage counts these missions separately. An existing service version takes priority for every counter it supports, including sparse zeroes.

The compact `recorded_combat` summary belongs to the current player snapshot. It contains counts, ranges and weapon names. It stores no victim identities or individual hits. A separate nullable `longest_kill_metres` value keeps directory and mission sorting independent of event volume. Expiring the replay leaves both intact. Replacing the roster or deleting a mission removes both.

## Hit locations

Migration 085 queues existing completed missions for the same background pass. For both native and older records the worker keeps up to seven region summaries on each player snapshot and a sparse map from session event sequence to region on the final statistics batch. The index contains no coordinates, opponent identities or event payloads. A late batch replaces these results in the same transaction as the recovered counters. Native combat totals retain precedence. Neither the profile nor the report needs to decode a replay.

Only a named region on positive kinetic damage can populate the location. A kill or death receives a label when its explicit damage reference matches the shooter, victim, victim body and available shooter life. A delayed credit describes the earlier impact. It does not prove which wound was fatal. Location percentages cover named regions only. A dash leaves unknown evidence visible. A zero indicates a recorded measurement.

## Queries and verification

Public reads live under `/api/session-data/game`. The public `/players` result includes the status badge and gameplay columns. Public `/player`, `/player/activity` and `/player/sessions` omit account names, private records and raw assignment data. The authenticated `/api/account/game` and report-authorized `/api/admin/game` groups retain their separate identity and role checks.

- `GET /api/session-data/game/leaderboard` accepts optional Unix seconds `since` and `before`. It streams projected mission rows grouped by game identity, using the profile accumulator. It never reads replays or raw events. The website caches serialized responses for up to a minute within 16 MiB, serializes cache misses one at a time and invalidates standings after a session deletion. Changing a sort, comparison, filter or search within a period needs no further request. No game server changes or extra telemetry are needed.

- `GET /player?identity=…` accepts optional Unix seconds `since` and `before`, or a `server` and `session` pair. Only the latter reads indexed player damage events and checks the event stream for gaps.
- `GET /player/gm-events?identity=…` uses the same scope and accepts `action`, `outcome`, mission `search` and `cursor`. It returns up to 40 events in descending time, server, mission and sequence order. The profile checks availability with an indexed lookup and requests the history only when the tab opens.
- `GET /player/activity?identity=…` returns up to 25 combat events, newest first. The cursor carries the statistics clock, server, mission and sequence. The route enforces the same identity and date scope as the profile. An opponent filter can isolate one player or AI within a mission.
- `GET /api/session-data/game/sessions/{server}/{mission}?report=true` adds a compact roster and activity bins. The child routes `/player` and `/player/activity` require a participant identity and always use the mission in the path. Account names, other missions and patient identities stay private.
- `GET /api/session-data/missions/{server}/{mission}/hit-locations` serves the optional sequence index. The sibling `/events` supports participant, type, search and elapsed time filters, with admin visibility enforced by the server.
- `GET /player/sessions?identity=…&compact=true` returns up to 50 rows and a next offset. Search covers mission, map, outcome and host. Date, counter and `longestKillMetres` sorts select the page before resolving scenario links. Catalog matching preserves exact GUID precedence and rejects ambiguous links.
- `GET /participation?identity=…` reads current roles and the selected play window. The staff directory supports server-side sorting and paging.
- The [60-day recording policy](database.md#replay-retention) leaves mission statistics and history intact. The profile has no recurring statistics poll. Discord roles can refresh while their tab is visible.

Run the player and navigation JavaScript tests and the disposable PostgreSQL suites in `MediaTests`, `PlaytimeRoles` and `ReplayRetention`. The authenticated administration diagnostic checks the deployed assets, a profile, its history and a mission breakdown. It compares a measured range across profile, sorted history and mission detail when available. It reports booleans, aggregate counts and timings without exporting that player's values.
