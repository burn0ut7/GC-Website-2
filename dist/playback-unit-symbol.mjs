import { drawVehicle } from "./playback-vehicles.mjs";
import { drawVoiceGlyph } from "./playback-voice.mjs";

export function drawUnitSymbol(ctx, position, state, color, icon, role, woundedBadge, sizing, facing, selected) {
  const r = sizing.baseRadius;
  ctx.save();
  ctx.translate(...position);
  ctx.scale(sizing.factor, sizing.factor);
  ctx.fillStyle = color;
  ctx.strokeStyle = "#10170f";
  ctx.lineWidth = 2;

  if (state.kind === "vehicle") {
    drawVehicle(ctx, [0, 0], state.heading, color, icon);
  } else {
    // Only the facing arrow rotates. The player dot and role or voice symbol stay upright.
    if (facing && Number.isFinite(state.heading)) {
      ctx.save();
      ctx.rotate(state.heading * Math.PI / 180);
      ctx.beginPath();
      ctx.moveTo(0, -r - 12);
      ctx.lineTo(5, -r - 2);
      ctx.lineTo(-5, -r - 2);
      ctx.closePath();
      ctx.fill();
      ctx.restore();
    }
    ctx.beginPath();
    if (state.kind === "ai" && !role && !state.voice) {
      ctx.moveTo(0, -r);
      ctx.lineTo(r, r * 0.8);
      ctx.lineTo(-r, r * 0.8);
      ctx.closePath();
    } else {
      ctx.arc(0, 0, r, 0, 2 * Math.PI);
    }
    ctx.fill();
    if (state.voice) drawVoiceGlyph(ctx, [0, 0], state.voice);
    else if (role) ctx.drawImage(role, -13, -13, 26, 26);
  }

  if (state.dead) {
    ctx.strokeStyle = "#fff";
    ctx.beginPath();
    ctx.moveTo(-5, -5);
    ctx.lineTo(5, 5);
    ctx.moveTo(5, -5);
    ctx.lineTo(-5, 5);
    ctx.stroke();
  }
  if (state.status === "unconscious" && woundedBadge) {
    ctx.fillStyle = "#182016";
    ctx.beginPath();
    ctx.arc(-r, -r, 8, 0, 2 * Math.PI);
    ctx.fill();
    ctx.drawImage(woundedBadge, -r - 6, -r - 6, 12, 12);
  }
  if (selected) {
    ctx.lineWidth = 1.5;
    ctx.strokeStyle = "#fff";
    ctx.beginPath();
    ctx.arc(0, 0, r + 4, 0, 2 * Math.PI);
    ctx.stroke();
  }
  ctx.restore();
}
