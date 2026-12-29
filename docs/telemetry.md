# Recording intake and playback API

## Decision

Keep the current engine recorder and binary format for this slice. They already
provide recording IDs, ordered events, timestamps, lifecycle events and movement
samples. Adding more game-thread work is not justified before the consumer uses
what is recorded. This is a recording-data proof, not a full mission replay or
128-connected-player performance result.

Extract the existing C# decoder, batch validation and continuity rules into one
canonical Lobby2 package shared by its importer and this website. Preserve raw
bytes in the private archive. Index only batch metadata, time bounds and small
counts in PostgreSQL. Do not inflate all movement samples into database rows or
decode an entire mission to serve a short time window.

## Worker

After applying migration 004 and runtime grants, set `Telemetry__Enabled=true`
and the same absolute private `Ingest__ArchivePath` used by the web intake.
The worker's persistent named job processes at most eight receipts every five
seconds. Disabling the flag also guards execution of an already persisted trigger.

Each batch is processed in one database transaction. Receipt row locks prevent
duplicate workers; a recording-level advisory lock serializes continuity checks.
The worker checks stored file length/hash, decodes and validates the actual Lobby2
contract, verifies envelope ID/revision and neighboring sequence/time boundaries,
then commits the index and receipt status together. A process interruption rolls
back the work and leaves the receipt available for restart.

Statuses: `received_unvalidated`, `projected`, `rejected`, `failed`. Malformed,
conflicting or corrupted data gets a stable error code and does not block later
receipts. Missing/unreadable files retry every 30 seconds up to five attempts,
then fail. Repair/retry administration and archive quotas remain separate work.
Other streams are retained but not projected by this telemetry-specific job.

Header JSON is stored as text, preserving the canonical validator's acceptance
of additional fields without imposing PostgreSQL JSONB's extra string/number
restrictions. Counts use JSONB with only validated event-type keys and integers.
Nothing in the original archive is altered by projection.

## Private read API

Both endpoints use the existing server-scoped intake bearer credential and HTTPS
outside Development. They do not grant all signed-in Discord users access. UI
publication/member permissions will be designed separately. Responses use no-store.

- `GET /api/v1/recordings/{recordingId}`: counts, bounds, duration, metadata,
  receipt statuses and recording completeness. A closure alone is not completeness:
  revisions must start at zero and be contiguous through closure. Drops, explicit
  gaps and rejected/failed receipts are separately reported. Entity count means
  distinct recorded spawn IDs, not concurrent human players.
- `GET /api/v1/recordings/{recordingId}/records?fromMs=...&untilMs=...&afterSequence=0&limit=250`:
  original logical events in inclusive world-clock milliseconds. Maximum window
  60 seconds; limit 1–500; maximum eight bounded archive chunks and approximately
  2 MiB of record JSON per response. Follow `nextAfterSequence` until null, retaining
  the same recording/window. A page can be empty while still providing a cursor.
  Use the summary first; an unknown/unprojected range can return an empty page.

Pagination is for a stable projected recording. If more batches arrive, restart
the query after the summary's validated batch count changes; this first API does
not provide a snapshot token across requests. It returns recorded events only,
not interpolated positions, a seek checkpoint, inferred continuity or terrain.
An unreadable archive returns 503; a failed checksum/size check reports
`archive_integrity` and returns no event data.

Schema 2 can include `character-status` events with `data.entity` (the
recorded character ID) and `data.status` (`conscious`, `unconscious`, or
`dead`). They carry the initial observation and subsequent changes, including
recovery. Combat `death` events still carry attribution and also establish the
dead status for older recordings.

Schema 2 vehicle spawns may carry a boolean `engineOn`. Subsequent `engine-state`
events identify the vehicle with `data.entity` and set `data.engineOn` to true
or false. Lobby2.Contracts 1.1.6 supports these transitions. Upgrade the worker
and website together before introducing new event types. An unknown event
prevents delivery of its entire batch, including movement for other actors.

Migration 060 makes previously rejected files with either observed decoder
signature eligible for retry. Only retained files with ready markers can be
delivered. Use the operator check-session diagnostic to compare serverTelemetry
and serverContinuity after delivery and projection finish. Check for missing
revisions and sequence breaks separately from recordings that never closed.
The check-playback diagnostic reports these counts for one recording.

Version 1.1.7 added validation rule codes so optimized worker builds can
distinguish record failures without logging player data. Version 1.1.8 bounds
finite L2TB movement animation values to 0–3 during decoding. It leaves the
source bytes, timing, positions and velocity untouched. Migration 062 retries
only binary movement range errors. Invalid JSON and nonfinite samples remain
subject to normal validation.
