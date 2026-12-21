// The package's blue channel increases monotonically from deep to shallow.
// Keep the stored depth encoding intact so old and new packages match.
const stops = [
  [83, 20, 47, 72], [130, 37, 78, 107], [179, 57, 107, 134],
  [214, 81, 132, 154], [235, 105, 153, 170],
];
const colors = Array.from({length: 256}, (_, blue) => {
  const hi = stops.findIndex(stop => blue <= stop[0]);
  if (hi <= 0) return stops[hi < 0 ? stops.length - 1 : 0].slice(1);
  const a = stops[hi - 1], b = stops[hi];
  return a.slice(1).map((value, i) => Math.round(value + (b[i + 1] - value) * (blue - a[0]) / (b[0] - a[0])));
});

// Track water in small cells for the wider paper fringe in archived relief.
export function bankMask(width, height) {
  const columns = Math.ceil(width / 8), rows = Math.ceil(height / 8);
  return {width, height, columns, rows, cells: new Uint8Array(columns * rows)};
}

const coverage = Uint8ClampedArray.from({length: 256}, (_, a) => 255 * (1 - (1 - a / 255) ** 6));

export function tintWater(pixels, banks, y = 0) {
  for (let i = 0; i < pixels.length; i += 4) {
    const alpha = pixels[i + 3];
    if (!alpha) continue;
    if (banks && alpha >= 3) {
      const x = (i / 4) % banks.width, row = y + Math.floor(i / 4 / banks.width);
      banks.cells[(row >> 3) * banks.columns + (x >> 3)] = 1;
    }
    // Very low alpha loses color precision in a premultiplied canvas.
    const rgb = colors[alpha < 32 ? 235 : pixels[i + 2]];
    pixels[i] = rgb[0];
    pixels[i + 1] = rgb[1];
    pixels[i + 2] = rgb[2];
    // Give narrow channels coverage without painting any dry pixels.
    pixels[i + 3] = coverage[alpha];
  }
}

// Some relief exports blend white paper artwork into the land around water.
// Restrict correction to pale pixels close to the measured water mask.
export function softenBanks(pixels, banks, width, height, y = 0) {
  const {columns, rows, cells} = banks;
  for (let i = 0; i < pixels.length; i += 4) {
    const light = Math.min(pixels[i], pixels[i + 1], pixels[i + 2]);
    if (light <= 55) continue;
    const x = (i / 4 % width) * banks.width / width / 8;
    const z = (y + Math.floor(i / 4 / width)) * banks.height / height / 8;
    const col = Math.floor(x), row = Math.floor(z);
    // Feather across cell boundaries to avoid square edges in pale fields.
    let weight = 0;
    for (let r = Math.max(0, row - 2); weight < 1 && r <= Math.min(rows - 1, row + 2); r++) {
      for (let c = Math.max(0, col - 2); c <= Math.min(columns - 1, col + 2); c++) {
        if (!cells[r * columns + c]) continue;
        const distance = Math.hypot(x - c - 0.5, z - r - 0.5);
        weight = Math.max(weight, Math.min(1, 2.5 - distance));
      }
    }
    if (!weight) continue;
    // Remove the neutral component gradually so the outer bank retains
    // the surrounding field's original hue.
    const lift = (light - 55) * weight;
    const mix = Math.min(1, lift / 100);
    pixels[i] = (pixels[i] - lift) * (1 - mix) + 68 * mix;
    pixels[i + 1] = (pixels[i + 1] - lift) * (1 - mix) + 79 * mix;
    pixels[i + 2] = (pixels[i + 2] - lift) * (1 - mix) + 62 * mix;
  }
}

export async function prepareWaterLayer(image, signal, banks, relief = false) {
  const canvas = document.createElement("canvas");
  const w = canvas.width = image.naturalWidth, h = canvas.height = image.naturalHeight;
  const ctx = canvas.getContext("2d", {willReadFrequently: true});
  ctx.drawImage(image, 0, 0);
  // Work in strips once at load time. Keep the temporary mask and pixel
  // buffers small even on full-resolution terrain.
  const rows = Math.max(1, Math.floor(524288 / w));
  let start = performance.now();
  for (let y = 0; y < h; y += rows) {
    signal.throwIfAborted();
    const height = Math.min(rows, h - y);
    const part = ctx.getImageData(0, y, w, height);
    if (relief) softenBanks(part.data, banks, w, h, y);
    else tintWater(part.data, banks, y);
    ctx.putImageData(part, 0, y);
    if (performance.now() - start > 10) {
      await new Promise(resolve => setTimeout(resolve, 0));
      start = performance.now();
    }
  }
  return canvas;
}
