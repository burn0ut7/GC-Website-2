import { drawVehicle } from "./playback-vehicles.mjs?v=engines-1";
import { drawVoiceGlyph } from "./playback-voice.mjs";

export const deadUnitOpacity = 0.5;

export function drawUnitSymbol(ctx, position, state, color, icon, role, woundedBadge, sizing, facing, selected, emphasis = "normal") {
  const r = sizing.baseRadius;
  ctx.save();
  ctx.translate(...position);
  ctx.scale(sizing.factor, sizing.factor);
  ctx.fillStyle = color;
  ctx.strokeStyle = "#10170f";
  ctx.lineWidth = 2;

  if (emphasis === "muted" && !selected) ctx.globalAlpha *= .7;
  const baseAlpha = ctx.globalAlpha;
  if (emphasis === "highlight" && !state.dead) {
    ctx.beginPath();
    ctx.arc(0, 0, r + 1.4 / sizing.factor, 0, 2 * Math.PI);
    ctx.lineWidth = 1.5 / sizing.factor;
    ctx.strokeStyle = "#fff9dc";
    ctx.stroke();
  }
  if (state.dead) ctx.globalAlpha = baseAlpha * deadUnitOpacity;
  if (state.kind === "vehicle") {
    drawVehicle(ctx, [0, 0], state.heading, color, icon, state.turrets, state.engineOn, state.engineMs);
  } else {
    // Only the facing arrow rotates. The unit dot and role or voice symbol stay upright.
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
    ctx.arc(0, 0, r, 0, 2 * Math.PI);
    ctx.fill();
    ctx.strokeStyle = "#10170fc4";
    ctx.lineWidth = 1 / sizing.factor;
    ctx.stroke();
    if (state.voice) drawVoiceGlyph(ctx, [0, 0], state.voice);
    else if (role) ctx.drawImage(role, -13, -13, 26, 26);
  }

  if (state.dead) {
    ctx.globalAlpha = baseAlpha;
    ctx.lineWidth = 2;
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
    ctx.lineWidth = 1.8 / sizing.factor;
    ctx.strokeStyle = "#fff";
    ctx.beginPath();
    ctx.arc(0, 0, r + 5 / sizing.factor, 0, 2 * Math.PI);
    ctx.stroke();
  }
  ctx.restore();
}
