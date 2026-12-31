export function actorLabelPlacement(point, gap, textWidth, size, left = false) {
  const x = point[0] + (left ? -gap - textWidth : gap), y = point[1];
  const halfHeight = size * 0.75;
  return {x, y, bounds:[x - 2, y - halfHeight, x + textWidth + 2, y + halfHeight]};
}

export function coveredMounts(labels, selected) {
  const hulls = labels.filter(label => label.vehicleModel && !label.vehicleModel.mount);
  return new Set(labels.filter(label => label.vehicleModel?.mount && label.hit.id !== selected &&
    hulls.some(hull => hull.vehicleModel.family === label.vehicleModel.family &&
      Math.hypot(...hull.position.map((v,i) => v - label.position[i])) <= 5)));
}

// Reserve icons even where several people stand together. Claim space for the
// most important names first. Every marker remains selectable.
export function labelRows() {
  const bands = new Map();
  return (bounds, reserve = false) => {
    const [left, top, right, bottom] = bounds;
    const first = Math.floor(top / 20), last = Math.floor(bottom / 20);
    for (let i = first; !reserve && i <= last; i++) {
      const band = bands.get(i);
      if (band?.some(b => b[0] < right && b[2] > left && b[1] < bottom && b[3] > top)) return false;
    }
    for (let i = first; i <= last; i++) {
      if (!bands.has(i)) bands.set(i, []);
      bands.get(i).push(bounds);
    }
    return true;
  };
}

// Keep names attached to their own symbols. Try the other side of a crowded
// group or screen edge before suppressing a name. Inspection always wins.
export function placeName(claim, point, gap, textWidth, size, width, inspecting) {
  const right = actorLabelPlacement(point, gap, textWidth, size);
  const left = actorLabelPlacement(point, gap, textWidth, size, true);
  const primary = right.bounds[2] <= width || left.bounds[0] < 0 ? right : left;
  if (claim(primary.bounds, inspecting)) return primary;
  const other = primary === right ? left : right;
  if (other.bounds[0] >= 0 && other.bounds[2] <= width && claim(other.bounds)) return other;
  return null;
}

// A recorded dark red or green can be almost invisible on a shaded map. Keep
// the actual hue on the unit and mix light into just the label above its halo.
export function nameColor(color) {
  const rgb = Number.parseInt(color.slice(1), 16);
  const channels = [(rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255];
  return "#" + channels.map(v => Math.round(v + (255 - v) * .62).toString(16).padStart(2, "0")).join("");
}
