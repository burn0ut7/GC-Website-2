// Woody's quad names are recorded verbatim. The viewer draws its own symbols.
const markers = new Map();
function add(frame, entries) {
  for (const [id, text] of Object.entries(entries)) markers.set(id, { frame, text });
}
add("position", { op: "OP", fp: "FP", bp: "BP", loc: "LOC",
  loc_plt: "PLT", loc_coy: "COY", loc_btn: "BN" });
add("flag", { div_hq: "DIV", reg_hq: "REG", btn_hq: "BN", coy_hq: "COY", plt_hq: "PLT" });
add("bunker", { bunker: "BKR", bunker_command: "HQ", bunker_reenforced: "R" });
add("arrow", { atk: "ATK", atk_plt: "PLT", atk_coy: "COY", atk_btn: "BN",
  btr_atk: "APC", bmp_atk: "IFV" });
add("weapon", { mortar: "MTR", lmg: "LMG", mmg: "MMG", hmg: "HMG", rpg: "RPG",
  ags: "AGS", spg9: "SPG9", atgm: "ATGM", mlrs: "MLRS", at_gun: "AT", field_gun: "GUN" });
add("air", { helicopter: "HEL", helicopter_atk: "ATK", helicopter_ambulance: "MED",
  helicopter_recon: "REC", helicopter_transport: "TRN" });
add("wheeled", { automobile: "AUTO", automobile_ambulance: "MED", automobile_recon: "REC",
  automobile_plt: "PLT", automobile_coy: "COY", automobile_btn: "BN",
  btr: "APC", btr_plt: "A·P", btr_coy: "A·C", btr_btn: "A·B" });
add("tracked", { bmp: "IFV", bmp_plt: "I·P", bmp_coy: "I·C", bmp_btn: "I·B",
  ifv_atgm: "ATGM", ifv_recon: "I·R", afv: "AFV", afv_amphibious: "AMP",
  afv_plt: "T·P", afv_coy: "T·C", afv_btn: "T·B", spg: "SPG", spg_at: "AT",
  spg_aa: "AA", spg_sam: "SAM", spg_mortar: "MTR" });
add("cross", { destroyed: "" });

export function sovietMarker(marker) {
  const resource = (marker.iconResource ?? "").toLowerCase().replace(/^\{([a-f0-9]+)\}(?=.)/, "");
  if (resource !== "imagesets/soviet_tactical_graphics.imageset" &&
      resource !== "83b695ff662ac163" && resource !== "{83b695ff662ac163}") return null;
  return markers.get(marker.iconName) ?? null;
}

export function drawSovietMarker(ctx, marker, size) {
  const scale = Math.max(18, size) / 32;
  ctx.scale(scale, scale);
  ctx.lineWidth = 1.7;
  ctx.lineJoin = "round";
  ctx.beginPath();
  const line = (...points) => {
    ctx.moveTo(...points[0]);
    for (const point of points.slice(1)) ctx.lineTo(...point);
  };
  let textY = 0;
  switch (marker.frame) {
    case "flag":
      line([-12, 13], [-12, -12], [13, -12], [9, -3], [13, 6], [-12, 6]);
      textY = -2;
      break;
    case "arrow":
      line([-12, 10], [-12, -2], [-16, -2], [0, -15], [16, -2], [12, -2], [12, 10], [-12, 10]);
      textY = 3;
      break;
    case "bunker":
      line([-15, 9], [-15, -1], [-9, -10], [9, -10], [15, -1], [15, 9], [-15, 9]);
      break;
    case "weapon":
      line([-12, 10], [-12, -5], [0, -12], [12, -5], [12, 10], [-12, 10]);
      textY = 2;
      break;
    case "air":
      line([-14, -12], [14, -12]);
      line([0, -12], [0, -6]);
      ctx.roundRect(-13, -6, 26, 18, 6);
      textY = 3;
      break;
    case "wheeled":
      ctx.roundRect(-14, -9, 28, 17, 3);
      line([-11, 11], [-6, 11]);
      line([6, 11], [11, 11]);
      break;
    case "tracked":
      ctx.roundRect(-14, -9, 28, 18, 2);
      line([-13, 12], [13, 12]);
      break;
    case "cross":
      line([-10, -10], [10, 10]);
      line([10, -10], [-10, 10]);
      break;
    default:
      ctx.roundRect(-13, -10, 26, 20, 8);
  }
  ctx.stroke();
  if (marker.text) {
    ctx.font = "bold 8px system-ui";
    ctx.textAlign = "center";
    ctx.textBaseline = "middle";
    ctx.fillText(marker.text, 0, textY, 22);
  }
}
