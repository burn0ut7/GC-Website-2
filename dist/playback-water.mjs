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

  const columns = Math.ceil(width / 16), rows = Math.ceil(height / 16);
  return {width, height, columns, rows, cells: new Uint8Array(columns * rows)};
}

// The exported mask is already smoothed. Keep the transition short and
// below the peak coverage of a one-sample creek.
const coverage = Uint8ClampedArray.from({length: 256}, (_, alpha) => {
  const t = Math.min(1, Math.max(0, (alpha - 5) / 10));
  return 255 * t * t * (3 - 2 * t);
});

export function tintWater(pixels, banks, y = 0) {
  for (let i = 0; i < pixels.length; i += 4) {
    const alpha = pixels[i + 3];
    if (!alpha) continue;
    if (banks && alpha >= 3) {
      const x = (i / 4) % banks.width, row = y + Math.floor(i / 4 / banks.width);
      banks.cells[(row >> 4) * banks.columns + (x >> 4)] = 1;
    }
    // Very low alpha loses color precision in a premultiplied canvas.
    const rgb = colors[alpha < 32 ? 235 : pixels[i + 2]];
    pixels[i] = rgb[0];
    pixels[i + 1] = rgb[1];
    pixels[i + 2] = rgb[2];
    pixels[i + 3] = coverage[alpha];
  }
}

// A small grid holds the surrounding ground color. Ignore cells containing
// water or bright paper, then interpolate the dry samples back across banks.
export function bankColors(banks, terrain) {
  const {columns, rows, cells} = banks;
  const colors = new Uint8ClampedArray(cells.length * 4);
  for (let row = 0; row < rows; row++) {
    for (let col = 0; col < columns; col++) {
      let red = 0, green = 0, blue = 0, count = 0, near = false;
      for (let r = Math.max(row - 3, 0); r <= Math.min(rows - 1, row + 3); r++) {
        for (let c = Math.max(col - 3, 0); c <= Math.min(columns - 1, col + 3); c++) {
          const index = r * columns + c;
          if (cells[index]) {
            if (Math.abs(col - c) <= 2 && Math.abs(row - r) <= 2) near = true;
            continue;
          }
          const i = index * 4;
          if (Math.min(terrain[i], terrain[i+1], terrain[i+2]) > 155) continue;
          red += terrain[i];
          green += terrain[i+1];
          blue += terrain[i+2];
          count++;
        }
      }
      if (!near) continue;
      const i = (row * columns + col) * 4;
      colors[i] = count ? red / count : 68;
      colors[i+1] = count ? green / count : 79;
      colors[i+2] = count ? blue / count : 62;
      colors[i+3] = 255;
    }
  }
  return colors;
}

export function softenBanks(pixels, ground) {
  for (let i = 0; i < pixels.length; i += 4) {
    if (!ground[i+3]) continue;
    const light = Math.min(pixels[i],pixels[i+1],pixels[i+2]);
    const local = Math.min(ground[i],ground[i+1],ground[i+2]);
    const lift = light - local;
    if (lift <= 0) continue;
    const weight = ground[i+3] / 255;
    const mix = Math.min(1, lift / 65);
    for (let channel = 0; channel < 3; channel++)
      pixels[i + channel] += weight * ((ground[i+channel] - pixels[i + channel]) * mix - lift * (1 - mix));
  }
}

export async function prepareWaterLayer(image, signal, banks, relief = false) {
  const canvas = document.createElement("canvas");
  const factor = !relief && Math.max(image.naturalWidth, image.naturalHeight) <= 2048 ? 2 : 1;
  const w = canvas.width = image.naturalWidth * factor, h = canvas.height = image.naturalHeight * factor;
  if (!relief && banks && factor === 2) Object.assign(banks, bankMask(w, h));
  const ctx = canvas.getContext("2d", {willReadFrequently: true});
  ctx.drawImage(image, 0, 0, w, h);
  let sample, strip;
  if (relief) {
    sample = document.createElement("canvas");
    sample.width = banks.columns;
    sample.height = banks.rows;
    const terrain = sample.getContext("2d");
    terrain.imageSmoothingQuality = "high";
    terrain.drawImage(image, 0, 0, sample.width, sample.height);
    const grid = terrain.getImageData(0, 0, sample.width, sample.height);
    grid.data.set(bankColors(banks, grid.data));
    terrain.putImageData(grid, 0, 0);
  }
  // Work in strips once at load time. Keep the temporary mask and pixel
  // buffers small even on full-resolution terrain.
  const rows = Math.max(1, Math.floor(524288 / w));
  if (relief) {
    const scratch = document.createElement("canvas");
    scratch.width = w;
    scratch.height = rows;
    strip = scratch.getContext("2d", {willReadFrequently:true});
    strip.globalCompositeOperation = "copy";
  }
  let start = performance.now();
  for (let y = 0; y < h; y += rows) {
    signal.throwIfAborted();
    const height = Math.min(rows, h - y);
    const part = ctx.getImageData(0, y, w, height);
    if (relief) {
      strip.drawImage(sample, 0, -y, w, h);
      softenBanks(part.data, strip.getImageData(0, 0, w, height).data);
    }
    else tintWater(part.data, banks, y);
    ctx.putImageData(part, 0, y);
    if (performance.now() - start > 10) {
      await new Promise(resolve => setTimeout(resolve, 0));
      start = performance.now();
    }
  }
  return canvas;
}
