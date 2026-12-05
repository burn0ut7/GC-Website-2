// Reserve screen-space rectangles for the current frame. Try the opposite side
// and nearby rows when a vehicle, its mounted weapon or its crew share a point.
export function placeActorLabels(labels, width, height) {
  labels.sort((a, b) => a.priority - b.priority);
  const cells = new Map();
  const cellSize = 64;
  for (const label of labels) {
    const {p, gap, textWidth, size} = label;
    const halfHeight = size * 0.75;
    for (const row of [0, -1, 1, -2, 2]) {
      const y = p[1] + row * (2 * halfHeight + 2);
      if (y - halfHeight < 0 || y + halfHeight > height) continue;
      for (const x of [p[0] + gap, p[0] - gap - textWidth]) {
        const box = [x - 2, y - halfHeight, x + textWidth + 2, y + halfHeight];
        if (box[0] < 0 || box[2] > width) continue;
        const buckets = [];
        for (let cy = Math.floor(box[1]/cellSize); cy <= Math.floor(box[3]/cellSize); cy++)
          for (let cx = Math.floor(box[0]/cellSize); cx <= Math.floor(box[2]/cellSize); cx++)
            buckets.push(cy * (Math.ceil(width/cellSize) + 1) + cx);
        if (buckets.some(key => cells.get(key)?.some(b =>
          b[0] < box[2] && b[2] > box[0] && b[1] < box[3] && b[3] > box[1]))) continue;
        for (const key of buckets) {
          if (!cells.has(key)) cells.set(key, []);
          cells.get(key).push(box);
        }
        Object.assign(label, {x, y, bounds:box});
        break;
      }
      if (label.bounds) break;
    }
  }
}


export function coveredMounts(labels, selected) {
  const hulls = labels.filter(label => label.vehicleModel && !label.vehicleModel.mount);
  return new Set(labels.filter(label => label.vehicleModel?.mount && label.hit.id !== selected &&
    hulls.some(hull => hull.vehicleModel.family === label.vehicleModel.family &&
      Math.hypot(...hull.position.map((v,i) => v - label.position[i])) <= 5)));
}
