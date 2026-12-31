# Events and team planning

Open `/events`. The first upcoming event has a large preview. Other events appear once, in start order. Event managers can add or edit an event, pick a mission, adjust reservation times and choose up to four public photos. The first photo is the cover. The editor scales and re-encodes uploads as JPEG. A separate small preview keeps the schedule light. Use the caption for a short description and keep team plans out of public photos.

## Roster and orders

Choosing a mission imports its numbered roster, factions and callsigns. Each person has one reservation per event. Moving to another open seat replaces the reservation atomically. Releasing a seat, switching seats or being removed ends invitations tied to that reservation. A stale remove or invite action cannot target the replacement player.

In the briefing, open the people panel to search by player or role. Event staff can set the command slot for each faction or restore the mission default. When the mission has no unambiguous commander, choose the slot explicitly. The person in the command slot edits that team's orders, markers and drawings. Staff and the commander can grant read access to other members of that team. Staff can inspect each team. A participant receives only the boards they can read.

Orders start from the mission's eligible pregame pages. Edits and added pages are saved with the map under one revision. A stale save returns a conflict. Mission markers stay read-only. The game keeps the original mission and overlays the event's changes for the selected faction. Private or hidden mission pages are never imported as public orders.

## Server handoff

The game server uses its control credential over HTTPS. These requests return private, uncached data. Do not copy the response into logs.

* A website launch supplies `gcBriefingLaunchId`. `GET /api/game/launch/{launchId}/briefing` reads the saved plan for that server's running or completed request. A launch without an event returns 204.
* A manual load uses `GET /api/game/events/{scenario}/briefing`. The 16-digit hexadecimal scenario GUID must match. Without an ID the event must be active or start within one hour. A 404 means none qualify and a 409 means the selection is ambiguous. Pass `?eventId={uuid}` to select a specific unexpired event and reload current edits.

Schema version 1 includes the launch, mission, event and scenario identifiers, the public event title, a list of faction boards, and reservations. A manual response uses the event ID as the launch ID. Each board has a faction key, markers, shapes, an empty legacy marker edit list, and optional pages. Orders 0–32 replace matching visible mission pages. Orders 100–107 add team pages. The response is limited to 32 factions, 512 reservations and 4 MiB. A legacy marker-only launch remains readable.

The queued plan stores opaque reservation IDs and slot anchors. At delivery the site checks that the claims still exist and resolves current Discord and Steam links. The server receives the display name, Steam ID and an optional game UUID from a verified game-server observation. A reservation includes its faction, group, zero-based unit index, prefab, callsign and company, platoon and squad indices. Missing axes are -1. Released or unlinked claims are omitted and counted in `unlinked`. No personal game IDs appear on the public roster.

The companion Lobby update is required for orders, reserved players and in-game controls. A running event is a snapshot. Reload it to pick up later website changes. Unloading should clear event overlays and waiting event reservations while preserving joined players and local administrator reservations.

## Verification

Run `scripts/tests/event-planning.test.mjs` with the other Node tests and the `MediaTests` integration suite against a disposable PostgreSQL database. The production `check-administration` operation reports aggregate scheduling, media and catalog coverage without revealing team plans or player identifiers.
