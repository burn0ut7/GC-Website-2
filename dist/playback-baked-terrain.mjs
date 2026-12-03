import { contourIntervalForScale, drawTopography, prepareTopography } from "./playback-topography.mjs";
import { terrainIndex } from "./playback-terrain-index.mjs";

const roadLayer = new Set(["roads"]);
const structureLayers = new Set(["buildings", "walls"]);

export class BakedTerrain {
  constructor(overlay, changed, failed) {
    this.changed = changed;
    this.failed = failed;
    this.canvas = document.createElement("canvas");
    this.canvas.className = "terrain-canvas baked-terrain-canvas";
    this.canvas.setAttribute("aria-hidden", "true");
    this.ctx = this.canvas.getContext("2d", { alpha: false });
    overlay.before(this.canvas);
    this.images = {};
  }

  clear() {
    this.worker?.terminate();
    this.worker = null;
    for (const image of Object.values(this.images)) image.close();
    this.images = {};
    this.contour = null;
    this.paintKey = null;
    this.roadLoad?.abort();
    this.roadLoad = null;
    this.roadIndex = undefined;
  }

  dispose() {
    this.clear();
    this.canvas.remove();
  }

  update(scene) {
    if (this.scene?.mapConfig !== scene.mapConfig || this.scene?.terrainData !== scene.terrainData) {
      this.clear();
      if (scene.mapConfig?.bounds && scene.terrainData && !scene.mapConfig.natural?.roads) {
        try {
          const worker = new Worker(new URL("./playback-bake-worker.mjs", import.meta.url), { type: "module" });
          this.worker = worker;
          worker.onmessage = ({ data }) => {
            if (this.worker !== worker) {
              data.image?.close();
              return;
            }
            if (data.error) {
              this.failed(data.error);
              return;
            }
            if (data.image) this.images[data.key] = data.image;
            else {
              this.worker = null;
              worker.terminate();
            }
            this.paintKey = null;
            this.changed();
          };
          worker.onerror = (event) => {
            if (this.worker === worker) this.failed(event.message);
          };
          worker.postMessage({ bounds: scene.mapConfig.bounds, terrain: scene.terrainData,
            water: !scene.mapConfig.natural?.inlandWater });
        } catch (error) {
          this.failed(error);
        }
      }
    }
    if (this.scene?.topography !== scene.topography) {
      this.buildings = scene.topography ? terrainIndex(scene.topography) : null;
      this.paintKey = null;
    }
    this.scene = scene;
  }

  contourImage(key) {
    const image = this.scene.naturalImages[key] ?? this.images[key];
    const url = this.scene.mapConfig?.natural?.[key];
    if (image || !url) return image;
    if (this.contour?.url !== url) {
      const contour = { url, image: new Image(), pending: true };
      this.contour = contour;
      const settled = () => {
        if (this.contour !== contour) return;
        contour.pending = false;
        this.paintKey = null;
        this.changed();
      };
      contour.image.onload = contour.image.onerror = settled;
      contour.image.src = url;
    }
    return this.contour.image;
  }

  detailRoads() {
    if (this.roadIndex !== undefined) return this.roadIndex;
    this.roadIndex = null;
    const {mapConfig, terrainData} = this.scene;
    const roads = terrainData?.features.filter(feature => feature.layer === "roads");
    if (roads?.length) {
      this.roadIndex = terrainIndex(prepareTopography({version: 1, features: roads}));
      return this.roadIndex;
    }
    // Supply roads for an already-installed Zarichne export if its terrain was split from the overview.
    const url = mapConfig.roadDetail ?? (mapConfig.provenance?.sourceFingerprint ===
      "30446a4fc6ad5bbe2feaf3936f8e4b1d9c7ab77f1716cb4533d3ffb8e8ee2aa9" ? "/maps/zarichne-close-roads.json" : null);
    if (!url) return null;
    const request = new AbortController();
    this.roadLoad = request;
    fetch(url, {signal: AbortSignal.any([request.signal, AbortSignal.timeout(15000)])}).then(response => {
      if (!response.ok) throw new Error("Road detail unavailable");
      return response.json();
    }).then(data => {
      if (this.roadLoad !== request) return;
      if (!Array.isArray(data.bounds) || data.bounds.length !== 4 ||
          !mapConfig.bounds.every((value, i) => data.bounds[i] === value)) throw new Error("Road detail bounds mismatch");
      this.roadIndex = terrainIndex(prepareTopography(data).filter(feature => feature.layer === "roads"));
      this.paintKey = null;
    }).catch(() => {}).finally(() => {
      if (this.roadLoad !== request) return;
      this.roadLoad = null;
      this.changed();
    });
    return null;
  }

  paint(view, width, height, dpr, zooming = false, exact = false) {
    if (!this.scene || width <= 0 || height <= 0) return;
    const {mapConfig, mapImage, naturalImages, options} = this.scene;
    const useRoadDetail = Boolean(mapConfig?.bounds && options.terrainRoads && view.scale >= 1.5);
    const roads = useRoadDetail ? this.detailRoads() : null;
    this.roadPending = useRoadDetail && Boolean(this.roadLoad);
    const key = JSON.stringify([width, height, dpr, exact, options, Object.keys(naturalImages)]);
    const camera = this.camera;
    if (key === this.paintKey && this.mapImage === mapImage) {
      const scale = view.scale / camera.scale;
      const x = (camera.x - view.x) * view.scale + (width - camera.width * scale) / 2;
      const y = (view.z - camera.z) * view.scale + (height - camera.height * scale) / 2;
      // Overscan lets the browser move one canvas without rerasterizing terrain.
      // A settled zoom repaints at its exact scale for sharp contours and buildings.
      if ((scale === 1 || (zooming && scale <= 1.6)) && x <= 0 && y <= 0 &&
          x + camera.width * scale >= width && y + camera.height * scale >= height) {
        this.position(x, y, scale);
        return;
      }
    }
    const paintWidth = exact ? width : Math.ceil(width * 1.5);
    const paintHeight = exact ? height : Math.ceil(height * 1.5);
    const pixelRatio = exact ? dpr : Math.min(dpr, 4096 / Math.max(paintWidth, paintHeight),
      Math.sqrt(8_000_000 / (paintWidth * paintHeight)));
    this.rasterize(view, paintWidth, paintHeight, pixelRatio, roads);
    this.camera = {x: view.x, z: view.z, scale: view.scale, width: paintWidth, height: paintHeight};
    const style = this.canvas.style;
    style.width = `${paintWidth}px`;
    style.height = `${paintHeight}px`;
    this.position((width - paintWidth) / 2, (height - paintHeight) / 2, 1);
    this.paintKey = key;
    this.mapImage = mapImage;
  }

  position(x, y, scale) {
    const transform = `translate3d(${x}px, ${y}px, 0) scale(${scale})`;
    if (this.canvas.style.transform !== transform) this.canvas.style.transform = transform;
  }

  rasterize(view, width, height, dpr, roads) {
    const { mapConfig, mapImage, naturalImages, options } = this.scene;
    const { ctx, canvas } = this;
    const w = Math.round(width * dpr), h = Math.round(height * dpr);
    if (canvas.width !== w) canvas.width = w;
    if (canvas.height !== h) canvas.height = h;
    ctx.setTransform(w / width, 0, 0, h / height, 0, 0);
    ctx.fillStyle = "#192017";
    ctx.fillRect(0, 0, width, height);

    if (mapConfig?.bounds) {
      const [left, bottom, right, top] = mapConfig.bounds;
      const { x, z, scale } = view;
      const sx = width / 2 + (left - x) * scale;
      const sy = height / 2 - (top - z) * scale;
      const sw = (right - left) * scale, sh = (top - bottom) * scale;
      const raster = (image, opacity = 1) => {
        if (!image || image.complete === false || !(image.naturalWidth ?? image.width) || opacity <= 0) return;
        const x0 = Math.max(0, sx), y0 = Math.max(0, sy);
        const x1 = Math.min(width, sx + sw), y1 = Math.min(height, sy + sh);
        if (x1 <= x0 || y1 <= y0) return;
        const iw = image.naturalWidth ?? image.width, ih = image.naturalHeight ?? image.height;
        ctx.globalAlpha = opacity;
        ctx.drawImage(image, (x0 - sx) / sw * iw, (y0 - sy) / sh * ih,
          (x1 - x0) / sw * iw, (y1 - y0) / sh * ih, x0, y0, x1 - x0, y1 - y0);
        ctx.globalAlpha = 1;
      };
      const layer = (name) => naturalImages[name] ?? this.images[name];
      const relief = options.terrainRelief && naturalImages.ocean && naturalImages.relief;
      raster(relief || mapImage, relief ? 1 : 0.7);
      if (options.terrainContours) {
        const t = Math.max(0, Math.min(1, (scale - 0.45) / 1.15));
        const opacity = relief ? 0.68 * t * t * (3 - 2 * t) : 1;
        if (opacity > 0) raster(this.contourImage("contours" + contourIntervalForScale(scale)), opacity);
      }
      raster((options.terrainWater && naturalImages.inlandWater) || naturalImages.ocean);
      if (options.terrainWater && !naturalImages.inlandWater) raster(layer("waterGeometry"));
      const dx = width / (2 * scale), dz = height / (2 * scale);
      const bounds = [x - dx, z - dz, x + dx, z + dz];
      if (roads) drawTopography(ctx, roads(bounds), view, width, height, roadLayer);
      else if (options.terrainRoads) raster(layer("roads"));
      if (options.terrainBuildings && this.buildings) {
        drawTopography(ctx, this.buildings(bounds), view, width, height, structureLayers);
      }
      const opacity = options.sceneryOpacity / 100;
      if (options.terrainTrees) raster(layer("trees"), opacity);
      if (options.terrainBushes) raster(layer("bushes"), opacity);
      if (options.terrainRocks) raster(layer("rocks"), opacity);
      if (options.terrainPower) {
        if (scale >= 0.0625) raster(layer("powerHigh"));
        if (scale >= 0.125) raster(layer("powerMedium"));
        if (scale >= 0.25) raster(layer("powerLow"));
      }
    }
  }
}
