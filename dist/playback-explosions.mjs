import { latest } from "./playback-model.mjs";

const durationMs = 1000;

export function drawExplosions(ctx, events, time, screen, scale) {
  const first = latest(events, time - durationMs) + 1;
  const last = latest(events, time);
  if (first > last) return;
  ctx.save();
  for (let i = first; i <= last; i++) {
    const event = events[i];
    const [x, y] = screen(event.data.position);
    const radiusM = event.data.blastRadiusM;
    if (Number.isFinite(radiusM) && radiusM > 0) {
      ctx.beginPath();
      ctx.arc(x, y, radiusM * scale, 0, Math.PI * 2);
      ctx.fillStyle = "rgba(255, 159, 87, 0.18)";
      ctx.fill();
      ctx.strokeStyle = "#ff9f57";
      ctx.lineWidth = 1;
      ctx.stroke();
    }
    ctx.fillStyle = "#fff3bd";
    ctx.fillRect(x - 1.5, y - 1.5, 3, 3);
  }
  ctx.restore();
}
