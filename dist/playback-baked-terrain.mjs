import { contourIntervalForScale, prepareTopography } from "./playback-topography.mjs";
import { terrainIndex } from "./playback-terrain-index.mjs";
import { drawTerrainFrame } from "./playback-terrain-frame.mjs";
import { ResidentTerrain } from "./playback-terrain-resident.mjs";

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
      try {
        this.gpu = new ResidentTerrain(this.canvas, changed, error => this.leaveGpu(error));
        this.canvas.className = "terrain-canvas";
      } catch (error) {
        console.warn("GPU Playback prototype unavailable", error);
        this.canvas = this.surface();
      }
    }
    if (!this.gpu) this.startFrameRenderer();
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
    console.warn("GPU Playback prototype switched to the worker renderer", error);
    this.gpu.dispose();
    this.gpu = null;
    const old = this.canvas;
    this.canvas = this.surface();
    old.replaceWith(this.canvas);
    this.startFrameRenderer();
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
    this.roadIndex = this.roadFeatures ? terrainIndex(prepareTopography({version: 1, features: this.roadFeatures})) : undefined;
    this.changed();
  }

  clear(keepFrame = false) {
    this.worker?.terminate();
    this.worker = null;
    for (const image of Object.values(this.images)) image.close();
    this.images = {};
    this.contour = null;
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
    this.canvas.remove();
  }

  update(scene) {
    if (this.scene?.mapConfig !== scene.mapConfig || this.scene?.terrainData !== scene.terrainData) {
      this.clear(Boolean((this.frameWorker || this.gpu) && this.scene?.mapConfig === scene.mapConfig));
      if (scene.terrainData && this.frameWorker) {
        const features = scene.terrainData.features.filter(f => f.layer === "roads" || f.layer === "buildings" || f.layer === "walls");
        this.frameWorker.postMessage({type: "geometry", features});
      }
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
          worker.postMessage({ bounds: scene.mapConfig.bounds, terrain: scene.terrainData,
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
    const hasNativeLayers = this.gpu && terrainData?.features.some(feature => feature.layer === "contours") &&
      terrainData.features.some(feature => feature.layer === "powerlines");
    if (roads?.length && (!this.gpu || hasNativeLayers)) {
      this.roadFeatures = roads;
      this.roadIndex = this.frameWorker || this.gpu ? null : terrainIndex(prepareTopography({version: 1, features: roads}));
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
      if (data.version !== 1 || !Array.isArray(data.features) || data.features.length > 200000)
        throw new Error("Invalid terrain geometry");
      this.roadFeatures = data.features.filter(feature => feature.layer === "roads");
      if (this.gpu) this.extraGeometry = data.features.filter(feature => ["roads", "contours", "powerlines"].includes(feature.layer));
      else if (this.frameWorker) this.frameWorker.postMessage({type: "roads", features: this.roadFeatures});
      else this.roadIndex = terrainIndex(prepareTopography({...data, features: this.roadFeatures}));
      this.assetRevision++;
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
    if (this.gpu) {
      try {
        if (mapConfig?.bounds && (this.scene.terrainData || !mapConfig.details)) this.detailRoads();
        if (!this.roadLoad) this.gpu.setGeometry(this.scene.terrainData ?? null, this.extraGeometry);
        this.gpu.paint(mapConfig?.bounds, this.frameImages(view), options, view, width, height, dpr, exact);
        this.framePending = exact && Boolean(this.gpu.worker || this.roadLoad);
      } catch (error) { this.leaveGpu(error); this.framePending = exact; }
      return;
    }
    const useRoadDetail = Boolean(mapConfig?.bounds && options.terrainRoads && view.scale >= 1.5);
    const roads = useRoadDetail ? this.detailRoads() : null;
    this.roadPending = useRoadDetail && Boolean(this.roadLoad);
    if (this.frameWorker) {
      this.paintAsync(view, width, height, dpr, zooming, exact);
      return;
    }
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
    const {width: paintWidth, height: paintHeight, dpr: pixelRatio} = frameSize(width, height, dpr, exact);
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

  frameImages(view) {
    const {mapImage, naturalImages, options} = this.scene;
    const images = {...this.images, ...naturalImages, base: mapImage};
    if (this.gpu) return Object.fromEntries(Object.entries(images).filter(([key]) => !key.startsWith("contours") && !(this.gpu.hasPowerLines && key.startsWith("power"))));
    if (options.terrainContours && (view.scale > 0.45 || !(options.terrainRelief && images.ocean && images.relief))) {
      const key = "contours" + contourIntervalForScale(view.scale);
      images[key] = this.contourImage(key);
    }
    return images;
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
    const images = this.frameImages(view);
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

  rasterize(view, width, height, dpr, roads) {
    const {mapConfig, options} = this.scene;
    const {ctx, canvas} = this;
    const w = Math.round(width * dpr), h = Math.round(height * dpr);
    if (canvas.width !== w) canvas.width = w;
    if (canvas.height !== h) canvas.height = h;
    ctx.setTransform(w / width, 0, 0, h / height, 0, 0);
    drawTerrainFrame(ctx, mapConfig?.bounds, this.frameImages(view), options, view, width, height, roads, this.buildings);
  }
}
