// node --expose-gc scripts/tests/benchmark-playback.mjs [path to playback-model.mjs]
// Deterministic workload. Model cost excludes the network, JSON parsing, DOM and GPU.
import {pathToFileURL} from "node:url";
import assert from "node:assert/strict";
const replay = await import(process.argv[2] ? pathToFileURL(process.argv[2]) : "../../dist/playback-model.mjs");
if (!global.gc) throw new Error("Use node --expose-gc for comparable retained memory.");
const players = 128, samples = 3000, stepMs = 200;
const ids = Array.from({length: players}, (_, i) => "entity-" + i);
let sequence = 0;
function batch(tick) {
  const timeMs = tick * stepMs, rows = [];
  function emit(type, data) { rows.push({sequence: ++sequence, timeMs, type, data}); }
  for (const [i, entity] of ids.entries()) {
    const position = [i * 3 + tick * .2, 15.12, 800 + Math.sin(tick * .01) * 10];
    if (!tick) emit("spawn", {entity, position, kind:"player", faction:i % 2 ? "A" : "B",
      playerIdentity:"identity-" + i, playerName:"Player " + i, slotId:i, slotRole:"Rifleman",
      groupName:"Section " + (i >> 3), prefab:"Character_Rifleman.et", anglesDegrees:[0,0,0]});
    else emit("state", {entity, position, anglesDegrees:[0,tick % 360,0], previousSampleMs:timeMs - stepMs,
      velocity:[1,0,0], aimRadians:[0,0,0], lookRadians:[0,0,0], discontinuity:false, stance:Math.trunc(tick / 100) % 3,
      flags:0, command:21, lean:0, dynamicStance:1, movement:1});
    if (tick && (tick + i) % 32 === 0)
      emit("shot", {entity, projectileId:"p" + sequence, origin:position, velocity:[800,0,0]});
  }
  return rows;
}
global.gc();
const initial = process.memoryUsage().heapUsed;
const model = replay.buildModel([], [], 0);
let appendMs = 0;
for (let i = 0; i < samples; i++) {
  const rows = batch(i), start = performance.now();
  replay.appendRecords(model, rows);
  appendMs += performance.now() - start;
}
global.gc();
const heapMiB = (process.memoryUsage().heapUsed - initial) / 1048576;
const timings = [];
let checksum = 0;
for (let i = -100; i < 1200; i++) {
  const time = ((i + 100) * 97391) % ((samples - 1) * stepMs);
  const start = performance.now();
  for (const actor of model.actors.values()) {
    const state = replay.actorAt(model, actor, time);
    checksum += state.position[0] + (state.data.stance ?? 0);
  }
  const tracks = replay.shotsAtTime ? replay.shotsAtTime(model, time) : model.shots.values();
  for (const shot of tracks) if (replay.shotAt(shot, time)) checksum++;
  if (i >= 0) timings.push(performance.now() - start);
}
assert.ok(Number.isFinite(checksum));
timings.sort((a,b) => a-b);
const round = n => Math.round(n * 1000) / 1000;
const fitTimings = [];
for (let i=0; i<10; i++) {
  const start = performance.now();
  const extent = replay.bounds(model);
  if (i >= 3) fitTimings.push(performance.now()-start);
  assert.ok(extent.every(Number.isFinite));
}
fitTimings.sort((a,b) => a-b);
console.log(JSON.stringify({players, samples, records:sequence, shots:model.shots.size,
  appendMs:round(appendMs), heapMiB:round(heapMiB), seekMedianMs:round(timings[600]),
  seekP95Ms:round(timings[1140]), fitMedianMs:round(fitTimings[3]), checksum:round(checksum)}));
