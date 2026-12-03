"""Bake transparent cartography layers from a north-up playback detail export."""

import argparse
import json
import math
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont


# Native playback road classes, including runway and bridge.
ROAD_COLORS = ((200, 200, 200), (233, 212, 32), (233, 223, 108),
               (147, 107, 68), (255, 18, 18), (41, 41, 41), (255, 255, 255))


def build(data, folder, slug):
    left, bottom, right, top = data["bounds"]
    width, height = right - left, top - bottom
    folder = Path(folder)
    folder.mkdir(parents=True, exist_ok=True)
    assets = {}

    def bake(key, features, pixels, paint, finish=None):
        factor = pixels / max(width, height)
        size = (max(1, round(width * factor)), max(1, round(height * factor)))
        surface = Image.new("RGBA", (2 * size[0], 2 * size[1]))
        draw = ImageDraw.Draw(surface)
        scale = 2 * factor
        for feature in features:
            coords = feature["points"]
            points = [((x - left) * scale, (top - z) * scale) for x, z in zip(coords[::2], coords[1::2])]
            paint(draw, feature["kind"], points, scale)
        if finish:
            finish(draw, scale)
        name = f"{slug}-{key.lower()}.webp"
        surface.resize(size, Image.Resampling.LANCZOS).save(folder / name, lossless=True)
        assets[key] = "/maps/" + name

    by_layer = {name: [] for name in ("roads", "contours", "powerlines")}
    for feature in data["features"]:
        if feature["layer"] in by_layer:
            by_layer[feature["layer"]].append(feature)

    def road(draw, kind, points, _scale):
        color = ROAD_COLORS[kind] if 0 <= kind < len(ROAD_COLORS) else ROAD_COLORS[-1]
        draw.polygon(points, fill=(*color, 255))

    road_batches = {}
    for feature in by_layer["roads"]:
        road_batches.setdefault(feature["kind"], []).append(feature)
    bake("roads", (feature for batch in road_batches.values() for feature in batch), 4096, road)

    for interval in (20, 10, 5):
        features = [feature for feature in by_layer["contours"] if feature["kind"] and feature["kind"] % interval == 0]
        if not features:
            continue
        labels = []

        def contour(draw, kind, points, scale):
            index = kind % (interval * 5) == 0
            color = (165, 135, 83, 217) if index else (155, 125, 78, 140)
            draw.line(points, fill=color, width=max(1, round(scale * (0.95 if index else 0.55))), joint="curve")
            if interval == 5 and index:
                length = sum(math.dist(a, b) for a, b in zip(points, points[1:]))
                if length >= 300 * scale:
                    labels.append((points[len(points) // 2], kind))

        def caption_contours(draw, scale):
            font = ImageFont.load_default(size=max(9, round(11 * scale)))
            occupied = []
            for point, kind in labels:
                if any(math.dist(point, previous) < 160 * scale for previous in occupied):
                    continue
                occupied.append(point)
                draw.text(point, str(kind), font=font, fill=(185, 157, 108, 220),
                          anchor="mm", stroke_width=1, stroke_fill=(40, 45, 32, 120))

        bake(f"contours{interval}", features, 4096 if interval == 5 else 2048, contour, caption_contours)

    for kind, key in enumerate(("powerHigh", "powerMedium", "powerLow")):
        features = [feature for feature in by_layer["powerlines"] if feature["kind"] == kind]
        if not features:
            continue

        def power(draw, _, points, scale):
            draw.line(points, fill=(21, 21, 21, 255), width=max(1, round(scale * (2.2, 1.9, 1.6)[kind])), joint="curve")

        bake(key, features, 2048, power)
    return assets


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--detail", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--slug", required=True)
    parser.add_argument("--structures", type=Path, help="Write a building and wall detail file")
    parser.add_argument("--roads", type=Path, help="Write road, contour and utility geometry for Playback")
    args = parser.parse_args()
    data = json.loads(args.detail.read_text())
    print(json.dumps(build(data, args.output, args.slug), indent=2))
    if args.structures:
        structures = {**data, "features": [f for f in data["features"] if f["layer"] in ("buildings", "walls")]}
        structures.pop("counts", None)
        args.structures.write_text(json.dumps(structures, separators=(",", ":")))
    if args.roads:
        roads = dict(version=1, bounds=data["bounds"], features=[f for f in data["features"] if f["layer"] in ("roads", "contours", "powerlines")])
        args.roads.write_text(json.dumps(roads, separators=(",", ":")))
