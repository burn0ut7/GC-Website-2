import test from "node:test";
import assert from "node:assert/strict";
import { bankMask, softenBanks, tintWater } from "../../dist/playback-water.mjs";

test("packaged depth stops stay blue and become darker with depth", () => {
  let previous = 256;
  for (const blue of [255, 235, 214, 179, 130, 83]) {
    const pixel = new Uint8ClampedArray([255, 255, blue, 255]);
    tintWater(pixel);
    const [r,g,b,a] = pixel;
    assert.ok(r < g && g < b && b <= 170);
    assert.equal(a, 255);
    if (blue < 255) {
      assert.ok(b < previous);
      previous = b;
    }
  }
});

test("a faint creek gains coverage without filling transparent terrain", () => {
  const pixels = new Uint8ClampedArray([255,255,255,0, 172,226,235,27]);
  tintWater(pixels);
  assert.deepEqual([...pixels.slice(0,4)], [255,255,255,0]);
  assert.deepEqual([...pixels.slice(4,7)], [105,153,170]);
  assert.ok(pixels[7] > 100 && pixels[7] < 255);
});

test("paper fringes are removed across strip boundaries at twice the water resolution", () => {
  const banks = bankMask(64,64);
  const stream = new Uint8ClampedArray(64*4);
  stream.set([172,226,235,33],4);
  tintWater(stream,banks,31);
  const row = new Uint8ClampedArray(128*4).fill(255);
  row.set([61,70,44,255],4);
  softenBanks(row,banks,128,128,64);
  assert.deepEqual([...row.slice(0,4)], [68,79,62,255]);
  assert.deepEqual([...row.slice(4,8)], [61,70,44,255]);
  assert.deepEqual([...row.slice(-4)], [255,255,255,255]);
});
