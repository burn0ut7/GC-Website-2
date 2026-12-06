export function actorLabelPlacement(point, gap, textWidth, size) {
  const x = point[0] + gap, y = point[1];
  const halfHeight = size * 0.75;
  return {x, y, bounds:[x - 2, y - halfHeight, x + textWidth + 2, y + halfHeight]};
}

export function coveredMounts(labels, selected) {
  const hulls = labels.filter(label => label.vehicleModel && !label.vehicleModel.mount);
  return new Set(labels.filter(label => label.vehicleModel?.mount && label.hit.id !== selected &&
    hulls.some(hull => hull.vehicleModel.family === label.vehicleModel.family &&
      Math.hypot(...hull.position.map((v,i) => v - label.position[i])) <= 5)));
}
