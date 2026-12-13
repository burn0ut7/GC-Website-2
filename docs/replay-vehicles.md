# Replay vehicle inventory

The viewer draws original overhead silhouettes so the body and each recorded turret can turn independently. Native editor images are side views. The recorded prefab takes priority over display name and editor icon. Unknown vehicles have a generic outline.

This audit covers 413 distinct vehicle-related prefab references in GC Missions dev 3f2804a world layers, cross-checked with GC Workshop dev fc3adcf dependencies. The references include variants, scenery, parts and support objects. Missions may use only a subset of a mod's assets.

| Artwork | Examples in mission layers |
| --- | --- |
| Light car | UAZ-452/469, M151A2, Land Rover 3 Series, S105, S1203 |
| Wide utility | M997, M998, M1025, M1046, M1151, M1167, JLTV, M1240, TIGR, K4386 |
| Cargo truck | M923A1, Ural 4320, including tankers |
| Scout | BRDM-1/2 |
| Eight-wheel carrier | BTR-70 |
| Wide eight-wheel carrier | LAV-25/A2, Stryker, K-17 |
| Tracked carrier | M113, M113A2/A3 |
| Separate tracked fighting vehicle profiles | BMP-1/2 and M2A2/A3 Bradley |
| Angular and round tank profiles | M1A1 Abrams and T-72A/B, T-90M2, T-14. M1A3 is an additional name match, absent from the audited layers. |
| Utility helicopter | UH-1H, UH/MH-60, Mi-8, Gazelle |
| Separate helicopter profiles | AH-1 Cobra, AH-64 Apache, AH/MH-6 Little Bird, Mi-24 Hind |
| Other silhouettes | Motorbike, RHIB, fixed-wing aircraft, standalone mounts |

The most common known faction among living occupants determines the vehicle color and faction filter. Ties use the first matching rider in recording order. Empty vehicles use their own recorded faction.

GC Lobby main d4727d5 already emits replacement turret-state snapshots. The viewer uses world direction, matches mounts by manager, slot and seat, and interpolates the shortest turn between continuous observations up to one second apart. Mount offsets are symbolic. The viewer omits the direction indicator when a recording lacks valid observations.

## Engine activity

GC Lobby includes a boolean `engineOn` in the existing vehicle spawn record when a vehicle controller is available. Each subsequent native start or stop produces one `engine-state` record with the same recording-local `entity` and the new `engineOn` value. These records use the session clock and stay out of the activity feed. There is no engine heartbeat, RPM stream or rotor telemetry.

The viewer adds up running time at each transition. It uses the replay clock to turn the rotor behind the fuselage or draw two fading exhaust puffs behind a motor vehicle. Animation speed is illustrative. Pause, seek, and video export use the same calculation. A stopped rotor holds its last angle. Select the vehicle to see Engine on or Engine off. Older recordings and vehicles without a controller have no engine indication. After missing telemetry, the viewer waits for a known state before resuming the effect.
