import {contourIntervalForScale, drawTopography} from "./playback-topography.mjs";

const roadLayer = new Set(["roads"]);
const structureLayers = new Set(["buildings", "walls"]);

export function drawTerrainFrame(ctx, bounds, images, options, view, width, height, roads, buildings, geometry) {
  ctx.fillStyle = "#192017";
  if (geometry?.separateGround && ctx.clearRect) ctx.clearRect(0, 0, width, height);
  else ctx.fillRect(0, 0, width, height);
  if (!bounds) return;

  const [left, bottom, right, top] = bounds;
  const {x, z, scale} = view;
  const sx = width / 2 + (left - x) * scale;
  const sy = height / 2 - (top - z) * scale;
  const sw = (right - left) * scale, sh = (top - bottom) * scale;
  const x0 = Math.max(0, sx), y0 = Math.max(0, sy);
  const x1 = Math.min(width, sx + sw), y1 = Math.min(height, sy + sh);
  if (x1 <= x0 || y1 <= y0) return;

  const raster = (image, opacity = 1) => {
    if (!image || image.complete === false || !(image.naturalWidth ?? image.width) || opacity <= 0) return;
    const iw = image.naturalWidth ?? image.width, ih = image.naturalHeight ?? image.height;
    ctx.globalAlpha = opacity;
    ctx.drawImage(image, (x0 - sx) / sw * iw, (y0 - sy) / sh * ih,
      (x1 - x0) / sw * iw, (y1 - y0) / sh * ih, x0, y0, x1 - x0, y1 - y0);
    ctx.globalAlpha = 1;
  };
  if (!geometry?.separateGround) {
    if (images.groundComposite) raster(images.groundComposite);
    else drawGroundLayers(raster, images, options);
  }
  if (options.terrainContours) {
    if (geometry?.contours) geometry.contours();
    else {
      const selected = images["contours" + contourIntervalForScale(scale)];
      const contour = selected ?? images.contours10 ?? images.contours20 ?? images.contours5;
      raster(contour, contour?.naturalWidth ? .55 : 1);
    }
  }
  if (options.terrainPower) {
    if (geometry?.powerLines) geometry.powerLines();
    else {
      if (scale >= 0.0625) raster(images.powerHigh);
      if (scale >= 0.125) raster(images.powerMedium);
      if (scale >= 0.25) raster(images.powerLow);
    }
  }
  // Keep water, scenery, and utilities beneath the road surface.
  const dx = width / (2 * scale), dz = height / (2 * scale);
  const visible = [x - dx, z - dz, x + dx, z + dz];
  if (options.terrainRoads && !geometry?.roads) {
    if (scale >= 1.5 && roads) drawTopography(ctx, roads(visible), view, width, height, roadLayer);
    else raster(images.roads);
  }
  if (options.terrainBuildings && buildings)
    drawTopography(ctx, buildings(visible), view, width, height, structureLayers);
  geometry?.structures?.();
}

export function drawGroundLayers(raster, images, options) {
  const relief = options.terrainRelief && images.ocean && images.relief;
  raster(relief || images.base, relief ? 1 : 0.7);
  raster((options.terrainWater && images.inlandWater) || images.ocean);
  if (options.terrainWater && !images.inlandWater) raster(images.waterGeometry);
  const opacity = options.sceneryOpacity / 100;
  if (options.terrainTrees) raster(images.trees, opacity);
  if (options.terrainBushes) raster(images.bushes, opacity);
  if (options.terrainRocks) raster(images.rocks, opacity);
}
