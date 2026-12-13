import { latest } from "./playback-model.mjs";

const durationMs = 1500;

export function drawExplosions(ctx, events, time, screen, scale) {
  const first = latest(events, time - durationMs) + 1;
  const last = latest(events, time);
  if (first > last) return;
  ctx.save();
  ctx.font = "bold 11px system-ui";
  ctx.textAlign = "left";
  ctx.textBaseline = "middle";
  ctx.lineJoin = "round";
  const opacity = ctx.globalAlpha;
  for (let i = first; i <= last; i++) {
    const event = events[i];
    const [x, y] = screen(event.data.position);
    const radiusM = event.data.blastRadiusM;
    const measured = Number.isFinite(radiusM) && radiusM > 0;
    const age = time - event.timeMs;
    ctx.globalAlpha = opacity * Math.min(1, (durationMs - age) / 400);
    if (measured) {
      // Keep the perimeter fixed in world space, even during the initial flash.
      ctx.beginPath();
      ctx.arc(x, y, radiusM * scale, 0, Math.PI * 2);
      ctx.fillStyle = age < 140 ? "rgba(255,209,121,.5)" : "rgba(255,135,55,.24)";
      ctx.fill();
      ctx.strokeStyle = "#ffae65";
      ctx.lineWidth = 1.5;
      ctx.stroke();
    }
    const label = measured ? `r ${Number(radiusM.toFixed(2))} m` : "Radius unknown";
    ctx.lineWidth = 3;
    ctx.strokeStyle = "#26170e";
    ctx.strokeText(label, x + 6, y - 8);
    ctx.fillStyle = "#fff3bd";
    ctx.fillText(label, x + 6, y - 8);
    ctx.fillRect(x - 1.5, y - 1.5, 3, 3);
  }
  ctx.restore();
}
