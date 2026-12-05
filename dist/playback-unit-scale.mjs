import {vehicleShape} from './playback-vehicles.mjs';
// Artwork is drawn at these screen radii. World scale changes a single canvas
// transform, clamped so the symbol stays visible and stops growing at full size.
export function unitSymbolSize(kind, icon, scale, worldScale) {
  const baseRadius = kind === "vehicle" ? 19 : 14;
  const metres = kind === "vehicle"
    ? {car:5, apc:7, truck:8, helicopter:14, turret:3, vehicle:6}[vehicleShape(icon)]
    : 2;
  const radius = worldScale ? Math.max(4, Math.min(baseRadius, metres * scale / 2)) : baseRadius;
  return {radius, factor:radius / baseRadius, baseRadius};
}

export function unitLabelSize(scale, worldScale) {
  if (!worldScale) return 12;
  return Math.max(8, Math.min(12, scale * 3));
}
