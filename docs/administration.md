# Administration

Members can open [Administration](https://new.globalconflicts.net/admin) directly to read overview, sessions, missions, players, active account names and join dates, visible media and session and mission changes. Explore lists Administration only for Staff, Arma GM and Admin. Tools, batch issues and report exports require Arma GM, Admin or Developer. Staff can read reports, session logs, player records including private notes, account status, media and activity. Staff can launch existing missions and review, hide and remove posts in Media. Only Arma GM, Admin and Developer can restore posts or manage accounts. Arma GM, Developer and Admin can also edit missions and sessions, request mission changes, add player records and moderate accounts and media. Infrastructure tools, raw data and backup downloads retain the Admin or Developer requirement. Diagnostics and deployment retain their separate checks.

## Inspect a day

In **Players**, select a daily bar. The chart focuses on the group of sessions around the peak. It groups activity at or above one fifth of the peak with breaks of up to 45 minutes. Scroll over the chart to zoom, drag the strip below to move through the day, or select **Peak** to return. The expand icon restores the full day. Select a time to see the recorded count and mission. The curve icon switches to exact steps.

## Investigate a hitch

1. In Overview, choose a period and select a review count. Open a session or pick **Server log** to examine the most recent hour.
2. Select a point in the chart or use Previous and Next to jump between flagged samples. The session chart shows elapsed time. The server chart and log use UTC. Set **Hour ending** to inspect a different hour. Copy the page address to share the selected time with another administrator.
3. Choose a window of 30 seconds to five minutes. Timeline shows samples alongside recorded events. Switch to Engine samples, Server process or History intervals for the underlying measurements. Session links in the server log open the corresponding moment in the mission.
4. Use **Download JSON** to save the window. Very active sessions may need multiple files. Download the next part until the continuation notice clears. Each file includes its time bounds, filter, event cursor and coverage details.
5. **Source data** leads to the original batches. **Play record** opens the existing report and authorized correction controls.

A maximum frame time of at least 100 ms or a sample below 15 FPS flags the observation for review. An engine reading describes an interval ending at its timestamp. A spike and an event in that interval can be related without establishing a cause. A history interval uses the difference between consecutive cumulative totals. It cannot pinpoint an individual frame.

The worker reads numeric engine measurements and counts of warnings and errors from the active server log. Raw console text stays on the host. Frame logging depends on the current game launch. Earlier mission history and recorded events remain available independently.

Every ten seconds the worker also samples the dedicated process. CPU is the share of total logical processor capacity over that interval. RAM is the process working set in decimal GB. The first reading after a restart or a long gap has no CPU value. The worker stores both series for 90 days and requires a verified server ID. Missing measurements leave gaps.

## Interpret the reports

- The 1, 7, 30 and 90 day periods are rolling windows. Overview caches each period for 15 seconds. A session is counted once per server and mission identifier. Player hours sum the latest counters for each participant in each session.
- Gameplay FPS takes precedence when the game phase has samples. Mission means are weighted by sample count. A dash indicates an unavailable measurement.
- Mission links require an unambiguous catalog match. Player links to accounts require a verified identity. Display names alone never establish a match.
- Select a size in Missions to open the mission’s add-ons. Filter by unknown, partial (≥) or estimated (≈) pack sizes when reviewing incomplete data.
- Use the search, filters and CSV control on Sessions, Missions and Players for a filtered export. The player view switches between Overview, Combat, Teamwork and Movement.

### Player activity

Open a player for their [statistics and mission records](player-statistics.md). Signed-in players can reach their own profile at [My stats](https://new.globalconflicts.net/account/player).

**Players** counts each recorded game identity once per period, even if the player changed names or reconnected. New players first appeared in retained sessions during the selected period. Returning players were seen earlier. Multiple sessions can include both groups. Each bar counts unique players in that interval. Selecting a bar limits the list to people active then. The play time and combat columns cover the selected report period.

The filters use each player's latest reported platform during that period. Console combines Xbox and PlayStation. PC (Steam) includes server-confirmed Steam identities from older reports that lack a platform field. Reforger does not report the desktop operating system. Missing or unrecognized values stay Unknown. No console account identifiers are collected for this report.

## Moderate

**Accounts** supports hiding public listings, resetting a name, ending current website sessions, blocking sign-in, removing an account from public use and restoring access. Removal retains the underlying records. Website access changes do not impose a game ban. Private notes are visible to staff. Warnings are also visible to the affected player.

**Media** can hide or restore posts, edit supported captions and change mission links. Hiding a Discord post affects the entire message on the website. Permanent removal also queues deletion of the original Discord message. Removing a linked external video leaves the source video on its channel. Review the number of attachments before confirming. Refresh if another moderator changes the record.

**Activity** combines moderation history, player records, game actions, session changes, latest mission edits and launches. **Tools** contains server data, failed batches, database browsing, maps, Workshop releases, the mission archive and [backups](database.md).

## Release checks

The GitHub site operations workflow offers `check-administration`. It reads the production reports, inspects a recent session when present and returns aggregate counts, timing and template checks. It neither creates a website session nor changes any account, post, mission or game. Check the protected interface with an authorized administrator session separately.
