import test from "node:test";
import assert from "node:assert/strict";
import { appendRecords, buildModel, shotAt } from "../../dist/playback-model.mjs";

const shot = { sequence: 1, timeMs: 1000, type: "shot",
  data: { projectileId: "a", entity: 1, origin: [10, 5, 20], velocity: [800, 0, 0] } };
const impact = { sequence: 2, timeMs: 11000, type: "impact",
  data: { projectileId: "a", position: [110, 15, 220] } };

test("flight follows recording time across pages, pauses and backward seeks", () => {
  const model = buildModel([shot]);
  const track = model.shots.get("a");
  appendRecords(model, [impact]);
  assert.equal(shotAt(track, 999), null);
  assert.deepEqual(shotAt(track, 1000).to, shot.data.origin);
  assert.deepEqual(shotAt(track, 6000).to, [60, 10, 120]);
  assert.equal(shotAt(track, 6000).confirmed, false);
  assert.deepEqual(shotAt(track, 11000).to, impact.data.position);
  assert.equal(shotAt(track, 11000).confirmed, true);
  assert.equal(shotAt(track, 14001), null);
  assert.deepEqual(shotAt(track, 3500).to, [35, 7.5, 70]);
});

test("each ricochet starts at its preceding contact", () => {
  const track = buildModel([shot, impact, { ...impact, sequence: 3, timeMs: 13000,
    data: { projectileId: "a", position: [90, 5, 200] } }]).shots.get("a");
  assert.deepEqual(shotAt(track, 12000).from, impact.data.position);
  assert.deepEqual(shotAt(track, 12000).to, [100, 10, 210]);
});

test("contact callback before launch resolves immediately on the launch frame", () => {
  const track = buildModel([{ ...impact, sequence: 0, timeMs: 990 }, shot]).shots.get("a");
  assert.deepEqual(shotAt(track, 1000).to, impact.data.position);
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
