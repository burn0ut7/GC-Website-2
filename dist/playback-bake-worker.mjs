import { drawTopography, drawContourLabels, contourLabelLayout, contourStyle, prepareTopography } from "./playback-topography.mjs";

self.onmessage = ({ data: { bounds, terrain, water } }) => {
  try {
    const [left, bottom, right, top] = bounds;
    const width = right - left, height = top - bottom;
    const view = { x: (left + right) / 2, z: (bottom + top) / 2, scale: 1 };
    const features = prepareTopography({ ...terrain, features: terrain.features.filter(f => f.layer !== "buildings" && f.layer !== "walls") });
    const canvas = new OffscreenCanvas(1, 1);
    const ctx = canvas.getContext("2d");
    function bake(key, layer, maxPixels, interval = 10, kind = null) {
      const relevant = features.filter(f => f.layer === layer && (kind === null || f.kind === kind));
      if (!relevant.length) return;
      const scale = maxPixels / Math.max(width, height);
      canvas.width = Math.max(1, Math.round(width * scale));
      canvas.height = Math.max(1, Math.round(height * scale));
      ctx.setTransform(canvas.width / width, 0, 0, canvas.height / height, 0, 0);
      const style = contourStyle(view.scale);
      drawTopography(ctx, relevant, view, width, height, new Set([layer]), null, interval, style);
      if (interval === 5 && layer === "contours") {
        const labelScale = 1.6;
        const labels = contourLabelLayout(ctx, relevant, labelScale, interval);
        drawContourLabels(ctx, relevant, view, width, height, interval, style, labels);
      }
      const image = canvas.transferToImageBitmap();
      self.postMessage({ key, image }, [image]);
    }
    bake("roads", "roads", 4096);
    if (water) bake("waterGeometry", "water", 2048);
    for (const interval of [5, 10, 20]) bake("contours" + interval, "contours", interval === 5 ? 4096 : 2048, interval);
    ["powerHigh", "powerMedium", "powerLow"].forEach((key, kind) => bake(key, "powerlines", 2048, 10, kind));
    self.postMessage({ ready: true });
  } catch (error) {
    self.postMessage({ error: String(error) });
  }
};
