import { latest } from "./playback-model.mjs";

const durationMs = 1000;

export function drawExplosions(ctx, events, time, screen, scale) {
  const first = latest(events, time - durationMs) + 1;
  const last = latest(events, time);
  if (first > last) return;
  ctx.save();
  for (let i = first; i <= last; i++) {
    const event = events[i];
    const progress = (time - event.timeMs) / durationMs;
    const center = screen(event.data.position);
    const size = event.data.visualSize;
    const radius = Number.isFinite(size) && size > 0
      ? Math.min(96, 9 + Math.sqrt(Math.min(size, 256)) * Math.max(1.5, scale))
      : 14;
    const ring = 3 + radius * (1 - (1 - progress) ** 2);
    ctx.globalAlpha = (1 - progress) ** 1.5;
    ctx.fillStyle = "#fff3bd";
    ctx.beginPath();
    ctx.arc(...center, Math.max(2, radius * 0.26 * (1 - progress)), 0, Math.PI * 2);
    ctx.fill();
    ctx.strokeStyle = "#ff9f57";
    ctx.lineWidth = 2;
    ctx.beginPath();
    ctx.arc(...center, ring, 0, Math.PI * 2);
    ctx.stroke();
  }
  ctx.restore();
}
