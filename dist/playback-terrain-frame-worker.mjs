import {drawTerrainFrame} from "./playback-terrain-frame.mjs";
import {prepareTopography} from "./playback-topography.mjs";
import {terrainIndex} from "./playback-terrain-index.mjs";

const canvas = new OffscreenCanvas(1, 1);
const ctx = canvas.getContext("2d", {alpha: false});
let images = {}, buildings, roads;

self.onmessage = ({data}) => {
  try {
    if (data.type === "reset") {
      for (const image of Object.values(images)) image.close();
      images = {};
      buildings = roads = null;
    } else if (data.type === "geometry") {
      const features = data.features;
      buildings = index(features.filter(f => f.layer === "buildings" || f.layer === "walls"));
      roads = index(features.filter(f => f.layer === "roads"));
    } else if (data.type === "roads") {
      roads = index(data.features);
    } else if (data.type === "image") {
      images[data.key]?.close();
      images[data.key] = data.image;
    } else if (data.type === "frame") {
      const {width, height, dpr, view, bounds, options} = data.frame;
      const w = Math.max(1, Math.round(width * dpr)), h = Math.max(1, Math.round(height * dpr));
      if (canvas.width !== w) canvas.width = w;
      if (canvas.height !== h) canvas.height = h;
      ctx.setTransform(w / width, 0, 0, h / height, 0, 0);
      drawTerrainFrame(ctx, bounds, images, options, view, width, height, roads, buildings);
      const bitmap = canvas.transferToImageBitmap();
      self.postMessage({bitmap}, [bitmap]);
    }
  } catch (error) {
    self.postMessage({error: String(error)});
  }
};

function index(features) {
  return features.length ? terrainIndex(prepareTopography({version: 1, features})) : null;
}
