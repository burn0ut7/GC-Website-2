// Original north-facing map silhouettes. Full prefab paths usually survive mod
// reskins even when the editor supplies a generic or missing vehicle icon.
const families = [
  ["turret", /gun_?mount|baconzu23|^turret|vehicle_turret/i],
  ["apache", /apache|ah[ _-]?64/i],
  ["cobra", /cobra|ah[ _-]?1(?!\d)/i],
  ["hind", /hind|mi[ _-]?(?:24|35)/i],
  ["littlebird", /little[ _-]?bird|[am]h[ _-]?6(?!\d)/i],
  ["helicopter", /helicopter|rotarywing|gazelle|blackhawk|littlebird|huey|(?:uh|mh|ah|ch|mi|ka|oh)[ _-]?\d/i],
  ["plane", /airplane|fixedwing|il76|fa18|f22|su57/i],
  ["boat", /rhib|boat|watercraft/i],
  ["bike", /motorbike|motorcycle/i],
  ["abrams", /abrams|m1[ _-]?a[123]/i],
  ["tank", /tank(?!er)|t[ _-]?(?:14|55|62|64|72|80|90)/i],
  ["bradley", /bradley|m2[ _-]?a[23]/i],
  ["bmp2", /bmp[ _-]?2/i],
  ["bmp", /bmp[ _-]?[13]|zagoriabmp/i],
  ["carrier", /m[ _-]?113|tracked/i],
  ["lav", /lav[ _-]?25|stryker|m112[68]|m1296|k[ _-]?17/i],
  ["humvee", /humvee|hmmwv|m(?:997|998|1025|104[356]|1151|1167|1240)|matv|jltv|tigr|k4386/i],
  ["apc", /btr|apc/i],
  ["scout", /brdm/i],
  ["truck", /truck|ural|m923|bm[ _-]?21|kamaz/i],
  ["car", /uaz|m151|3series|s105|s1203|offroad|civilian|sedan|landrover/i],
];

export function vehicleShape(icon) {
  if (icon?.shape) return icon.shape;
  for (const value of [icon?.prefab, icon?.displayName, icon?.iconName, icon?.name, icon?.iconResource]) {
    if (!value) continue;
    const text = value.replace(/^\{[a-f0-9]+\}/i, "");
    const family = families.find(([, pattern]) => pattern.test(text));
    if (family) return family[0];
  }
  return "vehicle";
}

export function vehicleLength(shape) {
  return ({helicopter:14, cobra:14, apache:15, hind:17, littlebird:9, plane:16, boat:7, bike:2, turret:3, truck:8, humvee:5,
    car:5, abrams:8, tank:7, bmp:7, bmp2:7, bradley:7, lav:7, apc:7})[shape] ?? 6;
}

// A single overhead silhouette per family. Small negative spaces distinguish
// running gear, windscreens and cargo beds. All paths face north.
const artwork = {
  bmp: ["M0-17L7-15 8-12V14H-8V-12L-7-15Z","M-6.5-11H-5.4V12H-6.5Z M5.4-11H6.5V12H5.4Z"],
  bmp2:["M0-17L7-15 8-12V14H-8V-12L-7-15Z","M-6.5-11H-5.4V12H-6.5Z M5.4-11H6.5V12H5.4Z"],
  bradley:["M-6-14H5L9-8V12H-9V-10Z","M-7-9H-6V10H-7Z M6-7H7V10H6Z M-4 6H4V8H-4Z"],
  carrier:["M-5-11H5L9-8V11H-9V-8Z","M-7-8H-5.5V9H-7Z M5.5-8H7V9H5.5Z M-4-6a2 2 0 1 0 4 0a2 2 0 1 0-4 0Z"],
  abrams:["M-6-16H6L10-13V13H7V15H-7V13H-10V-13Z","M-7.5-13H-6.5V13H-7.5Z M6.5-13H7.5V13H6.5Z"],
  tank:["M0-16L7-14 10-12V12H7V14H-7V12H-10V-12L-7-14Z","M-7.5-11H-6.5V11H-7.5Z M6.5-11H7.5V11H6.5Z"],
  apc:["M-3-17H3L6-13V-12H7V-8H6V-6H7V-2H6V2H7V6H6V8H7V12H6L4 16H-4L-6 12H-7V8H-6V6H-7V2H-6V-2H-7V-6H-6V-8H-7V-12H-6V-13Z"],
  lav:["M-4-15H4L7-12H8V-8H7V-6H8V-2H7V1H8V5H7V7H8V11H7V14H-7V11H-8V7H-7V5H-8V1H-7V-2H-8V-6H-7V-8H-8V-12H-7Z"],
  scout:["M-3-13H3L6-10H7V-5H6V5H7V10H5L4 12H-4L-5 10H-7V5H-6V-5H-7V-10H-6Z"],
  humvee:["M-5-11H5V-10H8V-5H7V5H8V10H6V11H-6V10H-8V5H-7V-5H-8V-10H-5Z","M-6-7H6L5-4H-5Z M-5 6H5V8H-5Z"],
  car:["M-4-10Q0-12 4-10L5-8V9L4 10H-4L-5 9V-8Z","M-4-4Q0-5 4-4L3-1H-3Z M-3 5H3V7H-3Z"],
  truck:["M-5-16H5V-13H7V-6H4V-4H7V15H-7V-4H-4V-6H-7V-13H-5Z","M-5-12H5V-10H-5Z M-5-2H5V13H-5Z"],
  bike:["M-1-12H1V-7L5-5V-3L2-4 3-1 2 7H1V12H-1V7H-2L-3-1-2-4-5-3V-5L-1-7Z","M-1 0H1V6H-1Z"],
  boat:["M0-16Q7-12 7-2V12H3V15H-3V12H-7V-2Q-7-12 0-16Z","M0-11Q4-7 4-2V9H-4V-2Q-4-7 0-11Z"],
  plane:["M0-19Q2-18 2-6L16 4V6L2 3 2 11 7 15V17L0 15-7 17V15L-2 11-2 3-16 6V4L-2-6Q-2-18 0-19Z"],
  turret:["M0-5L8 6H5L0 2-5 6H-8Z"],
  vehicle:["M0-11L7-5V9H-7V-5Z"],
  helicopter:["M0-15Q5-15 5-8V1L2 6 1 13 5 14V16H1V18H-1V16H-5V14L-1 13-2 6-5 1V-8Q-5-15 0-15Z","M-3-9Q0-14 3-9Z"],
  cobra:["M0-17Q2-16 2-9V-4L9-2V1L2 0 1 13 5 14V15H1V18H-1V15H-5V14L-1 13-2 0-9 1V-2L-2-4V-9Q-2-16 0-17Z"],
  apache:["M0-17L2-14 3-6 5-5 5-4 10-4 10 0 5 0 5 4 3 5 2 3 1 13 6 14V17H-6V14L-1 13-2 3-3 5-5 4-5 0-10 0-10-4-5-4-5-5-3-6-2-14Z"],
  hind:["M0-17Q4-16 5-7V-3L12 1V4L5 1 2 6 1 13 5 15V17L0 16-5 17V15L-1 13-2 6-5 1-12 4V1L-5-3V-7Q-4-16 0-17Z"],
  littlebird:["M0-11Q6-11 5-2L3 2 1 3 1 10 4 11V13H-4V11L-1 10-1 3-3 2-5-2Q-6-11 0-11Z"],
};

// x, y, indicator length and optional custom rotating silhouette.
const mounts = {
  abrams:[0,-2,21,"M-2-6H2L5-3V7H-5V-3Z"],
  tank:[0,-2,20,"M-5 0A5 5 0 1 0 5 0A5 5 0 1 0-5 0Z"],
  bradley:[1.5,-2,16,"M-3-3H2L4-1V4H-4V-2Z"],
  bmp:[-1,-1,15,"M-3.4 0A3.4 3.4 0 1 0 3.4 0A3.4 3.4 0 1 0-3.4 0Z"],
  bmp2:[0,2,20,"M-4.4 0A4.4 4.4 0 1 0 4.4 0A4.4 4.4 0 1 0-4.4 0Z"],
  apc:[0,-4,12], lav:[0,-1,16,"M-3-3H3V4H-3Z"], scout:[0,-1,12], turret:[0,0,14],
};
const rotors = {apache:4, cobra:2, helicopter:4, littlebird:4, hind:5};
const paths = new Map();
const ink = "#11191c";
function paint(ctx, d, color, edge = 0) {
  if (!paths.has(d)) paths.set(d, new Path2D(d));
  const path = paths.get(d);
  if (edge) {
    ctx.lineWidth = edge;
    ctx.strokeStyle = ink;
    ctx.stroke(path);
  }
  ctx.fillStyle = color;
  ctx.fill(path);
}

// Tail offsets in the same local coordinates as the silhouettes. Only draw
// motor vehicles with an exhaust cue. No particles or timers survive a frame.
const exhaust = {
  bmp:14, bmp2:14, bradley:12, carrier:11, abrams:15, tank:14,
  apc:16, lav:14, scout:12, humvee:11, car:10, truck:15, bike:11, boat:15,
};

function drawExhaust(ctx, tail, engineMs) {
  ctx.save();
  const alpha = ctx.globalAlpha;
  ctx.fillStyle = "#e5e9e7";
  ctx.strokeStyle = "#344046";
  ctx.lineWidth = .9;
  for (let i = 0; i < 2; i++) {
    const age = (engineMs / 1900 + i * .5) % 1;
    ctx.globalAlpha = alpha * .62 * (1 - age);
    ctx.beginPath();
    ctx.arc(-2 - age * 2, tail + 1 + age * 10, 1.6 + age * 2, 0, 2 * Math.PI);
    ctx.fill();
    ctx.stroke();
  }
  ctx.restore();
}

export function drawVehicle(ctx, point, heading, color, icon, turrets, engineOn = false, engineMs = 0) {
  const shape = vehicleShape(icon);
  const [body, inset] = artwork[shape] ?? artwork.vehicle;
  const radians = Math.PI / 180;
  ctx.save();
  ctx.translate(...point);
  ctx.rotate((heading ?? 0) * radians);
  ctx.lineJoin = "round";
  // Rotor tips sit behind the fuselage, keeping the central shape unbroken.
  if (rotors[shape]) {
    ctx.save();
    ctx.translate(0,-4);
    if (shape === "littlebird") ctx.scale(.72,.72);
    if (engineOn) ctx.globalAlpha *= .66;
    if (engineMs) ctx.rotate(engineMs * .0011);
    ctx.rotate(shape === "cobra" ? 1.12 : shape === "hind" ? .45 : .78);
    for (let i=0;i<rotors[shape];i++) {
      paint(ctx,"M-.6 0V-17H.6V0Z",color,1.25);
      ctx.rotate(2*Math.PI/rotors[shape]);
    }
    ctx.restore();
  } else if (engineOn && exhaust[shape]) {
    drawExhaust(ctx, exhaust[shape], engineMs);
  }
  paint(ctx,body,color,2);
  if (inset) paint(ctx,inset,ink);

  const fixed = mounts[shape];
  const count = turrets?.length || (fixed ? 1 : 0);
  for (let i=0;i<count;i++) {
    const [x,y,reach,cap] = i ? [i%2 ? -5 : 5, 5 - 5*Math.floor((i-1)/2),10] :
      fixed ?? (rotors[shape] ? [0,-13,9] : [0,1,14]);
    ctx.save();
    ctx.translate(x,y);
    const observed = Number.isFinite(turrets?.[i]);
    if (observed) ctx.rotate((turrets[i] - (heading ?? 0)) * radians);
    if (rotors[shape]) {
      paint(ctx,"M-1.6 0A1.6 1.6 0 1 0 1.6 0A1.6 1.6 0 1 0-1.6 0Z","#fff",2);
    } else {
      paint(ctx,cap ?? "M-2.6 0A2.6 2.6 0 1 0 2.6 0A2.6 2.6 0 1 0-2.6 0Z",ink);
    }
    if (observed) paint(ctx,`M-.9 .5V-${reach}H.9V.5Z`,"#fff",1.8);
    ctx.restore();
  }
  ctx.restore();
}
