# Playback design and telemetry priorities

A useful review starts with three questions. Where was each side, what changed, and how can I show someone the same moment? The map should answer the first question while the recording streams. The timeline and selection card handle the other two. Open [the viewer guide](playback.md) for controls and verification.

## What informed the design

- [Blizzard’s Overwatch replay guide](https://overwatch.blizzard.com/en-gb/news/23000187/) recommends viewing both participants and using status icons on an overhead map. A GC faction flag highlights its players and vehicles and switches the recorded map. Other teams remain visible in gray. This is a review aid. It does **not** reconstruct what an individual could see or hear.
- [Riot’s VALORANT replay guide](https://playvalorant.com/en-us/news/dev/replays-everything-you-need-to-know/) uses event icons along the timeline. [SCOPE.GG’s CS2 viewer](https://scope.gg/replay/) lets reviewers jump straight to events. GC separates a broad activity trace from exact kill and death ticks. One click pauses at the recorded time, centers the relevant unit when a position is known, and explains the event. A link preserves the time, camera and side.
- [OCAP’s Arma viewer](https://github.com/OCAP2/web) streams large recordings in chunks. GC already has independently verified archive revisions. Keeping the opening revision small and grouping later ones cuts request overhead without a new archive format. A separate compact motion index supports repeated seeks.

## What the website knows today

| Evidence | What a reviewer can learn | Limit |
| --- | --- | --- |
| Spawn, ownership, appearance, slot, group, status and removal | Who was present, which team they belonged to, who was unconscious or dead | Late joins, transfers and empty bodies make the starting lobby roster an unreliable player count. |
| World position, yaw, stance, movement samples and gaps | Where a unit was and whether nearby players were at different elevations | A height does not identify a floor. A heading does not prove aim, visibility or awareness. |
| Seat changes, crew, engine and turret samples | Who was riding, which side occupied a vehicle and where its weapons pointed | Coverage varies by recording. A moving vehicle alone does not establish engine state. |
| Shared and faction map snapshots | Which orders, marks and drawings were on the recorded team map at a given time | Private marks and changes between samples can be missing. An empty snapshot clears earlier marks. |
| Shots, linked contacts, grenades, damage, deaths and detonations | Where combat intensified and who was involved | A tracer between observations is illustrative. Unknown landings remain unknown. |
| Local and radio activity leases | When a character reported transmitting | No audio, content, recipients or proof that anyone heard it. |

For example, **We hate stairs express** included 20 faction definitions but only two player factions. At 00:38, the recording showed 17 living AFRF and 4 living Angry Miners. The teams had five and four markers respectively. Several players occupied almost the same horizontal coordinates at different elevations. This is why flags come from observed human ownership, why the eye restores both sides, and why overlapping symbols can be inspected in elevation order.

## Requests for Lobby and Reforger

These are proposed producer changes. This website release consumes the existing contract.

1. **Objective and phase changes.** Start with one GC mission that uses tasks and one with scripted objectives. Record an opening state and transitions only. Include a stable objective or phase ID, short display label, state, affected faction or public scope, world time, sequence, source and optional position. Retain a completion or cancellation reason where available. [SCR_Task](https://community.bistudio.com/wikidata/external-data/arma-reforger/ArmaReforgerScriptAPIPublic/interfaceSCR__Task.html) exposes task IDs, state and a change invoker. [SCR_BaseGameModeComponent](https://community.bistudio.com/wikidata/external-data/arma-reforger/ArmaReforgerScriptAPIPublic/interfaceSCR__BaseGameModeComponent.html) exposes game state and end callbacks. Verify on a dedicated server which GC objectives use these hooks. Custom scripts may need to publish their own transitions. Test duplicate notifications, reassignment, hidden objectives, cancellation, restart and reverse seek. A reviewer should be able to jump to the capture and see the owning side change exactly once.
2. **Treatment and recovery.** Existing status changes show an unconscious player recovering. Request a server-confirmed treatment result with patient, optional helper, action, outcome, event time and a link to the affected life. Verify self-treatment, failed attempts, natural recovery and death during treatment. Attribute help only with explicit evidence. Show it in the unit card or Activity.
3. **Squad orders and communications context.** Prefer order creation, update and withdrawal events with squad ID, target, scope and time. When available and suitable for a public replay, attach a coarse channel category to existing transmission intervals. Keep voice content, private messages and frequencies out of this feed. Test group transfers and distinguish a transmission from reception.

Use the existing recording clock and sequence for all three. Mark unavailable coverage explicitly. Measure additional bytes per mission, game-server frame cost, dropped records and playback seek cost against a control run. Keep movement at the current sampling rate while testing these events. Ship compatible contract, projector and reader support before enabling any writer. One unknown event can invalidate an entire batch. Keep the website independent from the game and mod source trees.
