# Playback

Open [Playback](https://new.globalconflicts.net/playback) without signing in. Pick a recording by date and mission. For background, see [design choices, evidence and proposed telemetry](playback-review.md) and [vehicle inventory, crew colors and turrets](replay-vehicles.md).

## Review a mission

- **Compare sides.** Select a flag to highlight a player faction and see its markers and drawings. The count is the number of living players at the playhead, independent of filters. Other visible units stay selectable in gray. Use the eye or press the same flag again for all sides. The flag stays available even when its count reaches zero.
- **Find a fight.** Bars summarize gunfire, grenades, damage, deaths and detonations. Ticks above the track mark player kills and those below mark player deaths. Select a tick, use the skip icons or press `[` and `]` to inspect the previous or next moment. Coincident ticks take one step. Space toggles play, and the left and right arrow keys skip five seconds.
- **Inspect the map.** Drag to pan and scroll or pinch to zoom. Select a unit to follow it. Dragging detaches the camera. Use the target icon to resume following. Overlapping symbols have arrows on the unit card to cycle by recorded elevation. Select a structure for its model preview when available.
- **Look deeper.** The top right icons open Units, Layers, Activity and Recording. Each occupies the same space over the map. Search by name or group, adjust visibility, inspect an event or check recording coverage. A dot on Layers indicates a custom filter. Escape closes the panel or selection.
- **Share.** The link icon copies a public replay URL with the recording, elapsed time in seconds, camera and optional faction. Playback waits for the requested moment to buffer. The link carries no user identity, cookies or private filters. For a retained recording, reopening the link uses the recipient's local layer preferences.

The viewer starts with the original terrain renderer. Tools fade after three idle seconds while playing. Pointer, touch or keyboard activity brings them back.

## Exporting a recording

Once the full recording and map have loaded, choose **Export video**, set the
speed (8× by default, so a 90-minute mission produces an 11-minute 15-second video), then choose **Create MP4** and **Download MP4**.
The video fits the recording bounds into a 16:9 frame and uses the current
unit, marker, terrain and faction focus settings. Exporting or canceling restores the camera
and playback position.

Encoding runs locally in a browser with WebCodecs H.264 support. The exporter
uses the same 20,000,000-byte ceiling for downloads and automatic Discord
replays. It measures the finished MP4 and tries higher detail and frame rates
when there is room, up to 1080p at 60 fps on supported encoders. If the next
pass exceeds the ceiling, it keeps the last version that fit. Each pass uses
the selected playback speed.

## Progressive loading

The viewer enables Play with the first validated batch. A summary response with `X-GC-Playback-Batches` advertises support for `/batches/{revision}?count=N`. The viewer requests up to six adjacent revisions per group and keeps at most four requests in flight. Older servers and the automatic renderer still use individual revisions. The API returns a flat sequence of records in the original order and can compress public batch responses with Brotli or gzip.

A group stops at a hole in the manifest. The server verifies each file's length and checksum before returning any rows. Missing revisions return 404. Groups over 1 MiB of archived bytes or 4,096 records return 413 so the viewer splits them. Transient failures retry twice. The buffered timeline advances only through the ready prefix. Completion checks the event count against the summary. Switching missions cancels the previous read.

GC Lobby records the mission faction keys, display names and packed colors, along with its starting slot catalog (slot ID, role, group and faction). Spawn and ownership events capture player names and assigned slots as play progresses. The viewer and video renderer use the recording's palette. Older recordings without a color show a neutral marker.

Discord role checks use the bounded server cache described in discord-identity.md.
Regression checks cover cancellation, pagination failures and role-cache expiry.
A delayed browser test enabled Play at 7 / 1,241 records and then completed all
records while playing.

## Capture history and data limits

### Engine contacts

Lobby2 now records native bullet contacts for ammunition inheriting the stock
bullet base. The original contact test used recording
`01a19dec-5106-8e74-8400-00000064f19e`: 1,241 records, including 53 player shots
plus one explicit native-flight probe, 110 linked contacts, 42 damage events,
3 AI kills and vehicle data. All player shots include separately observed
server muzzle positions. The renderer retains the projectile origin as its
shot marker; a muzzle sample is not silently substituted for it.

Playback associates contacts even if their callback precedes the shot callback.
Successive contacts connect the previous observed point to the next, rather
than repeatedly drawing from the original shot through a ricochet. These
segments do not establish the trajectory between observations or a final
resting point. Ammo overriding the base effects and non-bullet explosives need
separate coverage. Old recordings cannot gain missing contact evidence.

Production intake and read permissions verified all 1,241 records with no
drops and no changes to the original source files. Fourteen model tests pass.
The earlier investigation notes below describe the initial capture before this
producer update; their missing-impact limitation no longer applies to the new
capture. Complete AI census and dedicated multiplayer latency remain untested.

Mission statistics in Recording are the latest cumulative totals. The map and unit inspector reflect the playhead.

The map uses GC Lobby's amber spectator badge for unconscious characters and a white cross for deaths. The badge follows recorded status when playing or seeking and clears on recovery. Older recordings still show recorded deaths. A character with no status evidence has no status label. The badge is a cropped and tinted copy of the `LobbySpectatorWounded` cell from GC Lobby's spectator atlas.

## Data truth and boundaries

- The viewer loads bounded, cancellable pages and retains actor and event indexes for the buffered timeline. Missing sequence intervals are marked as gaps.
- Actor states are precomputed for binary-search seeking, including backward seeks, ownership, seats, death and despawn. Interpolation only joins adjacent continuous samples within one second and never crosses a recorded gap. Last-known positions remain visible until despawn; absent telemetry is not proof of an actor's current state.
- Players are sampled regularly. Older captures can have only incidental AI sightings. The first walking and shooting test had no vehicle entry. See the later stationary unit notes and the vehicle guide for newer coverage.
- Shots draw a moving red trail representing 40 ms of travel. Each leg takes 100-700 ms based on map distance and launch speed (800 m/s fallback). The last segment fades over 60 ms. This animation can differ from recorded contact timing. Unlinked shots display only a brief velocity cue.
- Hand-grenade markers appear at observed projectile samples and confirmed contacts. Older recordings with only a throw event still show the throw in Activity.
- Explosions appear as unlabeled flashes for 1.5 seconds. The viewer matches the detonation to its launch by projectile ID. Recognized hand grenades, 40 mm rounds, mortars and Hellfires use illustrative map radii of 3, 7, 15 and 30 metres respectively. These sizes do not indicate damage or fragmentation. Unrecognized sources use the recorded blastRadiusM when available, otherwise just a point.
- This capture has 59 shots, 26 damage events, three deaths and all three stance values. Its damage projectile IDs are empty, its hit positions are zero, and coverage explicitly says impacts=false. Exact bullet landings cannot be recovered from it. Future precise landing capture needs an authoritative engine collision hook and schema evidence; the UI already accepts those event types.
- AI labels use the editable component display name recorded in the spawn event's optional `roleName` field. Older captures use prefab and icon metadata where available. Vehicle names use readable prefab names. AI entity IDs distinguish otherwise identical units. Arma identities are not automatically matched to Discord accounts.
- Viewing does not change recordings, stats, Lobby2 files or server state. There are no browser-to-game calls or test-login bypasses in the shipped app.

## Arland map provenance

Game version 1.8.0.13; installed PAK catalogue revision 721cd7b05eb54d3ca3591d9097af381d. MapEntity_Arland.et points to UI/Textures/Map/worlds/Arland/ArlandRasterized.edds in data010.pak. Source SHA256 f4f090f2198396230d65df4b79a6f84080da6ba25c7d53ce999b4e120513c87f. The 4096x4096 image was decompressed from its EDDS mip blocks and converted to WebP for this local viewer. Game artwork remains Bohemia Interactive material.

A temporary read-only optional test-addon probe called SCR_MapEntity.GetMapInstance().Size()/Offset() through Reforger MCP in the loaded Arland_Lobby world. Returned size=<4096,311.375,4096>, offset=<0,-163,0> (operation 26b2c3c618c94f789614401c5cc2f538, 2026-11-02). Probe was removed; Reload returned Workbench to stopped Play. No production Lobby2 scripts changed. Existing ArlandLobby resource-GUID warnings remain unrelated.

SCR_MapEntity.c WorldToScreen (lines 898–941) maps X east/right and Z north/up. Thus the raster spans X/Z [0,0] to [4096,4096], with its top at Z4096. dist/playback-maps.json explicitly maps the tested world suffix to this asset. Unknown worlds use a labelled metric grid rather than an assumed raster. Add other maps only after verifying their image, dimensions and offsets.

## Checks

Final verification (2026-11-02): Release build passed with no warnings/errors; ten playback tests passed; database/authentication suite passed including recording directory pagination and Developer access. Browser verified real-capture event seeking, play/pause advancement, actor selection, all/none and player filtering; narrow viewport had no horizontal overflow. Running site's protected routes return 401 anonymously; map and module assets return 200. Independent review approved after regression fixes.

## Factions and shot-evidence follow-up

Faction filters use recorded spawn and appearance states. Switches follow the actor's recorded affiliation when playing or seeking.

Producer investigation: GC_StatsCharacterTracker.c registers OnProjectileShot and passes the projectile to GC_TelemetryRecorder.RecordShot. That method reads projectile.GetOrigin() and movement velocity, without a muzzle position argument. RecordDamage reads damage.hitPosition and attempts ProjectileId(damage.damageSource,false); this capture has unset zero positions and empty projectile references. No exact firing-to-impact evidence can be reconstructed from those fields.

Installed game declarations (catalogue 721cd7b05eb54d3ca3591d9097af381d, ProjectileMoveComponent.c and BaseProjectileComponent.c) expose launch input, velocity and instigator/parent getters. This investigation did not establish an authoritative script callback covering every impact, including missed/non-damaging shots. Accurate launch and impact capture remains a separate server-side producer task: establish and exercise the owning callback, preserve projectile identity, record timestamp/world-position and evidence type, then prove known muzzle/target and missed-shot cases through the existing intake. Do not infer a landing from velocity, a nearby death, a zero hitPosition, or projectile disappearance.

Follow-up validation: twelve model tests pass, including faction change/backward seek and faction switch/despawn before a delayed impact. Browser checks verified recorded-US filtering, configurable color, and direction hints disabled by default. No production Lobby2 scripts were changed.

## Stationary units and player bodies

New Lobby2 captures discover existing AI from the native unit registry, so a
stationary unit needs only its initial spawn position to remain visible.
Unused playable slots are excluded until occupied. After ownership is cleared,
a surviving previously occupied body remains in the Players filter and displays
its unit label without the former occupant's name. Names in the actor list, map
and event log follow the selected/event time, including backward seeks.
Actual entity removal still ends the actor's presence.

The 2026-11-02 discovery capture (01a19e06-4852-8ff7-8400-0000006a8b6b) passed
the production intake and range APIs: 378 records, 18 AI, two player bodies and
one cleared-ownership event. Model/loader regressions: 19 tests passed.
Older recordings cannot recover units that were never captured.

## Facing and native icons (2026-11-02)

Facing uses recorded body rotation, not weapon aim: Enfusion GetAngles returns
XYZ rotations, so Y (index 1) is yaw; legacy transform forward is row 2.
North is up, east right. Heading interpolates along the shortest angular path
only across the same short continuous intervals as position. Missing headings
stay unknown. Map options toggle facing pointers and native icons independently.
Vehicle category symbols stay upright for readability; their pointers rotate.
Without icons, the simple vehicle rectangle rotates with its body heading.

New spawn records carry optional iconResource/iconName from the native
SCR_EditableEntityComponent.GetInfo() presentation. The viewer maps only known
resources and symbols to bundled local PNGs; arbitrary telemetry URLs are never
loaded. Unknown/custom resources keep generic markers. These describe the unit's
spawn role/type, not equipment picked up later. Older captures can show facing
but cannot supply missing role metadata.

Artwork provenance: installed game 1.8.0.13, catalogue
721cd7b05eb54d3ca3591d9097af381d, game/data/data010.pak.
EditableEntities.imageset SHA256
4df591f0b78b55abd0fa69309054efab0f6b4a55dd0d9b3371c8546bce795996;
EditableEntities_atlas.edds SHA256
8725685fe284d78bfe57775be5dc0037732742cfe1866193d04f040c7ff55a6c.
LoadoutIcons.imageset SHA256
7cfb58da2748bde0b9380a2ad16b61d43466988189151a0f557c2f7edc2d4c3f;
LoadoutIcons-200_atlas.edds SHA256
0b78ce98f9c639007fbd5795d7395a1993730f556a27c052d45b29f6c065593f.
Converted EDDS to DDS, cropped named cells (2x LoadoutIcons RefSize coordinates),
trimmed transparent padding, and preserved artwork in PNG. Direct native editor
texture names map to the matching named atlas symbol. Artwork remains Bohemia
Interactive material. No inferred vehicle classification or external image fetch.

Live proof: M998, UH1H and USSR LAT returned their native icon references; yaw90
returned forward(1,0,0), yaw270 forward(-1,0,0). Recording
01a19e0e-ba7e-8a6d-8400-0000006f4026 passed production intake/read APIs with
1,007 records including 47 vehicle samples, zero drops. Browser tested this
capture on desktop and narrow viewport, with both toggles and no script errors.
Twenty-four model/loader/icon tests passed, including north-wrap, reverse seek,
gaps, missing orientation, legacy vehicle matrices and untrusted icon resources.

## Recorded map layers

`map-state` is a complete replacement snapshot for one faction; the empty faction key is mission/public content. Sampling spreads factions across frames and checks again after one second. Unchanged snapshots are omitted; changes lasting less than a sampling interval may not be captured. Replay treats the first faction snapshot and unit spawns sampled within the opening second as the opening scene, unless a telemetry gap intervenes. Subsequent snapshots take effect at their recorded times, including empty snapshots for deletion. Older recordings have no map layers.

Lobby2 reuses `GC_MapShapeComponent.AppendFactionSnapshot` for canonical enabled/faction filtering, polygon vertices, line/fill colors and widths, and inverted AO fills. Admin-only boundary hints are excluded. Authored/runtime briefing markers use their existing phase/faction visibility. Native shared custom and military markers come from copied static and disabled collections; client-local private markers are unavailable to the server. Marker positions, labels, rotation, sizing, native configuration/flags and military identity/dimension/color are preserved. Unsupported artwork is visibly reported and rendered with a generic symbol; military composite artwork is not yet reproduced.

GC Lobby captures shared [TilW Map Drawing](https://reforger.armaplatform.com/workshop/656AC01634459D8D) lines and polygons from the server cache. The map is initialized during world startup to provide the native coordinate bounds on dedicated servers. Playback preserves positions, width, color, opacity, faction visibility, and erasures. Private local strokes are absent from the server cache.

[Woody's USSR Tactical Graphics](https://reforger.armaplatform.com/workshop/6268CA95211B65E9) markers resolve from the recorded imageset and quad. Playback uses original map glyphs and keeps the recorded placement, rotation, color, and text.

Each snapshot supports up to 64 factions, 384 shapes, 512 markers and 64 KiB. Overflow stops capture explicitly. Map records stay out of Activity. Layers contains the combined markers and drawings switch and a manual marker selector for advanced review. A flag selects the complete snapshot for that faction. If it is missing, only the shared layer may stand in. An explicitly empty team snapshot stays empty.

Compact character and marker resource IDs resolve to known artwork using the website's roster metadata and event launch mappings. Full resource paths remain supported. Group symbols preserve interior markings.

Provenance: game1.8.0.13, catalogue721cd7b05eb54d3ca3591d9097af381d. `icons_mapMarkersUI.imageset` SHA25614f7ac4f8d8531d0694b9b44a360df54bdd8b3e771ba7b8be30b5ae339f68701; `icons_mapMarkersUI-200_atlas.edds` SHA2569f1a64db37c843727cdfcfacf56a6ba178be4bb4caeeac9bef346d08e77f659f. Both are in game/data/data010.pak/UI/Textures/Icons. Converted EDDS and cropped 91 named 2x atlas cells, preserving padding. Artwork remains Bohemia Interactive material.

Live proof: recording01a19e1e-6933-897d-8400-00000072245f, 9530 records, zero drops, 11 map snapshots, complete through production intake and read APIs. Public/US/USSR contents, concave polygon inversion, AO visibility and mission-marker deletion verified. Recording01a19e23-5486-8a30-8400-00000074f037 additionally proves native shared-marker deletion. Temporary markers were removed and map recovery is empty. Workbench compile passed; three existing Arland resource GUID errors remain. Browser checked desktop/mobile, faction layers, toggles, backward seek and continued playback. Optional MapDrawing and military symbol appearance remain outside this live proof.

Vehicle map symbols now use north-facing top-down silhouettes classified from recorded native vehicle icon metadata; their entire silhouette rotates with recorded yaw. These are viewer drawings, not exported native artwork. Unknown types use a generic vehicle silhouette.

Voice telemetry (Lobby2.Contracts 1.1.2): while speaking, a white speaker or radio
glyph replaces the role artwork inside the faction-colored marker. Radio takes
priority if both channels are active; the role returns on stop or lease expiry.
Voice does not add noise to the combat activity log. Start/refresh/stop records
remain inspectable under Server data. These are client-reported capture signals,
not audio or proof of reception. Old recordings have no voice indicators.
The model reconstructs speech on seek and clears it on ownership changes/death.
With zoom scaling enabled, symbols grow from an 8-pixel overview diameter to their fixed screen size. The dot, facing arrow, role or speaking icon, and status badges scale together. Name placement reserves space for icons and tries both sides of a unit. Names on the focused side appear earlier as you zoom in. Hover or select a unit to reveal a suppressed name when Names is enabled.

## Terrain rendering and performance

Playback composites baked terrain images beneath the actor and marker overlay. Roads, power lines, and the three contour intervals are generated during map export. At close zoom, Playback draws indexed road polygons where exports have the source geometry. Water, terrain shading, trees, bushes, and rocks use their existing raster layers. On hardware with WebGL 2, the camera redraws the visible area directly from resident textures and geometry at the viewport pixel density.

Buildings and walls retain their indexed footprints and model inspection. Older map exports with vector terrain bake their static layers once in a worker when the recording loads. The tile renderer remains available if this initialization fails.

Playback uses WebGL by default. It uploads road, contour, utility and structure geometry once per map when present, keeps the ground and scenery textures on the GPU, and culls offscreen geometry. At overview zoom, the renderer reuses a map-aligned terrain image up to 3072 pixels across. It switches to source geometry before any overview texel would be enlarged. Source contours use 20, 10, or 5 metre intervals based on zoom, with a heavier index line every fifth interval. Canvas 2D also strokes source contour paths during zoom and can reuse a supersampled contour layer during fixed-scale overview pans. Maps with only raster contours use the available contour interval for the current zoom. When WebGL cannot initialize or a map exceeds GPU limits, Canvas 2D draws the current viewport at display resolution using the loaded layers and indexed footprints. Add `terrain=worker` to the Playback URL to compare the same camera movement with the worker renderer.

## Repeating the checks

Run `node --test scripts/tests/playback-*.test.mjs` with jsdom available to Node, as for the other website DOM tests. The in-memory page test covers delayed responses, switching sides and recordings, drawing commands, overlapping units, reverse seeks, keyboard controls, links and panels. Set `GC_PLAYBACK_PACKAGE` to a published directory to test its stamped page and modules. The ReplayRetention test project also checks grouped reads on a disposable PostgreSQL instance. It takes an isolated loopback port and requires an empty database.

Run `node --expose-gc scripts/tests/benchmark-playback.mjs` and optionally supply the path to a baseline copy of `playback-model.mjs` with its imports. The deterministic workload simulates 128 players for ten minutes at 5 Hz. It retains 395,996 records' worth of movement and activity, including 11,996 shots. The benchmark warms the model and samples 1,200 nonsequential seeks. Compare checksums and repeat runs on the same machine.

In five alternating local runs against the pre-rework model, median retained heap fell from 273.0 to 59.1 MiB. Median p95 seek cost fell from 0.421 to 0.095 ms. These measurements exclude JSON parsing, the network, DOM, terrain and rendering. To measure a browser, open Recording → Recording statistics and check frame intervals and buffer stops while playing, panning, zooming and following a unit.
