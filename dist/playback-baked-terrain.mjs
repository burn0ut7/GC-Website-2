import { contourLabelLayout, drawContourLabels, contourIntervalForScale, contourStyle, drawTopography, prepareTopography } from "./playback-topography.mjs";
import { terrainIndex } from "./playback-terrain-index.mjs";
import { drawGroundLayers, drawTerrainFrame } from "./playback-terrain-frame.mjs";
import { ResidentTerrain } from "./playback-terrain-resident.mjs";

const contourLayers = new Set(["contours"]);
const overviewPixels = 3072;

// Simplify a short contour section only within a known world-space tolerance.
function appendContour(points, first, last, toleranceSquared, result) {
  const x = points[first], z = points[first + 1];
  const dx = points[last] - x, dz = points[last + 1] - z;
  const lengthSquared = dx * dx + dz * dz;
  let split = first, worst = toleranceSquared;
  for (let i = first + 2; i < last; i += 2) {
    const px = points[i] - x, pz = points[i + 1] - z;
    const t = lengthSquared ? Math.max(0, Math.min(1, (px * dx + pz * dz) / lengthSquared)) : 0;
    const error = (px - t * dx) ** 2 + (pz - t * dz) ** 2;
    if (error > worst) { worst = error; split = i; }
  }
  if (split === first) {
    result.push(points[last], points[last + 1]);
    return;
  }
  appendContour(points, first, split, toleranceSquared, result);
  appendContour(points, split, last, toleranceSquared, result);
}

function frameSize(width, height, dpr, exact) {
  if (exact) return {width, height, dpr};
  // Reduce overscan on large displays before reducing detail inside the viewport.
  const fit = Math.min(6144 / Math.max(width, height), Math.sqrt(12_000_000 / (width * height)));
  const padding = Math.max(1.2, Math.min(1.5, fit / dpr));
  return {width: Math.ceil(width * padding), height: Math.ceil(height * padding), dpr: Math.min(dpr, fit / padding)};
}

export class BakedTerrain {
  constructor(overlay, changed, failed, preferGpu = false) {
    this.overlay = overlay;
    this.changed = changed;
    this.failed = failed;
    this.canvas = this.surface();
    this.epoch = this.assetRevision = 0;
    this.uploads = new Map();
    this.pendingUploads = new Set();
    this.images = {};
    if (preferGpu) {
      const ground = document.createElement("canvas");
      ground.className = "terrain-canvas";
      ground.setAttribute("aria-hidden", "true");
      this.groundContext = ground.getContext("2d", {alpha: false});
      overlay.before(ground);
      try {
        this.gpu = new ResidentTerrain(this.canvas, changed, error => this.leaveGpu(error));
        this.canvas.className = "terrain-canvas";
      } catch (error) {
        console.warn("Playback WebGL renderer unavailable", error);
        this.canvas = this.surface();
      }
    }
    if (!this.gpu) {
      if (preferGpu) this.ctx = this.canvas.getContext("2d");
      else this.startFrameRenderer();
    }
    overlay.before(this.canvas);
  }

  startFrameRenderer() {
    if (typeof OffscreenCanvas === "function" && typeof createImageBitmap === "function") {
      try {
        const worker = new Worker(new URL("./playback-terrain-frame-worker.mjs", import.meta.url), {type: "module"});
        this.bitmapContext = this.canvas.getContext("bitmaprenderer");
        if (this.bitmapContext) {
          this.frameWorker = worker;
          worker.onmessage = ({data}) => this.receiveFrame(data);
          worker.onerror = () => this.useMainThread();
          this.preview = document.createElement("img");
          this.preview.className = "terrain-preview";
          this.preview.alt = "";
          this.preview.hidden = true;
          if (this.canvas.parentElement) this.canvas.before(this.preview);
          else this.overlay.before(this.preview);
        } else worker.terminate();
      } catch { this.useMainThread(); }
    }
    if (!this.frameWorker) this.ctx = this.canvas.getContext("2d", {alpha: false});
  }

  leaveGpu(error) {
    if (!this.gpu) return;
    console.warn("Playback switched to the Canvas 2D terrain renderer", error);
    this.gpu.dispose();
    this.gpu = null;
    const old = this.canvas;
    this.canvas = this.surface();
    old.replaceWith(this.canvas);
    this.ctx = this.canvas.getContext("2d");
    const scene = this.scene;
    this.scene = null;
    if (scene) this.update(scene);
    this.changed();
  }

  surface() {
    const canvas = document.createElement("canvas");
    canvas.className = "terrain-canvas baked-terrain-canvas";
    canvas.setAttribute("aria-hidden", "true");
    return canvas;
  }

  useMainThread() {
    if (!this.frameWorker) return;
    this.frameWorker.terminate();
    this.frameWorker = null;
    this.preview?.remove();
    const canvas = this.surface();
    this.canvas.replaceWith(canvas);
    this.canvas = canvas;
    this.ctx = canvas.getContext("2d", {alpha: false});
    this.paintKey = null;
    this.framePending = false;
    this.buildings = this.scene?.topography ? terrainIndex(this.scene.topography) : null;
    if (this.scene?.terrainData) this.prepareContours(this.scene.terrainData.features, this.scene.mapConfig.bounds);
    this.roadIndex = this.roadFeatures ? terrainIndex(prepareTopography({version: 1, features: this.roadFeatures})) : undefined;
    this.changed();
  }

  clear(keepFrame = false) {
    this.canvas.style.visibility = "";
    this.fittedCache = null;
    this.fittedPainted = false;
    this.groundCamera = null;
    this.overview = this.ground = this.contours = this.overviewContours = this.contourLabels = null;
    if (this.gpu) this.gpu.overviewImage = null;
    this.worker?.terminate();
    this.worker = null;
    for (const image of Object.values(this.images)) image.close();
    this.images = {};
    this.paintKey = null;
    this.roadLoad?.abort();
    this.roadLoad = null;
    this.roadIndex = undefined;
    this.roadFeatures = null;
    this.extraGeometry = null;
    if (!keepFrame) {
      this.epoch++;
      this.uploads.clear();
      this.pendingUploads.clear();
      this.camera = null;
      this.canvas.hidden = Boolean(this.frameWorker);
      this.frameWorker?.postMessage({type: "reset"});
      this.gpu?.reset();
    }
  }

  dispose() {
    this.clear();
    this.frameWorker?.terminate();
    this.frameWorker = null;
    this.preview?.remove();
    this.gpu?.dispose();
    this.groundContext?.canvas.remove();
    this.canvas.remove();
  }

  update(scene) {
    if (this.mapSource !== scene.mapImage || this.naturalSources !== scene.naturalImages) {
      this.mapSource = scene.mapImage;
      this.naturalSources = scene.naturalImages;
      this.assetRevision++;
      this.paintKey = null;
    }
    if (this.scene?.mapConfig !== scene.mapConfig || this.scene?.terrainData !== scene.terrainData) {
      this.clear(Boolean((this.frameWorker || this.gpu) && this.scene?.mapConfig === scene.mapConfig));
      if (scene.terrainData && this.frameWorker) {
        const features = scene.terrainData.features.filter(f => f.layer === "roads" || f.layer === "buildings" || f.layer === "walls");
        this.frameWorker.postMessage({type: "geometry", features});
      }
      if (this.ctx && scene.terrainData) this.prepareContours(scene.terrainData.features, scene.mapConfig?.bounds);
      const residentGeometry = this.gpu && scene.mapConfig?.natural?.inlandWater &&
        scene.terrainData?.features.some(feature => feature.layer === "roads");
      if (scene.mapConfig?.bounds && scene.terrainData && !scene.mapConfig.natural?.roads && !residentGeometry) {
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
          // Only the explicit worker comparison needs baked lines when source paths exist.
          const features = scene.terrainData.features.filter(f => f.layer !== "buildings" && f.layer !== "walls" &&
            (f.layer !== "contours" || this.frameWorker));
          worker.postMessage({ bounds: scene.mapConfig.bounds, terrain: {version: 1, features},
            water: !scene.mapConfig.natural?.inlandWater });
        } catch (error) {
          this.failed(error);
        }
      }
    }
    if (this.scene?.topography !== scene.topography) {
      this.buildings = !this.frameWorker && !this.gpu && scene.topography ? terrainIndex(scene.topography) : null;
      this.paintKey = null;
    }
    this.scene = scene;
  }

  prepareContours(features, bounds) {
    if (!bounds) return;
    const span = Math.max(bounds[2] - bounds[0], bounds[3] - bounds[1]);
    const toleranceSquared = (.3 * span / overviewPixels) ** 2;
    const detail = [], overview = [];
    for (const {layer, kind, points} of features) {
      if (layer !== "contours" || !kind) continue;
      const simplified = points.slice(0, 2);
      for (let start = 0; start < points.length - 2; start += 256) {
        const end = Math.min(start + 256, points.length - 2);
        detail.push({layer, kind, points: points.slice(start, end + 2)});
        appendContour(points, start, end, toleranceSquared, simplified);
      }
      overview.push({layer, kind, points: simplified});
    }
    if (detail.length) {
      this.contourLabels = contourLabelLayout(this.ctx, features, 1.6, 5);
      this.contours = terrainIndex(prepareTopography({version: 1, features: detail}));
      this.overviewContours = terrainIndex(prepareTopography({version: 1, features: overview}));
    }
  }

  drawContours(ctx, view, width, height, query = this.contours) {
    const dx = (width / 2 + 2) / view.scale, dz = (height / 2 + 2) / view.scale;
    const bounds = [view.x - dx, view.z - dz, view.x + dx, view.z + dz];
    const textured = Boolean(this.scene.options.terrainRelief && this.scene.naturalImages.relief);
    if (this.gpu) {
      this.gpu.drawContours(this.gpu.contourQuery(bounds), view, width, height, textured);
    } else {
      drawTopography(ctx, query(bounds), view, width, height, contourLayers, null,
        contourIntervalForScale(view.scale), contourStyle(view.scale, textured));
    }
  }

  paintLabels(ctx, view, width, height) {
    if (this.gpu) this.gpu.paintLabels(ctx, view, width, height);
    else if (this.contourLabels && this.scene?.options.terrainContours && contourIntervalForScale(view.scale) === 5) {
      const textured = Boolean(this.scene.options.terrainRelief && this.scene.naturalImages.relief);
      drawContourLabels(ctx, [], view, width, height, 5, contourStyle(view.scale, textured), this.contourLabels);
    }
  }

  detailRoads() {
    if (this.roadIndex !== undefined) return this.roadIndex;
    this.roadIndex = null;
    const {mapConfig, terrainData} = this.scene;
    const roads = terrainData?.features.filter(feature => feature.layer === "roads");
    const hasContours = terrainData?.features.some(feature => feature.layer === "contours");
    const needsSupplement = !hasContours || (this.gpu && !terrainData.features.some(feature => feature.layer === "powerlines"));
    if (roads?.length) {
      this.roadFeatures = roads;
      this.roadIndex = this.frameWorker || this.gpu ? null : terrainIndex(prepareTopography({version: 1, features: roads}));
      if (!needsSupplement || this.frameWorker) return this.roadIndex;
    }
    // Supply roads for an already-installed Zarichne export if its terrain was split from the overview.
    const url = mapConfig.roadDetail ?? (mapConfig.provenance?.sourceFingerprint ===
      "30446a4fc6ad5bbe2feaf3936f8e4b1d9c7ab77f1716cb4533d3ffb8e8ee2aa9" ? "/maps/zarichne-close-roads.json" : null);
    if (!url) return this.roadIndex;
    const request = new AbortController();
    this.roadLoad = request;
    fetch(url, {signal: AbortSignal.any([request.signal, AbortSignal.timeout(15000)])}).then(response => {
      if (!response.ok) throw new Error("Road detail unavailable");
      return response.json();
    }).then(data => {
      if (this.roadLoad !== request) return;
      if (!Array.isArray(data.bounds) || data.bounds.length !== 4 ||
          !mapConfig.bounds.every((value, i) => data.bounds[i] === value)) throw new Error("Road detail bounds mismatch");
      if (data.version !== 1 || !Array.isArray(data.features) || data.features.length > 200000)
        throw new Error("Invalid terrain geometry");
      this.roadFeatures ??= data.features.filter(feature => feature.layer === "roads");
      if (this.gpu) this.extraGeometry = data.features.filter(feature => ["roads", "contours", "powerlines"].includes(feature.layer));
      else if (this.frameWorker) this.frameWorker.postMessage({type: "roads", features: this.roadFeatures});
      else {
        this.roadIndex = terrainIndex(prepareTopography({...data, features: this.roadFeatures}));
        if (!this.contours) this.prepareContours(data.features, mapConfig.bounds);
      }
      this.assetRevision++;
      this.paintKey = null;
    }).catch(() => {}).finally(() => {
      if (this.roadLoad !== request) return;
      this.roadLoad = null;
      this.changed();
    });
    return this.roadIndex;
  }

  paint(view, width, height, dpr, zooming = false, exact = false) {
    if (!this.scene || width <= 0 || height <= 0) return;
    const {mapConfig, mapImage, naturalImages, options} = this.scene;
    if (this.groundContext) this.paintGround(view, width, height, dpr, this.frameImages(), exact);
    if (this.gpu) {
      try {
        if (mapConfig?.bounds && (this.scene.terrainData || !mapConfig.details)) this.detailRoads();
        if (!this.roadLoad) this.gpu.setGeometry(this.scene.terrainData ?? null, this.extraGeometry);
        const images = this.frameImages();
        if (!this.paintOverview(view, width, height, dpr, exact, null))
          this.gpu.paint(mapConfig?.bounds, images, options, view, width, height, dpr, exact);
        this.framePending = exact && Boolean(this.gpu.worker || this.roadLoad);
      } catch (error) { this.leaveGpu(error); this.framePending = exact; }
      return;
    }
    const useRoadDetail = Boolean(mapConfig?.bounds && options.terrainRoads && view.scale >= 1.5);
    // Prepare road footprints before zooming into them.
    const roads = mapConfig?.bounds && (this.scene.terrainData || !mapConfig.details) ? this.detailRoads() : null;
    this.roadPending = useRoadDetail && Boolean(this.roadLoad);
    if (this.frameWorker) {
      this.paintAsync(view, width, height, dpr, zooming, exact);
      return;
    }
    const key = JSON.stringify([view.x, view.z, view.scale, width, height, dpr, exact, this.scene.assetsReady, options, Object.keys(naturalImages)]);
    if (key === this.paintKey && this.mapImage === mapImage) return;
    if (!this.paintOverview(view, width, height, dpr, exact, roads))
      this.rasterize(view, width, height, dpr, roads);
    this.paintKey = key;
    this.mapImage = mapImage;
  }

  // Very small footprints can disappear when the overview is downsampled.
  // Keep their positions and give each a two-CSS-pixel map symbol.
  markSmallBuildings(ctx, bounds, scale, ratio) {
    const [left, , , top] = bounds;
    for (const feature of this.scene.topography ?? []) {
      if (feature.layer !== "buildings") continue;
      const [x, z, r, t] = feature.bounds;
      if (Math.max(r - x, t - z) * scale >= 2) continue;
      const cx = ((x + r) / 2 - left) * scale * ratio;
      const cy = (top - (z + t) / 2) * scale * ratio;
      ctx.fillStyle = "#313131";
      ctx.fillRect(cx - ratio, cy - ratio, 2 * ratio, 2 * ratio);
      ctx.fillStyle = "#a4a4a4";
      ctx.fillRect(cx - .6 * ratio, cy - .6 * ratio, 1.2 * ratio, 1.2 * ratio);
    }
  }

  paintFittedMap(bounds, fit, density, images, view, width, height, dpr) {
    const {options, topography, terrainData} = this.scene;
    const key = JSON.stringify([fit, density, options, this.assetRevision]);
    let cache = this.fittedCache;
    if (!cache || cache.key !== key || cache.data !== terrainData || cache.structures !== topography) {
      cache = this.fittedCache = {key, data: terrainData, structures: topography,
        layer: this.buildFittedLayer(bounds, fit, density, images)};
      if (this.fittedPainted) {
        this.groundCamera = null;
        this.paintGround(view, width, height, dpr, images, false);
      }
    }
    if (!this.fittedPainted) {
      const ground = this.groundContext;
      ground.drawImage(cache.layer, 0, 0, ground.canvas.width, ground.canvas.height);
      this.fittedPainted = true;
      this.canvas.style.visibility = "hidden";
      if (this.gpu) this.gpu.labelStyle = null;
    }
  }

  buildFittedLayer(bounds, fit, density, images) {
    const {options, terrainData, topography} = this.scene;
    const [left, bottom, right, top] = bounds;
    const layer = document.createElement("canvas");
    layer.width = Math.max(1, Math.round((right - left) * density));
    layer.height = Math.max(1, Math.round((top - bottom) * density));
    const ctx = layer.getContext("2d");
    const w = (right - left) * fit, h = (top - bottom) * fit;
    ctx.scale(layer.width / w, layer.height / h);
    const center = {x: (left + right) / 2, z: (bottom + top) / 2, scale: fit};
    const raw = terrainData?.features ?? [];
    const interval = contourIntervalForScale(fit);
    const drawPaths = (source, name) => {
      const paths = prepareTopography({version: 1, features: source});
      drawTopography(ctx, paths, center, w, h, new Set([name]), null, interval,
        contourStyle(fit, Boolean(options.terrainRelief && images.relief)));
    };
    const features = name => {
      const native = raw.filter(f => f.layer === name);
      return native.length ? native : (this.extraGeometry ?? []).filter(f => f.layer === name);
    };
    const contours = options.terrainContours ? features("contours").filter(f => f.kind && f.kind % interval === 0) : [];
    const power = options.terrainPower ? features("powerlines") : [];
    const roads = options.terrainRoads && this.roadFeatures?.length ? this.roadFeatures : null;
    drawTerrainFrame(ctx, bounds, images, options, center, w, h, null, null, {
      separateGround: true, roads: Boolean(roads),
      contours: contours.length ? () => drawPaths(contours, "contours") :
        this.contours ? () => this.drawContours(ctx, center, w, h, this.overviewContours) : null,
      powerLines: power.length ? () => drawPaths(power, "powerlines") : null,
      structures: () => {
        if (roads) drawPaths(roads, "roads");
        if (options.terrainBuildings && topography) {
          drawTopography(ctx, topography, center, w, h, new Set(["walls", "buildings"]));
          this.markSmallBuildings(ctx, bounds, fit, 1);
        }
      }
    });
    return layer;
  }

  // At whole-map scales, keep contours and building symbols in the same cached
  // image. Closer views select and draw contours at the current scale.
  paintOverview(view, width, height, dpr, exact, roads) {
    const {mapConfig, mapImage, options, assetsReady} = this.scene;
    const bounds = mapConfig?.bounds;
    if (this.gpu?.compositor.lost) throw new Error("GPU terrain context lost");
    const leaveFittedMap = () => {
      if (!this.fittedPainted && this.canvas.style.visibility !== "hidden") return;
      this.fittedPainted = false;
      this.canvas.style.visibility = "";
      this.groundCamera = null;
      this.paintGround(view, width, height, dpr, this.frameImages(), exact);
      if (this.gpu) this.gpu.key = null;
      if (this.overview) this.overview.cameraKey = null;
    };
    if (!bounds) { leaveFittedMap(); return false; }
    const [left, bottom, right, top] = bounds;
    const maxDensity = overviewPixels / Math.max(right - left, top - bottom);
    const margin = Math.min(24, Math.min(width, height) * .05);
    const fit = Math.min((width - 2 * margin) / (right - left), (height - 2 * margin) / (top - bottom));
    const fitted = view.scale <= fit * 1.35 &&
      contourIntervalForScale(view.scale) === contourIntervalForScale(fit);
    const density = fitted ? Math.min(maxDensity, fit * 1.35 * dpr) : maxDensity;
    if (!assetsReady || exact || !mapImage || this.worker || this.roadLoad ||
        this.gpu?.worker || (!fitted && view.scale * dpr > density)) {
      leaveFittedMap();
      if (this.overview) this.overview.cameraKey = null;
      return false;
    }
    const images = this.detailImages();
    if (fitted && this.groundCamera === "world") {
      this.paintFittedMap(bounds, fit, density, images, view, width, height, dpr);
      return true;
    }
    leaveFittedMap();
    const geometry = this.gpu?.query ?? this.buildings;
    const liveContours = Boolean(this.gpu ? this.gpu.hasContours : this.contours);
    const overviewOptions = {...options, terrainContours: fitted && options.terrainContours};
    const settings = JSON.stringify([overviewOptions, fitted ? fit : null, density]);
    let cache = this.overview;
    if (!cache || cache.settings !== settings || cache.geometry !== geometry ||
        cache.revision !== this.assetRevision || cache.topography !== this.scene.topography) {
      const w = Math.max(1, Math.round((right - left) * density));
      const h = Math.max(1, Math.round((top - bottom) * density));
      const center = {x: (left + right) / 2, z: (bottom + top) / 2, scale: fitted ? fit : density};
      const ratio = density / center.scale;
      const markBuildings = fitted && options.terrainBuildings && this.scene.topography?.length;
      let image;
      if (this.gpu) {
        this.gpu.paint(bounds, images, overviewOptions, center, w / ratio, h / ratio, ratio, true);
        if (markBuildings) {
          const marks = document.createElement("canvas");
          const markRatio = Math.min(ratio, dpr);
          marks.width = Math.ceil((right - left) * center.scale * markRatio);
          marks.height = Math.ceil((top - bottom) * center.scale * markRatio);
          this.markSmallBuildings(marks.getContext("2d"), bounds, center.scale, markRatio);
          const render = this.gpu.compositor;
          render.resume();
          render.drawImage(marks, 0, 0, marks.width, marks.height, 0, 0, marks.width / markRatio, marks.height / markRatio);
        }
        image = this.gpu.compositor.captureFrame(w, h);
        this.gpu.overviewImage = image;
      } else {
        image = document.createElement("canvas");
        image.width = w;
        image.height = h;
        const ctx = image.getContext("2d", {alpha: Boolean(this.groundContext)});
        ctx.scale(ratio, ratio);
        drawTerrainFrame(ctx, bounds, images, overviewOptions, center, w / ratio, h / ratio, roads, this.buildings,
          {separateGround: Boolean(this.groundContext), contours: this.contours ?
            () => this.drawContours(ctx, center, w / ratio, h / ratio, this.overviewContours) : null});
        if (markBuildings) {
          ctx.resetTransform();
          this.markSmallBuildings(ctx, bounds, center.scale, ratio);
        }
      }
      cache = this.overview = {image, settings, geometry, topography: this.scene.topography, revision: this.assetRevision};
    }
    const cameraKey = JSON.stringify([view.x, view.z, view.scale, width, height, dpr, options.terrainContours]);
    if (cache.cameraKey === cameraKey) return true;
    const image = cache.image;
    const render = this.gpu?.compositor ?? this.ctx;
    if (this.gpu) {
      render.begin(width, height, dpr, new Set([...Object.values(images), image]));
      // The next detail frame must redraw even if it returns to the last close camera.
      this.gpu.key = null;
    } else {
      if (this.canvas.width !== Math.round(width * dpr)) this.canvas.width = Math.round(width * dpr);
      if (this.canvas.height !== Math.round(height * dpr)) this.canvas.height = Math.round(height * dpr);
      render.setTransform(this.canvas.width / width, 0, 0, this.canvas.height / height, 0, 0);
    }
    render.fillStyle = "#192017";
    if (this.groundContext && !this.gpu) render.clearRect(0, 0, width, height);
    else render.fillRect(0, 0, width, height);
    const x = width / 2 + (left - view.x) * view.scale, y = height / 2 - (top - view.z) * view.scale;
    const w = (right - left) * view.scale, h = (top - bottom) * view.scale;
    const uploads = render.textureRevision;
    render.drawImage(image, 0, 0, image.width, image.height, x, y, w, h);
    if (!fitted && options.terrainContours) {
      if (liveContours) this.paintOverviewContours(render, cache, bounds, density, view, width, height, dpr);
      else {
        const contour = images["contours" + contourIntervalForScale(view.scale)] ?? images.contours10 ?? images.contours20 ?? images.contours5;
        if (contour) {
          render.globalAlpha = contour.naturalWidth ? .55 : 1;
          render.drawImage(contour, 0, 0, contour.naturalWidth ?? contour.width,
            contour.naturalHeight ?? contour.height, x, y, w, h);
          render.globalAlpha = 1;
        }
      }
    }
    if (this.gpu && render.textureRevision !== uploads && render.gl.getError() !== render.gl.NO_ERROR)
      throw new Error("GPU overview texture upload failed");
    cache.cameraKey = cameraKey;
    if (this.gpu) this.gpu.labelStyle = options.terrainContours && this.gpu.hasContours && contourIntervalForScale(view.scale) === 5
      ? contourStyle(view.scale, Boolean(options.terrainRelief && images.relief)) : null;
    return true;
  }

  paintOverviewContours(render, cache, bounds, density, view, width, height, dpr) {
    const [left, bottom, right, top] = bounds;
    const contourDensity = 2 * view.scale * dpr;
    // During a fixed-scale pan, reuse the same linework at twice the screen
    // density. While zooming, stroke the paths for the current camera instead.
    if (!this.gpu && cache.lastDensity === contourDensity && contourDensity <= density * 4 / 3) {
      if (!cache.lines || cache.lineScale !== view.scale || cache.lineDensity !== contourDensity) {
        const lines = document.createElement("canvas");
        lines.width = Math.ceil((right - left) * contourDensity);
        lines.height = Math.ceil((top - bottom) * contourDensity);
        const lineCtx = lines.getContext("2d");
        const ratio = contourDensity / view.scale;
        lineCtx.scale(ratio, ratio);
        this.drawContours(lineCtx, {x: (left + right) / 2, z: (bottom + top) / 2, scale: view.scale},
          lines.width / ratio, lines.height / ratio, this.overviewContours);
        cache.lines = lines;
        cache.lineScale = view.scale;
        cache.lineDensity = contourDensity;
      }
      const lines = cache.lines;
      const w = lines.width * view.scale / contourDensity, h = lines.height * view.scale / contourDensity;
      render.drawImage(lines, width / 2 + ((left + right) / 2 - view.x) * view.scale - w / 2,
        height / 2 - ((bottom + top) / 2 - view.z) * view.scale - h / 2, w, h);
    } else {
      this.drawContours(render, view, width, height, this.overviewContours);
    }
    cache.lastDensity = contourDensity;
  }

  position(x, y, scale) {
    const transform = `translate3d(${x}px, ${y}px, 0) scale(${scale})`;
    if (this.canvas.style.transform !== transform) this.canvas.style.transform = transform;
  }

  frameImages() {
    return {...this.images, ...this.scene.naturalImages, base: this.scene.mapImage};
  }

  uploadImages(images) {
    const worker = this.frameWorker, epoch = this.epoch;
    for (const [key, source] of Object.entries(images)) {
      if (!source || source.complete === false || !(source.naturalWidth ?? source.width) || this.uploads.get(key) === source) continue;
      this.uploads.set(key, source);
      this.pendingUploads.add(key);
      createImageBitmap(source).then(image => {
        if (this.frameWorker !== worker || epoch !== this.epoch || this.uploads.get(key) !== source) {
          image.close();
          return;
        }
        worker.postMessage({type: "image", key, image}, [image]);
        this.pendingUploads.delete(key);
        this.assetRevision++;
        this.changed();
      }).catch(() => {
        if (this.frameWorker === worker && epoch === this.epoch && this.uploads.get(key) === source) this.useMainThread();
      });
    }
  }

  paintAsync(view, width, height, dpr, zooming, exact) {
    const {mapConfig, options} = this.scene;
    const images = this.frameImages();
    this.uploadImages(images);
    const bounds = mapConfig?.bounds;
    const previous = this.presentation?.view;
    this.presentation = {view: {...view}, width, height, exact};
    this.updatePreview(bounds, images, options, this.presentation);
    const style = JSON.stringify([width, height, dpr, exact, options]);
    const key = `${style}/${this.assetRevision}`;
    this.latestStyle = style;
    this.latestKey = key;
    const aligned = this.alignFrame(this.presentation, zooming, key);
    this.framePending = exact && (!aligned || this.pendingUploads.size > 0);
    if (aligned || this.inFlight || (exact && this.pendingUploads.size > 0)) return;

    const size = frameSize(width, height, dpr, exact);
    const center = {...view};
    if (!exact && previous?.scale === view.scale) {
      const ahead = (delta, gutter) => Math.max(-gutter, Math.min(gutter, 2 * delta));
      center.x += ahead(view.x - previous.x, (size.width - width) / (4 * view.scale));
      center.z += ahead(view.z - previous.z, (size.height - height) / (4 * view.scale));
    }
    const frame = {view: center, bounds, options, ...size};
    this.inFlight = {frame, key, style, epoch: this.epoch};
    this.frameWorker.postMessage({type: "frame", frame});
  }

  receiveFrame(data) {
    if (data.error) {
      this.useMainThread();
      return;
    }
    const job = this.inFlight;
    this.inFlight = null;
    if (!this.frameWorker || !job || job.epoch !== this.epoch || job.style !== this.latestStyle) {
      data.bitmap.close();
    } else {
      const {frame, key} = job;
      const {canvas} = this;
      if (canvas.width !== data.bitmap.width) canvas.width = data.bitmap.width;
      if (canvas.height !== data.bitmap.height) canvas.height = data.bitmap.height;
      this.bitmapContext.transferFromImageBitmap(data.bitmap);
      canvas.style.width = `${frame.width}px`;
      canvas.style.height = `${frame.height}px`;
      canvas.hidden = false;
      this.camera = frame;
      this.paintKey = key;
      this.alignFrame(this.presentation, false, this.latestKey);
    }
    // The next animation frame uses the current camera rather than queued input.
    this.changed();
  }

  alignFrame({view, width, height, exact}, zooming, key) {
    const camera = this.camera;
    if (!camera) return false;
    const scale = view.scale / camera.view.scale;
    const w = camera.width * scale, h = camera.height * scale;
    const x = (camera.view.x - view.x) * view.scale + (width - w) / 2;
    const y = (view.z - camera.view.z) * view.scale + (height - h) / 2;
    this.position(x, y, scale);
    // Refill before reaching the overscan edge. Keep displaying available pixels during the refill.
    const pad = exact ? 0 : 0.04 * Math.min(width, height);
    return this.paintKey === key && (scale === 1 || (zooming && scale <= 1.6)) &&
      x <= -pad && y <= -pad && x + w >= width + pad && y + h >= height + pad;
  }

  updatePreview(bounds, images, options, {view, width, height, exact}) {
    const image = (options.terrainRelief && images.relief) || images.base;
    const preview = this.preview;
    preview.hidden = exact || !bounds || !image?.src;
    if (preview.hidden) return;
    if (preview.src !== image.src) preview.src = image.src;
    const [left, bottom, right, top] = bounds;
    const w = (right - left) * view.scale, h = (top - bottom) * view.scale;
    const iw = image.naturalWidth || image.width, ih = image.naturalHeight || image.height;
    const transform = `translate3d(${width / 2 + (left - view.x) * view.scale}px, ${height / 2 - (top - view.z) * view.scale}px, 0) scale(${w / iw}, ${h / ih})`;
    if (preview.style.transform !== transform) preview.style.transform = transform;
  }

  paintGround(view, width, height, dpr, images, exact) {
    const {options, mapConfig} = this.scene;
    const bounds = mapConfig?.bounds;
    const settings = JSON.stringify([this.assetRevision, options.terrainRelief, options.terrainWater,
      options.terrainTrees, options.terrainBushes, options.terrainRocks, options.sceneryOpacity]);
    const ctx = this.groundContext, canvas = ctx.canvas;
    if (settings !== this.groundSettings || this.lastWater !== images.waterGeometry) {
      const layers = [];
      drawGroundLayers((image, alpha = 1) => {
        if (image && alpha > 0) layers.push({image, alpha});
      }, images, options);
      this.groundLayers = layers;
      this.groundWidth = Math.max(0, ...layers.map(({image}) => image.naturalWidth ?? image.width));
      this.groundHeight = Math.max(0, ...layers.map(({image}) => image.naturalHeight ?? image.height));
      this.groundSettings = settings;
      this.lastWater = images.waterGeometry;
      this.groundCamera = null;
    }
    const w = this.groundWidth, h = this.groundHeight;
    // Keep a source-resolution surface in map coordinates. Only the compositor
    // transform follows the camera. Exports need viewport pixels for drawImage.
    if (bounds && !exact && w && h && Math.max(w, h) <= 4096) {
      if (this.groundCamera !== "world") {
        if (canvas.width !== w) canvas.width = w;
        if (canvas.height !== h) canvas.height = h;
        canvas.classList.add("terrain-ground");
        ctx.setTransform(1, 0, 0, 1, 0, 0);
        ctx.fillStyle = "#192017";
        ctx.fillRect(0, 0, w, h);
        for (const {image, alpha} of this.groundLayers) {
          ctx.globalAlpha = alpha;
          ctx.drawImage(image, 0, 0, w, h);
        }
        ctx.globalAlpha = 1;
        this.fittedPainted = false;
        this.groundCamera = "world";
      }
      const [left, bottom, right, top] = bounds;
      const x = width / 2 + (left - view.x) * view.scale;
      const y = height / 2 + (view.z - top) * view.scale;
      const transform = `translate3d(${x}px,${y}px,0) scale(${(right-left)*view.scale/w},${(top-bottom)*view.scale/h})`;
      if (canvas.style.transform !== transform) canvas.style.transform = transform;
      return;
    }

    const key = JSON.stringify([view.x, view.z, view.scale, width, height, dpr, bounds]);
    if (key === this.groundCamera) return;
    canvas.classList.remove("terrain-ground");
    canvas.style.transform = "";
    if (canvas.width !== Math.round(width * dpr)) canvas.width = Math.round(width * dpr);
    if (canvas.height !== Math.round(height * dpr)) canvas.height = Math.round(height * dpr);
    ctx.setTransform(canvas.width / width, 0, 0, canvas.height / height, 0, 0);
    drawTerrainFrame(ctx, bounds, images, {...options, terrainContours: false,
      terrainPower: false, terrainRoads: false, terrainBuildings: false}, view, width, height);
    this.groundCamera = key;
  }

  detailImages() {
    const images = this.frameImages();
    if (!this.groundContext) images.groundComposite = this.groundComposite(images, this.scene.options);
    return images;
  }

  groundComposite(images, options) {
    if (!this.scene.assetsReady || this.worker) return null;
    const key = JSON.stringify([options.terrainRelief, options.terrainWater, options.terrainTrees,
      options.terrainBushes, options.terrainRocks, options.sceneryOpacity, this.assetRevision]);
    if (this.ground?.key === key) return this.ground.image;
    const layers = [];
    drawGroundLayers((image, alpha = 1) => {
      if (image && alpha > 0) layers.push({image, alpha});
    }, images, options);
    const width = Math.max(0, ...layers.map(({image}) => image.naturalWidth ?? image.width));
    const height = Math.max(0, ...layers.map(({image}) => image.naturalHeight ?? image.height));
    let image = null;
    if (layers.length > 1 && width > 0 && height > 0 && width * height <= 4096 ** 2) {
      image = document.createElement("canvas");
      image.width = width;
      image.height = height;
      const ctx = image.getContext("2d", {alpha: false});
      ctx.fillStyle = "#192017";
      ctx.fillRect(0, 0, width, height);
      for (const layer of layers) {
        ctx.globalAlpha = layer.alpha;
        ctx.drawImage(layer.image, 0, 0, width, height);
      }
    }
    this.ground = {key, image};
    return image;
  }

  rasterize(view, width, height, dpr, roads) {
    const {mapConfig, options} = this.scene;
    const {ctx, canvas} = this;
    const w = Math.round(width * dpr), h = Math.round(height * dpr);
    if (canvas.width !== w) canvas.width = w;
    if (canvas.height !== h) canvas.height = h;
    ctx.setTransform(w / width, 0, 0, h / height, 0, 0);
    const images = this.detailImages();
    drawTerrainFrame(ctx, mapConfig?.bounds, images, options, view, width, height, roads, this.buildings,
      {separateGround: Boolean(this.groundContext),
        contours: this.contours ? () => this.drawContours(ctx, view, width, height) : null});
  }
}
