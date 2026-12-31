import { actorStateAt, allMarkerFactions, factionKey, mapStateAt, visibleMapState } from "./playback-model.mjs";

// Keep a flag available throughout the mission, even before the first spawn or
// after a wipe. Count live owners at the playhead, independently of visibility.
export function playerCounts(model, time) {
  const counts = new Map();
  const seen = new Set();
  for (const actor of model.playerActors) {
    const state = actorStateAt(model, actor, time);
    if (!state?.human || state.status === "dead" || state.despawn) continue;
    const id = state.data.playerIdentity || actor.id;
    const key = factionKey(state.data);
    if (seen.has(id) || !model.playerFactions.has(key)) continue;
    seen.add(id);
    counts.set(key, (counts.get(key) ?? 0) + 1);
  }
  return counts;
}

// A complete snapshot (including an empty one) supersedes earlier public data.
// When no snapshot has arrived for this team, never substitute the opposing map.
export function focusedMap(model, focus, markerLayer, time) {
  const key = focus ?? markerLayer;
  if (key === allMarkerFactions) return visibleMapState(model, key, time);
  return mapStateAt(model, key, time) ?? mapStateAt(model, "", time);
}

export function unitEmphasis(state, focus) {
  if (!focus) return "normal";
  if (state.faction !== focus) return "muted";
  return state.human || state.kind === "vehicle" ? "highlight" : "normal";
}

// Positions are in Enfusion world metres. Use the recorded Y coordinate for
// ordering. Keep the initially chosen unit as the centre when cycling a stack.
export function overlappingUnits(hits, id) {
  const anchor = hits.find(hit => hit.id === id);
  if (!anchor?.showIcon) return [];
  return hits.filter(hit => hit.showIcon &&
    (hit.p[0] - anchor.p[0]) ** 2 + (hit.p[1] - anchor.p[1]) ** 2 <= (hit.radius + anchor.radius) ** 2)
    .sort((a,b) => b.elevation - a.elevation || (a.id < b.id ? -1 : a.id > b.id ? 1 : 0))
    .map(hit => hit.id);
}

// Work from the topmost symbol down so ties go to the unit visible on top.
export function pickUnit(hits, x, y) {
  let nearest, distance = Infinity;
  for (let i = hits.length - 1; i >= 0; i--) {
    const hit = hits[i], box = hit.labelBounds;
    if (box && x >= box[0] && x <= box[2] && y >= box[1] && y <= box[3]) return hit;
    if (!hit.showIcon) continue;
    const d = (hit.p[0] - x) ** 2 + (hit.p[1] - y) ** 2;
    if (d <= hit.hitRadius ** 2 && d < distance) { nearest = hit; distance = d; }
  }
  return nearest;
}

// Relative seconds make links independent of the server's absolute world clock.
export function momentLink(origin, recording, elapsedMs, focus, view) {
  const url = new URL("/playback", origin);
  url.searchParams.set("server", recording.serverId);
  url.searchParams.set("recording", recording.recordingId);
  url.searchParams.set("t", String(+Math.max(0, elapsedMs / 1000).toFixed(6)));
  if (focus) url.searchParams.set("faction", focus);
  url.searchParams.set("view", [view.x, view.z, view.scale].map(n => +n.toFixed(6)).join(","));
  return url.href;
}

export function readMoment(params, summary) {
  const t = Number(params.get("t"));
  if (!params.has("t") || !Number.isFinite(t) || t < 0) return null;
  const parts = (params.get("view") ?? "").split(",");
  const [x, z, scale] = parts.map(Number);
  const validView = parts.length === 3 && parts.every(p => p.trim()) &&
    [x, z, scale].every(Number.isFinite) && Math.abs(x) <= 1e6 &&
    Math.abs(z) <= 1e6 && scale >= .0001 && scale <= 30;
  return {time: Math.min(summary.untilMs, summary.fromMs + t * 1000),
    focus: params.get("faction"), view: validView ? {x, z, scale} : null};
}
