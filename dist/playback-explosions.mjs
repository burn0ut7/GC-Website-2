import { latest } from "./playback-model.mjs";

const durationMs = 1500;

// Illustrative map sizes only. Damage distance is not the size of the flash.
function payloadRadius(prefab) {
  if (typeof prefab !== "string" || !prefab) return;
  const name = prefab.replace(/^\{[^}]+\}/, "").toLowerCase().replace(/[^a-z0-9]/g, "");
  if (/hellfire|agm114/.test(name)) return 30;
  if (/mortar|m252|2b14|shell(60|81|82|120)mm/.test(name)) return 15;
  if (/40mm|40x(46|53)|vog25|m203|gp25|m406|m433/.test(name)) return 7;
  if (/handgrenade|grenadehand|m67grenade|grenadem67|rgd5|rgohe|grenadef1/.test(name)) return 3;
}

function explosionRadius(data, shot) {
  return payloadRadius(data.projectilePrefab) ?? payloadRadius(shot?.data.projectilePrefab)
    ?? (shot?.type === "grenade" ? 3 : payloadRadius(data.weaponPrefab) ?? payloadRadius(shot?.data.weaponPrefab))
    ?? (Number.isFinite(data.blastRadiusM) && data.blastRadiusM > 0 ? data.blastRadiusM : 0);
}

export function drawExplosions(ctx, events, time, screen, scale, shots) {
  const first = latest(events, time - durationMs) + 1;
  const last = latest(events, time);
  if (first > last) return;
  ctx.save();
  const opacity = ctx.globalAlpha;
  for (let i = first; i <= last; i++) {
    const {data, timeMs} = events[i];
    const [x, y] = screen(data.position);
    const shot = data.projectileId && shots?.get(data.projectileId)?.shot;
    const radius = explosionRadius(data, shot);
    const age = time - timeMs;
    ctx.globalAlpha = opacity * Math.min(1, (durationMs - age) / 400);
    if (radius) {
      const pixels = radius * scale;
      const glow = ctx.createRadialGradient(x, y, 0, x, y, pixels);
      glow.addColorStop(0, age < 140 ? "#fff3bd" : "#ffb24e");
      glow.addColorStop(0.55, "rgba(255,124,38,.65)");
      glow.addColorStop(1, "rgba(255,84,18,0)");
      ctx.fillStyle = glow;
      ctx.beginPath();
      ctx.arc(x, y, pixels, 0, Math.PI * 2);
      ctx.fill();
    }
    ctx.fillStyle = "#fff3bd";
    ctx.fillRect(x - 1.5, y - 1.5, 3, 3);
  }
  ctx.restore();
}
