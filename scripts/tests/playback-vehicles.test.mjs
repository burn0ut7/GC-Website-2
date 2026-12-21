import test from "node:test";
import assert from "node:assert/strict";
import { actorAt, buildModel, appendRecords } from "../../dist/playback-model.mjs";
import { vehicleShape, drawVehicle } from "../../dist/playback-vehicles.mjs";
import { drawExplosions } from "../../dist/playback-explosions.mjs";

const spawn = {sequence:1, type:"spawn", timeMs:0, data:{entity:"v", kind:"vehicle",
  position:[0,0,0], anglesDegrees:[0,90,0], faction:"CIV", prefab:"M1025.et"}};
const at = (model, time) => actorAt(model, model.actors.get("v"), time);

const engine = (sequence,timeMs,engineOn) => ({sequence,timeMs,type:"engine-state",data:{entity:"v",engineOn}});

test("engine time advances only between transitions across pages, stops, and backward seeks", () => {
  const model=buildModel([{...spawn,data:{...spawn.data,engineOn:false}},engine(2,150,true)]);
  assert.equal(at(model,100).engineOn,false);
  assert.equal(at(model,150).engineOn,true);
  assert.equal(at(model,650).engineMs,500);
  appendRecords(model,[engine(3,1150,false),engine(4,5150,true)]);
  assert.equal(at(model,1150).engineOn,false);
  assert.equal(at(model,5150).engineMs,1000);
  assert.equal(at(model,5650).engineMs,1500);
  assert.equal(at(model,5650).engineMs,1500);
  assert.equal(at(model,4000).engineMs,1000);
  assert.equal(at(model,650).engineMs,500);
  assert.equal(model.events.length,0);
  assert.equal(model.actors.get("v").positions.length,1);
});

test("running at spawn is supported, motion alone never implies engine state", () => {
  const moving={...spawn,data:{...spawn.data,velocity:[20,0,0]}};
  assert.equal(at(buildModel([moving]),5000).engineOn,null);
  const model=buildModel([{...moving,data:{...moving.data,engineOn:true}}]);
  assert.equal(at(model,5000).engineMs,5000);
  appendRecords(model,[{sequence:3,type:"state",timeMs:6000,data:{entity:"v",position:[1,2,3]}}]);
  assert.equal(at(model,7000).engineOn,null);
  appendRecords(model,[engine(4,8000,true),{sequence:5,type:"death",timeMs:9000,data:{entity:"v"}}]);
  assert.equal(at(model,8100).engineOn,true);
  assert.equal(at(model,9100).engineOn,null);
});

test("only the rotor changes heading, only running ground vehicles emit exhaust", t => {
  if (!globalThis.Path2D) {
    globalThis.Path2D = class {};
    t.after(() => { delete globalThis.Path2D; });
  }
  function render(shape,on,elapsed) {
    const angles=[],puffs=[];
    const ctx=new Proxy({globalAlpha:1,rotate:r=>angles.push(r),arc:(...args)=>puffs.push(args)},
      {get:(obj,key)=>obj[key]??(()=>{})});
    drawVehicle(ctx,[0,0],90,"#abc",{shape},[0],on,elapsed);
    return {angles,puffs};
  }
  for (const shape of ["helicopter","littlebird","cobra","apache","hind"]) {
    const a=render(shape,true,500), b=render(shape,true,1000);
    assert.equal(a.puffs.length,0);
    assert.equal(a.angles[0],Math.PI/2);
    assert.equal(a.angles.at(-1),-Math.PI/2);
    assert.notDeepEqual(a.angles,b.angles);
    assert.deepEqual(b.angles,render(shape,false,1000).angles);
  }
  assert.equal(render("humvee",false,500).puffs.length,0);
  assert.equal(render("humvee",true,500).puffs.length,2);
  assert.notDeepEqual(render("humvee",true,500).puffs,render("humvee",true,1000).puffs);
  assert.equal(render("turret",true,500).puffs.length,0);
});

test("living occupants override the vehicle faction until exit or death, including on rewind", () => {
  const model = buildModel([spawn,
    {sequence:2,type:"spawn",timeMs:0,data:{entity:"p",kind:"player",faction:"US"}},
    {sequence:3,type:"seat",timeMs:100,data:{entity:"p",vehicle:"v"}},
    {sequence:4,type:"seat",timeMs:200,data:{entity:"p",vehicle:""}},
    {sequence:5,type:"seat",timeMs:300,data:{entity:"p",vehicle:"v"}},
    {sequence:6,type:"death",timeMs:400,data:{entity:"p"}},
  ]);
  assert.deepEqual([50,150,250,350,450,120].map(t=>at(model,t).faction),["CIV","US","CIV","US","CIV","US"]);
  assert.equal(actorAt(model,model.actors.get("p"),150).carrier.faction,"US");
});

function snapshot(sequence,timeMs,angles) {
  return {sequence,timeMs,type:"turret-state",data:{entity:"v",available:true,
    turrets:angles.map((angle,slotId)=>({managerId:1,slotId,seatIndex:slotId,compartmentType:2,
      directionAvailable:true,hasWeapon:true,direction:[Math.sin(angle*Math.PI/180),0,Math.cos(angle*Math.PI/180)]}))}};
}
test("world turret angles cross north independently of the chassis, matching seats across snapshots", () => {
  const model=buildModel([spawn,snapshot(2,100,[350,70])]);
  const next=snapshot(3,300,[10,90]);
  next.data.turrets.reverse();
  appendRecords(model,[next,snapshot(4,400,[])]);
  assert.equal(at(model,200).heading,90);
  assert.deepEqual(at(model,200).turrets,[0,80]);
  assert.deepEqual(at(model,400).turrets,[]);
  assert.deepEqual(at(model,50).turrets,[]);
  assert.deepEqual(at(model,100).turrets,[350,70]);
  assert.deepEqual(at(buildModel([spawn,snapshot(2,100,[90]),snapshot(3,5100,[180])]),300).turrets,[90]);
});

test("no extrapolation through gaps or missing directions", () => {
  const model=buildModel([spawn,snapshot(2,100,[30]),snapshot(4,300,[90])]);
  assert.equal(at(model,200).turrets,null);
  const missing=snapshot(5,500,[80]);
  missing.data.turrets[0].directionAvailable=false;
  appendRecords(model,[missing]);
  assert.deepEqual(at(model,500).turrets,[]);
});

test("GC prefab families take priority over misleading editor icons and resource IDs", () => {
  for(const [shape,names] of Object.entries({
    helicopter:["UH1H","GC_AUS_MH60_armed","Mi8MT","Gazelle"],
    cobra:["AH1S","AH-1W","Cobra"], apache:["AH64D","AH-64","Apache"],
    littlebird:["MH6M","AH6M"], hind:["Mi24P","Mi-24V"],
    car:["UAZ469","M151A2"], truck:["M923A1_tanker","Ural4320_tanker"], humvee:["M1025","M1151_armed_BTR"],
    apc:["BTR70"],lav:["LAV25A2","Stryker"],bmp:["BMP1"],bmp2:["GC_ZagoriaBMP2"],bradley:["M2A3"],
    abrams:["M1A1","M1A3"],tank:["T-72A","T90M2"],carrier:["M113"],boat:["RHIB"],bike:["Motorbike"],
  })) for(const name of names)
    assert.equal(vehicleShape({prefab:"{F22AF00000000000}Prefabs/Vehicles/"+name+".et",iconName:"EditableEntity_Vehicle_Offroad"}),shape,name);
  assert.equal(vehicleShape({iconName:"EditableEntity_Vehicle_Helicopter"}),"helicopter");
});

test("canvas rotates the mount relative to a rotated hull", t => {
  if (!globalThis.Path2D) {
    globalThis.Path2D = class {};
    t.after(() => { delete globalThis.Path2D; });
  }
  const rotations=[];
  const ctx=new Proxy({rotate:r=>rotations.push(r)}, {get:(obj,key)=>obj[key]??(()=>{})});
  drawVehicle(ctx,[0,0],90,"#abc",{shape:"humvee"},[0]);
  assert.deepEqual(rotations,[Math.PI/2,-Math.PI/2]);
});

test("unidentified blasts use recorded scale or a point, without labels", () => {
  const events=[3,9,undefined].map(blastRadiusM=>({timeMs:100,data:{position:[1,2],blastRadiusM,visualSize:99}}));
  for (const scale of [.25,4]) {
    const radii=[],labels=[];
    const ctx=new Proxy({globalAlpha:1,createRadialGradient:()=>({addColorStop(){}}),arc:(x,y,r)=>radii.push(r),fillText:t=>labels.push(t)}, {get:(obj,key)=>obj[key]??(()=>{})});
    for(const t of [0,600,1700]) drawExplosions(ctx,events,t,p=>p,scale);
    assert.deepEqual(radii,[3*scale,9*scale]);
    assert.deepEqual(labels,[]);
  }
});

test("linked launches distinguish payloads even when every damage radius is 10 m", () => {
  const launches = [
    {type:"grenade", data:{weaponPrefab:"Rifle_M203.et"}},
    {type:"shot", data:{projectilePrefab:"Ammo/40x46mm_M406_HE.et"}},
    {type:"shot", data:{weaponPrefab:"Mortar_M252.et"}},
    {type:"shot", data:{projectilePrefab:"Missile_AGM-114K.et"}},
    {type:"shot", data:{projectilePrefab:"{AB2B14CD}Ammo/Unknown.et"}},
  ].map((row,i)=>({...row,sequence:i+1,timeMs:10,data:{...row.data,projectileId:String(i)}}));
  const model = buildModel(launches);
  appendRecords(model, launches.map(({data},i)=>({type:"detonation",timeMs:100,sequence:i+6,
    data:{position:[1,0,2],blastRadiusM:10,projectileId:data.projectileId}})));
  const radii=[];
  const ctx={globalAlpha:1,save(){},restore(){},beginPath(){},fill(){},fillRect(){},
    createRadialGradient:()=>({addColorStop(){}}),arc:(x,y,r)=>radii.push(r)};
  drawExplosions(ctx,model.explosions,150,p=>p,2,model.shots);
  assert.deepEqual(radii,[6,14,30,60,20]);
});
