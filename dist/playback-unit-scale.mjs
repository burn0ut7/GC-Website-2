import {vehicleShape, vehicleLength} from './playback-vehicles.mjs?v=silhouettes-3';
// Artwork is drawn at these screen radii. World scale changes a single canvas
// transform, clamped so the symbol stays visible and stops growing at full size.
export function unitSymbolSize(kind, icon, scale, worldScale) {
  const baseRadius = kind === "vehicle" ? 19 : 14;
  const metres = kind === "vehicle"
    ? vehicleLength(vehicleShape(icon))
    : 2;
  const radius = worldScale ? Math.max(4, Math.min(baseRadius, metres * scale / 2)) : baseRadius;
  return {radius, factor:radius / baseRadius, baseRadius};
}

export function unitLabelSize(scale, worldScale) {
  return worldScale ? 3 * scale : 12;
}
