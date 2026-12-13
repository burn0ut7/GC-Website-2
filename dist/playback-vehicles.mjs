// Original north-facing map silhouettes. Full prefab paths usually survive mod
// reskins even when the editor supplies a generic or missing vehicle icon.
const families = [
  ["turret", /gun_?mount|baconzu23|^turret|vehicle_turret/i],
  ["helicopter", /helicopter|rotarywing|gazelle|blackhawk|littlebird|huey|(?:uh|mh|ah|ch|mi|ka|oh)[ _-]?\d/i],
  ["plane", /airplane|fixedwing|il76|fa18|f22|su57/i],
  ["boat", /rhib|boat|watercraft/i],
  ["bike", /motorbike|motorcycle/i],
  ["abrams", /abrams|m1[ _-]?a[123]/i],
  ["tank", /tank(?!er)|t[ _-]?(?:14|55|62|64|72|80|90)/i],
  ["bradley", /bradley|m2[ _-]?a[23]/i],
  ["bmp", /bmp[ _-]?[123]|zagoriabmp/i],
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
  return ({helicopter:14, plane:16, boat:7, bike:2, turret:3, truck:8, humvee:5,
    car:5, abrams:8, tank:7, bmp:7, bradley:7, lav:7, apc:7})[shape] ?? 6;
}

const ink = "#101714";
export function drawVehicle(ctx, point, heading, color, icon, turrets) {
  const shape = vehicleShape(icon);
  ctx.save();
  ctx.translate(...point);
  const radians = Math.PI / 180;
  ctx.rotate((heading ?? 0) * radians);
  ctx.lineWidth = 1.6;
  ctx.lineJoin = "round";
  ctx.strokeStyle = ink;
  const polygon = (points, fill = color) => {
    ctx.fillStyle = fill;
    ctx.beginPath();
    points.forEach(([x,y],i) => i ? ctx.lineTo(x,y) : ctx.moveTo(x,y));
    ctx.closePath();
    ctx.fill();
    ctx.stroke();
  };
  const panel = (x,y,w,h,fill = ink) => {
    ctx.fillStyle = fill;
    ctx.fillRect(x,y,w,h);
  };
  const disk = (x,y,r,fill) => {
    ctx.fillStyle = fill;
    ctx.beginPath();
    ctx.arc(x,y,r,0,Math.PI*2);
    ctx.fill();
    ctx.stroke();
  };
  const tank = shape === "tank" || shape === "abrams";
  const tracked = tank || ["bradley","bmp","carrier"].includes(shape);
  const eight = shape === "lav" || shape === "apc";
  if (shape === "helicopter") {
    polygon([[0,-16],[5,-12],[6,0],[2,7],[1,15],[7,17],[7,19],[-7,19],[-7,17],[-1,15],[-2,7],[-6,0],[-5,-12]]);
    polygon([[-3,-10],[0,-13],[3,-10],[3,-8],[-3,-8]],ink);
    ctx.save();
    ctx.translate(0,-3);
    ctx.rotate(Math.PI/4);
    for (let blade=0; blade<4; blade++) {
      polygon([[-1,0],[-2,-17],[1,-17],[1,0]]);
      ctx.rotate(Math.PI/2);
    }
    disk(0,0,2.5,color);
    ctx.restore();
  } else if (shape === "plane") {
    polygon([[0,-19],[3,-6],[18,4],[18,7],[3,4],[2,12],[8,16],[8,18],[0,16],[-8,18],[-8,16],[-2,12],[-3,4],[-18,7],[-18,4],[-3,-6]]);
  } else if (shape === "boat") {
    polygon([[0,-18],[6,-11],[8,-4],[8,15],[-8,15],[-8,-4],[-6,-11]]);
    ctx.strokeRect(-4,-5,8,16);
    panel(-3,14,6,4);
  } else if (shape === "bike") {
    panel(-2,-16,4,32);
    polygon([[0,-11],[4,-5],[3,9],[-3,9],[-4,-5]]);
    panel(-7,-9,14,2);
  } else if (shape === "turret") {
    polygon([[-8,7],[-5,-4],[5,-4],[8,7]]);
  } else if (shape === "vehicle") {
    polygon([[0,-13],[10,-4],[10,10],[-10,10],[-10,-4]]);
    ctx.strokeRect(-5,-3,10,8);
  } else {
    const wide = tank ? 12 : tracked || shape === "humvee" || shape === "lav" ? 10 : 8;
    const length = shape === "truck" || eight ? 18 : tracked ? 16 : 14;
    for (const side of [-1,1]) {
      const x = side * wide - 2.5;
      if (tracked) {
        panel(x,-16,5,32);
        for (let y=-14;y<16;y+=4) panel(x+1,y,3,2,color);
      } else {
        const wheels = eight ? [-13,-6,3,10] : shape === "truck" ? [-13,3,10] : [-10,6];
        for (const y of wheels) {
          panel(x + side,y,5,eight ? 5 : 6);
          panel(x + side * 2 + 2,y+1,1,eight ? 3 : 4,color);
        }
      }
    }
    const w = tracked ? wide - 2 : wide;
    const taper = shape === "apc" || shape === "bmp" ? 6 : 3;
    polygon([[-w+taper,-length],[w-taper,-length],[w,-length+taper],[w,length-2],[w-2,length],[-w+2,length],[-w,length-2],[-w,-length+taper]]);
    if (tracked || eight || shape === "scout") {
      panel(-4,-length+4,8,2);
      for (let y=8;y<length-2;y+=3) panel(-w+3,y,2*w-6,1.4);
    } else {
      panel(-w+2,-length+5,w*2-4,4);
      if (shape === "truck") ctx.strokeRect(-6,-5,12,21);
      else if (shape === "humvee") ctx.strokeRect(-7,-3,14,12);
      else panel(-5,6,10,3);
    }
  }

  // World yaw is independent of the chassis. Offsets are symbolic seat locations.
  const mounts = turrets?.length ? turrets : [];
  if (!mounts.length) {
    if (shape === "abrams" || shape === "bradley")
      ctx.strokeRect(-5,-4,10,10);
    else if (tank || eight || ["bmp","turret","scout"].includes(shape))
      disk(0,shape === "bmp" ? 3 : 0,tank ? 6 : 4,color);
  }
  mounts.forEach((yaw,i) => {
    ctx.save();
    const primary = i === 0;
    if (!primary) ctx.translate(i%2 ? -6 : 6, 5 - 5*Math.floor((i-1)/2));
    else if (shape === "bmp") ctx.translate(0,3);
    else if (shape === "bradley") ctx.translate(2,-2);
    else if (shape === "apc") ctx.translate(0,-4);
    ctx.rotate((yaw - (heading ?? 0)) * radians);
    const reach = primary ? (tank ? 22 : 17) : 11;
    panel(-2,-reach,4,reach);
    panel(-1,-reach+1,2,reach-1,"#fff5ce");
    if (primary && (shape === "abrams" || shape === "bradley"))
      polygon([[-6,-3],[-3,-6],[3,-6],[6,-3],[6,6],[-6,6]]);
    else disk(0,0,primary ? (tank ? 6 : 4.5) : 3,color);
    disk(0,0,1.3,ink);
    ctx.restore();
  });
  ctx.restore();
}
