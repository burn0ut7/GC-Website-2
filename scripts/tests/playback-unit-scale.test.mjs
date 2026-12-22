import test from "node:test";
import assert from "node:assert/strict";
import { unitLabelSize, unitSymbolSize } from "../../dist/playback-unit-scale.mjs";

test("unit names shrink below one pixel at overview and stop growing at 12 pixels", () => {
  assert.deepEqual([0.25, 1, 2, 4, 20, 30].map(scale => unitLabelSize(scale)),
    [0.75, 3, 6, 12, 12, 12]);
});

test("world-scale markers can keep growing after names reach full size", () => {
  for (const scale of [5, 10]) {
    assert.equal(unitSymbolSize("unit", null, scale, true).radius, scale);
    assert.equal(unitSymbolSize("unit", null, scale, false).radius, 14);
    assert.equal(unitLabelSize(scale), 12);
  }
});
