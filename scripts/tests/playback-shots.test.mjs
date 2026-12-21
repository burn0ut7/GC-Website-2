import test from "node:test";
import assert from "node:assert/strict";
import { appendRecords, buildModel, shotAt } from "../../dist/playback-model.mjs";

const shot = { sequence: 1, timeMs: 1000, type: "shot",
  data: { projectileId: "a", entity: 1, origin: [10, 5, 20], velocity: [800, 0, 0] } };
const impact = { sequence: 2, timeMs: 11000, type: "impact",
  data: { projectileId: "a", position: [210, 15, 20] } };

test("short trail moves independently of delayed callbacks across pages, pauses and backward seeks", () => {
  const model = buildModel([shot]);
  const track = model.shots.get("a");
  appendRecords(model, [impact]);
  assert.equal(shotAt(track, 999), null);
  assert.deepEqual(shotAt(track, 1000).to, shot.data.origin);
  assert.deepEqual(shotAt(track, 1010).to, [18, 5.4, 20]);
  const midway = shotAt(track, 1125);
  assert.equal(midway.from[0], 78);
  assert.deepEqual(midway.to, [110, 10, 20]);
  assert.equal(midway.confirmed, false);
  assert.deepEqual(shotAt(track, 1250).to, impact.data.position);
  assert.equal(shotAt(track, 1280).opacity, 0.5);
  assert.equal(shotAt(track, 1310), null);
  assert.equal(shotAt(track, 11000), null);
  assert.deepEqual(shotAt(track, 1125), midway);
});

test("each ricochet starts at its preceding contact", () => {
  const track = buildModel([shot, impact, { ...impact, sequence: 3, timeMs: 13000,
    data: { projectileId: "a", position: [210, 5, 100] } }]).shots.get("a");
  assert.deepEqual(shotAt(track, 1275).from, impact.data.position);
  assert.deepEqual(shotAt(track, 1275).to, [210, 12.5, 40]);
});

test("contact callback before launch still shows travel", () => {
  const track = buildModel([{ ...impact, sequence: 0, timeMs: 990 }, shot]).shots.get("a");
  assert.deepEqual(shotAt(track, 1125).to, [110, 10, 20]);
  assert.equal(shotAt(track, 1250).confirmed, true);
});

test("unlinked shots use a short velocity cue and ignore unset damage positions", () => {
  const track = buildModel([shot, { ...impact, type: "damage",
    data: { projectileId: "a", position: [0, 0, 0] } }]).shots.get("a");
  assert.deepEqual(shotAt(track, 1050).to, [50, 5, 20]);
  assert.deepEqual(shotAt(track, 1100).to, [70, 5, 20]);
  assert.equal(shotAt(track, 1151), null);
});

test("grenades still wait for an observed sample or contact", () => {
  const track = buildModel([{ ...shot, type: "grenade" }, impact]).shots.get("a");
  assert.equal(shotAt(track, 6000), null);
  assert.deepEqual(shotAt(track, 11000).from, impact.data.position);
});
