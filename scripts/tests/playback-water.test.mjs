import test from "node:test";
import assert from "node:assert/strict";
import { bankColors, bankMask, softenBanks, tintWater } from "../../dist/playback-water.mjs";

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

test("a faint creek has a short antialiased edge and no outer haze", () => {
  const pixels = new Uint8ClampedArray([0, 4, 10, 16, 27].flatMap(a => [172,226,235,a]));
  tintWater(pixels);
  assert.deepEqual([...pixels.filter((_,i) => i % 4 === 3)], [0,0,128,255,255]);
  assert.deepEqual([...pixels.slice(-4)], [105,153,170,255]);
});

test("paper banks inherit local terrain across strips without changing distant land", () => {
  const banks = bankMask(256,256);
  const stream = new Uint8ClampedArray(256*4);
  stream.set([172,226,235,33],4);
  tintWater(stream,banks,31);
  for (const color of [[61,70,44,255],[156,143,114,255]]) {
    const terrain = new Uint8ClampedArray(256*4);
    for (let i=0; i<terrain.length; i+=4) terrain.set(color,i);
    const ground = bankColors(banks,terrain);
    const pixels = new Uint8ClampedArray(terrain.length).fill(255);
    pixels.set([40,45,31,255],4);
    softenBanks(pixels,ground);
    assert.deepEqual([...pixels.slice(0,4)],color);
    assert.deepEqual([...pixels.slice(4,8)],[40,45,31,255]);
    assert.deepEqual([...pixels.slice(-4)],[255,255,255,255]);
  }
});
