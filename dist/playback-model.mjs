import { actorIcon } from "./playback-icons.mjs";

/** Recorded facts only. Interpolation is limited to adjacent, continuous samples. */
export const position = (d) =>
  d.position ?? (d.transform?.length === 12 ? d.transform.slice(9, 12) : null);
// GetAngles is XYZ rotation: Y is yaw. Legacy matrices store forward in row 2.
export function heading(data) {
  if (data.transform?.length === 12) {
    const [x, z] = [data.transform[6], data.transform[8]];
    return Number.isFinite(x) && Number.isFinite(z) && Math.hypot(x, z) > 1e-6
      ? ((Math.atan2(x, z) * 180) / Math.PI + 360) % 360
      : null;
  }
  const yaw = data.anglesDegrees?.[1];
  return Number.isFinite(yaw) ? ((yaw % 360) + 360) % 360 : null;
}
export const label = (p) =>
  (p ?? "").split("/").pop().replace(/\.et$/i, "").replace(/_/g, " ") ||
  "Unknown";

// Older recordings only identify roles through prefab and icon metadata.
const legacyAiRoles = new Map(Object.entries({
  aat: "Assistant Anti-Tank",
  ar: "Automatic Rifleman",
  at: "Anti-Tank",
  amg: "Assistant Machine Gunner",
  assistantmachinegunner: "Assistant Machine Gunner",
  ammo: "Ammo Bearer",
  ammobearer: "Ammo Bearer",
  antitank: "Anti-Tank",
  lat: "Anti-Tank",
  mat: "Anti-Tank",
  hat: "Anti-Tank",
  autorifleman: "Automatic Rifleman",
  automaticrifleman: "Automatic Rifleman",
  coy2ic: "Company 2IC",
  coyco: "Company Commander",
  crew: "Crew",
  crewcommander: "Crew Commander",
  crewdriver: "Crew Driver",
  crewgunner: "Crew Gunner",
  cw: "Section Commander",
  dpl: "Deputy Platoon Commander",
  driver: "Driver",
  droneco: "Drone Team Leader",
  dronedropper: "Drone Operator",
  dronefpv: "Drone Operator",
  engineer: "Engineer",
  fo: "Forward Observer",
  grenadier: "Grenadier",
  gl: "Grenadier",
  helicoptercrew: "Helicopter Crew",
  helicopterpilot: "Pilot",
  leader: "Leader",
  leadersquad: "Squad Leader",
  leaderteam: "Team Leader",
  machinegunner: "Machine Gunner",
  mg: "Machine Gunner",
  marksman: "Marksman",
  med: "Medic",
  medic: "Medic",
  mortar: "Mortar Crew",
  mortarcrew: "Mortar Crew",
  officer: "Officer",
  pilot: "Pilot",
  platoonleader: "Platoon Leader",
  platoonsergeant: "Platoon Sergeant",
  psg: "Platoon Sergeant",
  radiooperator: "Radio Operator",
  radioscout: "Radio Scout",
  rf: "Rifleman",
  rifleman: "Rifleman",
  riflemanlat: "Anti-Tank",
  rto: "Radio Operator",
  sapper: "Sapper",
  scout: "Scout",
  sharpshooter: "Sharpshooter",
  seniorrifleman: "Senior Rifleman",
  sniper: "Sniper",
  specialforces: "Special Forces",
  spotter: "Spotter",
  sr: "Senior Rifleman",
  squadleader: "Squad Leader",
  squadleaderalt: "Squad Leader",
  sl: "Squad Leader",
  teamleader: "Team Leader",
  tl: "Team Leader",
  unarmed: "Unarmed",
  unnarmed: "Unarmed",
}));

function aiRole(data) {
  const recorded = typeof data.roleName === "string" ? data.roleName.trim() : "";
  if (recorded && !recorded.startsWith("#")) return recorded;

  const icon = actorIcon(data)?.name ?? data.iconName;
  const category = /^EditableEntity_Character_(\w+)$/.exec(icon ?? "")?.[1];
  const iconRole = legacyAiRoles.get(category?.toLowerCase().replace(/_/g, ""));
  let prefabRole;
  const words = label(data.prefab).toLowerCase().split(/[^a-z0-9]+/);
  for (let i = 0; i < words.length; i++) {
    const role = legacyAiRoles.get(words.slice(i, i + 3).join("")) ??
      legacyAiRoles.get(words.slice(i, i + 2).join("")) ?? legacyAiRoles.get(words[i]);
    if (role && role !== "Rifleman") return role;
    if (role) prefabRole = role;
  }
  if (words[0] === "character" && words.slice(2).includes("pl")) return "Platoon Leader";
  return iconRole ?? prefabRole ?? "AI";
}

// Legacy telemetry records attached turrets as separate vehicle actors. Keep
// their identity; the map can omit a redundant label when the hull is visible.
function recordedVehicleModel(prefab) {
  const file = (prefab ?? "").split(/[\\/]/).pop().replace(/\.et$/i, "");
  const match = /^(.*?)_(gun_?mount|armed)(?:_|$)/i.exec(file);
  return match ? {family:match[1].toLowerCase(), mount:match[2].toLowerCase() !== "armed"} : null;
}

export function vehicleName(data) {
  const display = data.displayName?.trim();
  if (display && !display.startsWith("#")) return display;
  const prefab = (data.prefab ?? "").replace(/^\{[0-9a-f]{16}\}/i, "").split(/[\\/]/).pop();
  if (prefab) {
    const name = prefab.replace(/\.et$/i, "").replace(/_/g, " ").trim();
    if (name) return name.replace(/^(.+?) armed (.+)$/i, "$1 ($2)");
  }
  return actorIcon(data)?.label || "Vehicle";
}

export const factionKey = (data) => data.faction?.trim() || data.slotFaction?.trim() || "Unknown";
export function factionColor(key, recorded) {
  const packed = recorded?.[key];
  if (Number.isInteger(packed)) return "#" + (packed >>> 0).toString(16).padStart(8, "0").slice(2);
  return null;
}
export function latest(rows, time) {
  let lo = 0,
    hi = rows.length;
  while (lo < hi) {
    const m = (lo + hi) >> 1;
    if (rows[m].timeMs <= time) lo = m + 1;
    else hi = m;
  }
  return lo - 1;
}
export function buildModel(records, players = [], startMs) {
  const model = { startMs, actors: new Map(), riders: new Map(), mapStates: new Map(), shots: new Map(), pendingContacts: new Map(),
    shotTimeline: [], maxShotAge: 0, explosions: [], events: [], activity: [], deaths: [], gaps: [],
    combatByUnit:new Map(), hitLocations:{},
    factions: new Set(), playerFactions: new Set(), playerActors: new Set(), previous: null,
    names: new Map(players.map(p => [p.identity, p.name])) };
  appendRecords(model, [...records].sort((a,b) => a.sequence - b.sequence));
  return model;
}

// Most rows are 5 Hz motion. Retain only geometry and its interpolation evidence
// here. Ownership, appearance, equipment and stance have their own sparse history.
function sample(actor, row) {
  const d = row.data, p = position(d);
  if (!p) return;
  actor.positions.push({
    timeMs: row.timeMs, position: p, heading: heading(d),
    previousSampleMs: d.previousSampleMs, discontinuity: !!d.discontinuity || row.type === "death",
  });
  // Keep the camera extent incremental. Fitting, resizing and each video
  // pass should visit units, never rescan millions of movement samples.
  if (!Number.isFinite(p[0]) || !Number.isFinite(p[2])) return;
  if (p[0] === 0 && p[1] === 0 && p[2] === 0) { actor.origins++; return; }
  actor.nearest = Math.min(actor.nearest, Math.max(Math.abs(p[0]), Math.abs(p[2])));
  includePoint(actor.extent, p[0], p[2]);
}

function indexShot(model, track) {
  // An upper bound, including late contacts arriving in a subsequent batch.
  const age = track.shot.type === "grenade" ? track.lastTime - track.timeMs + 3000 : 700 * track.points.length + 150;
  model.maxShotAge = Math.max(model.maxShotAge, age);
}

export function* shotsAtTime(model, time) {
  const tracks = model.shotTimeline;
  const first = latest(tracks, time - model.maxShotAge - 1) + 1;
  const last = latest(tracks, time);
  for (let i = first; i <= last; i++) {
    const track = tracks[i];
    if (model.shots.get(track.shot.data.projectileId) === track) yield track;
  }
}

// The range API delivers records in sequence order, including across page boundaries.
export function appendRecords(model, rows) {
  const { actors, mapStates, shots, events, explosions, gaps, pendingContacts } = model;
  let previous = model.previous;
  if (rows.length) model.startMs ??= rows[0].timeMs;
  for (const row of rows) {
    if (previous && row.sequence > previous.sequence + 1) {
      const gap = { type: "gap", sequence: previous.sequence + 1, timeMs: previous.timeMs,
        data: { fromMs: previous.timeMs, untilMs: row.timeMs, reason: "missing-telemetry",
          droppedRecords: row.sequence - previous.sequence - 1 } };
      gaps.push(gap);
      events.push(gap);
    }
    previous = row;
    const d = row.data;
    if (row.type === "detonation") explosions.push(row);
    if (row.type === "map-state") {
      if (!mapStates.has(d.faction)) mapStates.set(d.faction, []);
      mapStates.get(d.faction).push(row);
    }
    if (row.type === "spawn")
      actors.set(d.entity, {
        id: d.entity,
        spawn: row,
        states: [],
        positions: [],
        extent: emptyExtent(), origins: 0, nearest: Infinity,
        voice: { local: [], radio: [] },
        vehicleModel: d.kind === "vehicle" ? recordedVehicleModel(d.prefab) : null,
        name: d.kind === "vehicle" ? vehicleName(d) : d.kind === "ai" ? aiRole(d) : label(d.prefab)
          .replace(/^Character\s+/i, "").replace(/^USSR\s+/i, ""),
        kind: d.kind,
      });
    const actor = actors.get(d.entity);
    const previousVehicle = row.type === "seat" && actor?.states.at(-1)?.data.vehicle;
    if (actor) {
      if (row.type === "state" || row.type === "vehicle-state") {
        sample(actor, row);
        const prev = actor.states.at(-1);
        if (d.stance != null && d.stance !== prev.data.stance)
          actor.states.push({...prev, timeMs: row.timeMs, data: {...prev.data, stance: d.stance}});
        continue;
      }
      if (row.type === "turret-state") (actor.turrets ??= []).push(row);
      if (actor.kind === "vehicle" && (row.type === "spawn" || row.type === "engine-state") &&
          typeof d.engineOn === "boolean") {
        // Integrate once per change so the rotor can stop in place and seek in either direction.
        const changes = actor.engines ??= [];
        const last = changes.at(-1);
        const elapsed = last ? last.elapsed + (last.on ? row.timeMs - last.timeMs : 0) : 0;
        changes.push({ timeMs: row.timeMs, on: d.engineOn, elapsed });
      }
      if (d.vehicle && actor.kind !== "vehicle") {
        if (!model.riders.has(d.vehicle)) model.riders.set(d.vehicle, new Set());
        model.riders.get(d.vehicle).add(actor);
      }
      if (["voice-start", "voice-refresh", "voice-stop"].includes(row.type))
        actor.voice[d.channel]?.push(row);
      if (["death", "despawn"].includes(row.type) ||
          (row.type === "ownership" && actor.states.at(-1)?.data.playerIdentity !== d.playerIdentity)) {
        const stop = { ...row, type: "voice-stop" };
        actor.voice.local.push(stop);
        actor.voice.radio.push(stop);
      }
      if (row.type === "spawn" || row.type === "death") sample(actor, row);
      if (
        [
          "spawn",
          "character-status",
          "death",
          "despawn",
          "seat",
          "equipment",
          "ownership",
          "appearance",
        ].includes(row.type)
      ) {
        const prev = actor.states.at(-1);
        let status = prev?.status ?? null;
        if (row.type === "death") status = "dead";
        else if (row.type === "character-status" && status !== "dead" &&
          ["conscious", "unconscious", "dead"].includes(d.status)) {
          status = d.status;
        }
        const human = row.type === "ownership" ? !!d.playerIdentity :
          row.type === "spawn" ? d.kind === "player" || (d.kind === "ai" && !!d.playerIdentity) : prev.human;
        const state = {
          timeMs: row.timeMs,
          data: row.type === "character-status" ? prev.data : row.type === "ownership"
            ? { ...prev?.data, slotId: -1, playerName: "", slotRole: "", rolePrefab: "", groupName: "", groupId: null, slotFaction: "", ...d }
            : { ...prev?.data, ...d },
          status,
          human,
          despawn: prev?.despawn || row.type === "despawn",
          wasPlayer:
            prev?.wasPlayer || d.kind === "player" || !!d.playerIdentity,
        };
        actor.states.push(state);
        const faction = factionKey(state.data);
        model.factions.add(faction);
        if (human && !state.despawn && actor.kind !== "vehicle" && actor.kind !== "spectator") {
          model.playerActors.add(actor);
          if (faction !== "Unknown") model.playerFactions.add(faction);
        }
      }
    }
    if (row.type === "shot" || row.type === "grenade") {
      const points = pendingContacts.get(d.projectileId) ?? [];
      let lastTime = row.timeMs;
      for (const point of points) lastTime = Math.max(lastTime, point.timeMs);
      const track = { timeMs: row.timeMs, shot: row, points, lastTime };
      shots.set(d.projectileId, track);
      model.shotTimeline.push(track);
      indexShot(model, track);
      pendingContacts.delete(d.projectileId);
    }
    if (
      ["impact", "detonation", "damage", "projectile-sample"].includes(
        row.type,
      ) &&
      d.projectileId
    ) {
      const shot = shots.get(d.projectileId);
      if (shot) {
        shot.points.push(row);
        shot.lastTime = Math.max(shot.lastTime, row.timeMs);
        indexShot(model, shot);
      } else {
        if (!pendingContacts.has(d.projectileId)) pendingContacts.set(d.projectileId, []);
        pendingContacts.get(d.projectileId).push(row);
      }
    }
    if (row.type === "seat") {
      if (d.vehicle || previousVehicle) {
        const change = {...row, previousVehicle:previousVehicle || ""};
        events.push(change);
        model.activity.push(change);
      }
    } else if (["shot", "grenade", "damage", "death", "impact", "detonation", "gap"].includes(row.type)) {
      events.push(row);
      if (row.type !== "impact" && row.type !== "gap") model.activity.push(row);
    }
    if (row.type === "death") model.deaths.push(row);
    if (row.type === "death" || row.type === "damage") {
      // Keep references only. Selecting a unit never rescans the recording.
      const other = row.type === "death" ? d.killer : d.attacker;
      for (const id of [d.entity, other === d.entity ? null : other]) {
        if (!id) continue;
        if (!model.combatByUnit.has(id)) model.combatByUnit.set(id, []);
        model.combatByUnit.get(id).push(row);
      }
    }
    if (row.type === "gap") gaps.push(row);
  }
  model.previous = previous;
}
export function actorStateAt(model, actor, time) {
  if (time < actor.spawn.timeMs) {
    if (!openingObservation(model, actor.spawn, time)) return null;
    time = actor.spawn.timeMs;
  }
  return actor.states[latest(actor.states, time)];
}
export function actorAt(
  model,
  actor,
  time,
  interpolate = true,
  includeDespawn = false,
) {
  const state = actorStateAt(model, actor, time);
  if (!state) return null;
  const { data, status, despawn, wasPlayer, human } = state;
  time = Math.max(time, actor.spawn.timeMs);
  const dead = status === "dead";
  if (despawn && !includeDespawn) return null;
  const idx = latest(actor.positions, time),
    prev = actor.positions[idx],
    next = actor.positions[idx + 1];
  // A transform sample must supersede a spawn's position field.
  let p = prev?.position ?? null;
  let facing = prev?.heading ?? null;
  let inferred = false;
  const gap = model.gaps.some(
    (g) => time >= g.data.fromMs && time <= g.data.untilMs,
  );
  const crossesGap =
    prev &&
    next &&
    model.gaps.some(
      (g) => g.data.fromMs <= next.timeMs && g.data.untilMs >= prev.timeMs,
    );
  // Unchanged observations aren't written. Hold until the last successful
  // observation, even if the previous written position was seconds earlier.
  const observed = next?.previousSampleMs;
  const start = Number.isFinite(observed) && observed > prev?.timeMs ? observed : prev?.timeMs;
  if (
    interpolate &&
    !dead &&
    !gap &&
    !crossesGap &&
    prev &&
    next &&
    !next.discontinuity &&
    next.timeMs - start <= 1000 && time > start &&
    next.timeMs > start
  ) {
    const a = prev.position,
      b = next.position,
      f = (time - start) / (next.timeMs - start);
    p = a.map((v, i) => v + (b[i] - v) * f);
    const nextFacing = next.heading;
    if (facing !== null && nextFacing !== null)
      facing =
        (facing + (((nextFacing - facing + 540) % 360) - 180) * f + 360) % 360;
    inferred = f > 0;
  }
  const kind =
    data.kind === "vehicle" ? "vehicle" : wasPlayer ? "player" : "ai";
  const vehicle = data.vehicle && actor.kind !== "vehicle" ? model.actors.get(data.vehicle) : null;
  const carrier = vehicle?.kind === "vehicle" ? actorAt(model, vehicle, time, interpolate) : null;
  const engine = actor.engines?.[latest(actor.engines, time)];
  const known = engine && !dead && !despawn && !gap &&
    !model.gaps.some(g => g.data.untilMs > engine.timeMs && g.data.untilMs <= time);
  return {
    id: actor.id,
    carrier,
    data,
    position: carrier?.position ?? p,
    heading: facing,
    engineOn: known ? engine.on : null,
    engineMs: known ? engine.elapsed + (engine.on ? time - engine.timeMs : 0) : 0,
    status,
    human,
    dead,
    kind,
    name: actorName(model, actor, data),
    faction: (kind === "vehicle" && crewFaction(model, actor.id, time)) || factionKey(data),
    turrets: kind === "vehicle" && !dead && !gap ? turretHeadings(model, actor, time, interpolate) : null,
    inferred,
    gap,
    voice: !dead && !despawn && !gap && data.playerIdentity
      ? voiceAt(actor, time) : null,
    lastTime: prev?.timeMs ?? actor.spawn.timeMs,
  };
}
function crewFaction(model, id, time) {
  const counts = new Map();
  for (const person of model.riders.get(id) ?? []) {
    const state = person.states[latest(person.states, time)];
    if (state?.data.vehicle !== id || state.despawn || state.status === "dead") continue;
    const key = factionKey(state.data);
    if (key !== "Unknown") counts.set(key, (counts.get(key) ?? 0) + 1);
  }
  let result, best = 0;
  for (const [key, count] of counts) {
    if (count > best) { best = count; result = key; }
  }
  return result;
}

function turretYaw(mount) {
  const [x,,z] = mount?.direction ?? [];
  if (!mount?.directionAvailable || !mount.hasWeapon || !(Math.hypot(x,z) > 1e-6)) return null;
  return (Math.atan2(x,z) * 180 / Math.PI + 360) % 360;
}

function turretHeadings(model, actor, time, interpolate) {
  if (!actor.turrets) return null;
  const i = latest(actor.turrets, time);
  const a = actor.turrets[i], b = actor.turrets[i + 1];
  if (!a?.data.available || model.gaps.some(g => g.data.fromMs >= a.timeMs && g.data.untilMs <= time)) return [];
  const blend = interpolate && b?.data.available && b.timeMs - a.timeMs <= 1000 &&
    !model.gaps.some(g => g.data.fromMs <= b.timeMs && g.data.untilMs >= a.timeMs);
  const angles = [];
  for (const mount of a.data.turrets ?? []) {
    const yaw = turretYaw(mount);
    if (yaw === null) continue;
    const next = blend ? turretYaw(b.data.turrets?.find(t =>
      t.managerId === mount.managerId && t.slotId === mount.slotId &&
      t.seatIndex === mount.seatIndex && t.compartmentType === mount.compartmentType)) : null;
    if (next === null) angles.push(yaw);
    else {
      const fraction = (time - a.timeMs) / (b.timeMs - a.timeMs);
      angles.push((yaw + (((next - yaw + 540) % 360) - 180) * fraction + 360) % 360);
    }
  }
  return angles;
}

export function vehicleOccupants(model, vehicleId, time) {
  const occupants = [];
  for (const actor of model.riders.get(vehicleId) ?? []) {
    const state = actor.states[latest(actor.states, time)];
    if (state?.data.vehicle === vehicleId && !state.despawn)
      occupants.push(actorNameAt(model, actor, time));
  }
  return occupants.sort((a,b) => a.localeCompare(b));
}

export function voiceAt(actor, time) {
  for (const channel of ["radio", "local"]) {
    const rows = actor.voice?.[channel] ?? [];
    const row = rows[latest(rows, time)];
    if (row && row.type !== "voice-stop" && time < row.timeMs + row.data.validForMs)
      return channel;
  }
  return null;
}
export function actorNameAt(model, actor, time) {
  const index = latest(actor.states, time);
  return actorName(model, actor, actor.states[index]?.data);
}
function actorName(model, actor, data) {
  if (actor.kind === "vehicle") return actor.name;
  const identity = data?.playerIdentity;
  if (identity) return data.playerName || model.names.get(identity) || "Player";
  return actor.name;
}
export function shotAt(shot, time, ttl = 3000) {
  const r = shot.shot,
    d = r.data;
  if (r.timeMs > time) return null;
  if (r.type === "grenade") {
    if (time - shot.lastTime > ttl) return null;
    const last = shot.points.findLast(
      (p) => p.timeMs <= time && (p.type === "projectile-sample" || p.type === "impact" || p.type === "detonation"),
    );
    const contact = last && last.type !== "projectile-sample";
    if (!last || time - last.timeMs > (contact ? ttl : 600)) return null;
    return { from: last.data.position, to: last.data.position, confirmed: contact,
      evidence: contact ? "Recorded grenade contact" : "Sampled grenade position", actor: d.entity };
  }
  // Skip expired shots before scanning contacts on every frame.
  if (time - r.timeMs > 700 * shot.points.length + 150) return null;
  // The display clock belongs to the tracer only. Damage and activity retain
  // their recorded times even when contact callbacks are batched or delayed.
  const contacts = shot.points.filter(p => p.type === "impact" || p.type === "detonation");
  const hits = contacts.length ? contacts : shot.points.filter(
    p => p.type === "damage" && p.data.position?.some(v => v !== 0),
  );
  const speed = d.velocity && Math.hypot(...d.velocity);
  let age = time - r.timeMs, from = d.origin;
  if (!hits.length) {
    if (!speed || age >= 150) return null;
    const seconds = Math.min(0.15, 60 / speed);
    const to = from.map((v, i) => v + d.velocity[i] * seconds);
    return tracerSegment(from, to, age, seconds * 1000, d.entity);
  }

  for (const hit of hits) {
    const to = hit.data.position;
    const distance = Math.hypot(to[0] - from[0], to[2] - from[2]);
    // Make even same-frame contacts visible, with a bounded flight per leg.
    const duration = Math.max(100, Math.min(700, distance * 1000 / (speed || 800)));
    if (age <= duration || hit === hits.at(-1))
      return tracerSegment(from, to, age, duration, d.entity, hit);
    age -= duration;
    from = to;
  }
}

function tracerSegment(from, to, age, duration, actor, hit) {
  const fadeMs = 60;
  if (age >= duration + fadeMs) return null;
  const head = Math.min(age, duration);
  const point = ms => from.map((v, i) => v + (to[i] - v) * (ms / duration));
  return {
    from: point(Math.max(0, head - 40)),
    to: head === duration ? to : point(head),
    opacity: 1 - (age - head) / fadeMs,
    confirmed: !!hit && age >= duration && hit.type !== "damage",
    evidence: !hit ? "Initial direction only · landing unknown" :
      age < duration ? "Interpolated flight" :
      hit.type === "damage" ? "Recorded damage point" : "Recorded contact",
    actor,
  };
}
export function eventActors(row, model) {
  const d = row.data;
  const shooter = model?.shots.get(d.projectileId)?.shot.data.entity;
  return [d.entity, d.attacker, d.killer, d.vehicle, row.previousVehicle, d.target, shooter].filter(
    Boolean,
  );
}
// Evidence retains the shooter's firing-time affiliation, even after switching
// factions or despawning. Other participants use their last state at event time.
export function eventActorAt(model, actor, row) {
  const shot = model.shots.get(row.data.projectileId)?.shot;
  const time = shot?.data.entity === actor.id ? shot.timeMs : row.timeMs;
  return actorAt(model, actor, time, false, true);
}
function includePoint(box, x, z) {
  if (!Number.isFinite(x) || !Number.isFinite(z)) return;
  box[0] = Math.min(box[0], x);
  box[1] = Math.min(box[1], z);
  box[2] = Math.max(box[2], x);
  box[3] = Math.max(box[3], z);
}

function emptyExtent() { return [Infinity, Infinity, -Infinity, -Infinity]; }

function annotationExtent(model) {
  const box = emptyExtent();
  for (const states of model.mapStates.values()) {
    for (const {data} of states) {
      for (const shape of data.shapes)
        for (let i = 0; i < shape.points.length; i += 2)
          includePoint(box, shape.points[i], shape.points[i + 1]);
      for (const marker of data.markers)
        includePoint(box, marker.position[0], marker.position[2]);
    }
  }
  return box;
}

export function bounds(model, report) {
  const tracks = emptyExtent();
  const extremes = [], players = emptyExtent();
  let origins = 0, nearest = Infinity, spectators = 0;
  for (const actor of model.actors.values()) {
    const spawn = actor.spawn.data;
    if (actor.kind === "spectator" || /spectator.*camera|camera.*spectator/i.test(spawn.prefab ?? "")) {
      spectators++;
      continue;
    }
    origins += actor.origins;
    nearest = Math.min(nearest, actor.nearest);
    const [left, bottom, right, top] = actor.extent;
    if (!Number.isFinite(left)) continue;
    if (report) {
      const prefab = spawn.prefab?.split("/").pop();
      if (left < tracks[0]) extremes[0] = prefab;
      if (bottom < tracks[1]) extremes[1] = prefab;
      if (right > tracks[2]) extremes[2] = prefab;
      if (top > tracks[3]) extremes[3] = prefab;
      if (actor.states.at(-1)?.wasPlayer) {
        includePoint(players, left, bottom);
        includePoint(players, right, top);
      }
    }
    includePoint(tracks, left, bottom);
    includePoint(tracks, right, top);
  }
  // Preserve origin-only tracks and real activity within the normal fit padding.
  if (origins && (!Number.isFinite(nearest) || nearest <= 30)) includePoint(tracks, 0, 0);
  const hasTracks = Number.isFinite(tracks[0]);
  const annotations = (!hasTracks || report) ? annotationExtent(model) : null;
  if (report) Object.assign(report, {tracks:hasTracks ? tracks : null, extremes,
    players:Number.isFinite(players[0]) ? players : null,
    annotations:Number.isFinite(annotations[0]) ? annotations : null, origins, spectators});
  const box = hasTracks ? tracks : annotations;
  return Number.isFinite(box[0])
    ? [box[0] - 30, box[1] - 30, box[2] + 30, box[3] + 30]
    : [0, 0, 1000, 1000];
}

// The server samples the opening scene over several ticks. Use only the
// first observation in its opening second, and never backfill across a gap.
function openingObservation(model, row, time) {
  return time >= model.startMs && row.timeMs <= model.startMs + 1000 &&
    !model.gaps.some(g => g.data.fromMs < row.timeMs && g.data.untilMs > time);
}

export function mapStateAt(model, faction, time) {
  const states = model.mapStates.get(faction) ?? [];
  const index = latest(states, time);
  if (index >= 0) return states[index].data;
  return states.length && openingObservation(model, states[0], time) ? states[0].data : null;
}


// Each faction snapshot already contains the markers visible to everyone.
// Rebuild the union only when the active snapshot changes (including a backward seek).
export const allMarkerFactions = "@all";
const mergedMaps = new WeakMap();
export function visibleMapState(model, faction, time) {
  if (faction !== allMarkerFactions) return mapStateAt(model, faction, time);
  const snapshots = [];
  for (const key of model.mapStates.keys()) {
    const state = mapStateAt(model, key, time);
    if (state) snapshots.push(state);
  }
  if (!snapshots.length) return null;
  const cached = mergedMaps.get(model);
  if (cached?.snapshots.length === snapshots.length && snapshots.every((s,i) => s === cached.snapshots[i]))
    return cached.state;
  function unique(field) {
    const items = new Map();
    for (const snapshot of snapshots)
      for (const item of snapshot[field]) items.set(JSON.stringify(item), item);
    return [...items.values()];
  }
  const state = {markers:unique("markers"), shapes:unique("shapes"),
    markersAvailable:snapshots.some(s => s.markersAvailable), drawingsAvailable:snapshots.some(s => s.drawingsAvailable)};
  mergedMaps.set(model, {snapshots,state});
  return state;
}
