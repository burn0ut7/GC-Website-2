import {test} from "node:test";
import assert from "node:assert/strict";
import {buildModel, appendRecords, actorAt, shotAt, shotsAtTime, bounds} from "../../dist/playback-model.mjs";
import {focusedMap, playerCounts, unitEmphasis, momentLink, readMoment, overlappingUnits, pickUnit} from "../../dist/playback-focus.mjs";
import {activityBins, adjacentMoment} from "../../dist/playback-timeline.mjs";
import {combatCheckpoints} from "../../dist/playback-checkpoints.mjs";
import {labelRows, placeName, nameColor} from "../../dist/playback-labels.mjs";
import {actorIcon} from "../../dist/playback-icons.mjs";
import {markerIcon} from "../../dist/playback-marker-icons.mjs";
import {readFileSync,existsSync} from "node:fs";

const row = (sequence, timeMs, type, data) => ({sequence, timeMs, type, data});
const spawn = (n, entity, faction, kind = "player", playerIdentity = "") =>
  row(n, 0, "spawn", {entity, faction, kind, playerIdentity, position:[10,0,20]});
const snapshot = (n, timeMs, faction, ...labels) => row(n, timeMs, "map-state",
  {faction, markers:labels.map(label => ({label})), shapes:[]});

test("only recorded human sides get flags, including late ownership and legacy player spawns", () => {
  const model = buildModel([
    spawn(1,"p","West","player","id-1"), spawn(2,"a","East","ai"),
    spawn(3,"v","Empty","vehicle"), spawn(4,"x","","player"), spawn(5,"s","Observer","spectator","spectator"),
    snapshot(6,0,"Unused","hidden"),
  ]);
  assert.deepEqual([...model.playerFactions],["West"]);
  appendRecords(model,[
    row(7,1000,"ownership",{entity:"a",playerIdentity:"id-2"}),
    row(8,1500,"appearance",{entity:"p",faction:"East"}),
    row(9,1600,"ownership",{entity:"a",playerIdentity:""}),
    row(10,1700,"appearance",{entity:"a",faction:"AI"}),
    row(11,1800,"death",{entity:"p"}),
    {...spawn(12,"replacement","West"),timeMs:2000},
  ]);
  assert.deepEqual([...model.playerFactions],["West","East"]);
  const counts = t => Object.fromEntries(playerCounts(model,t));
  assert.deepEqual(counts(1550),{East:2});
  assert.deepEqual(counts(1650),{East:1});
  assert.deepEqual(counts(1900),{});
  assert.deepEqual(counts(2000),{West:1});
  assert.deepEqual(counts(1010),{West:1,East:1});
  assert.deepEqual(counts(0),{West:1});
  assert.equal(actorAt(model,model.actors.get("a"),1650).kind,"player");
  assert.equal(actorAt(model,model.actors.get("a"),1650).human,false);
});

test("team counts respect opening observations, duplicate owners, death, despawn and reverse seeks", () => {
  const model=buildModel([
    {...spawn(1,"early","Blue","player","p"),timeMs:30},
    {...spawn(2,"swap","Blue","player","p"),timeMs:900},
    row(3,1000,"despawn",{entity:"early"}),row(4,1400,"death",{entity:"swap"}),
  ],[],0);
  for(const t of [0,30,900,1200,1400,0]) assert.equal(playerCounts(model,t).get("Blue")??0,t>=1400?0:1);
});

test("an assigned slot is a fallback only until the character's own faction is known", () => {
  const unit=spawn(1,"a","","player","p");
  unit.data.slotFaction="West";
  const model=buildModel([unit,row(2,1500,"appearance",{entity:"a",faction:"East"})]);
  assert.deepEqual([...model.playerFactions],["West","East"]);
  assert.deepEqual([...playerCounts(model,500)],[["West",1]]);
  assert.deepEqual([...playerCounts(model,2000)],[["East",1]]);
});

test("team maps never leak other drawings, respect erasures and fall back to shared only", () => {
  const model=buildModel([
    snapshot(1,0,"","public"),snapshot(2,50,"West","public","orders"),
    snapshot(3,2000,"East","public","attack"),snapshot(4,3000,"West"),
  ],[],0);
  const labels=(team,t,layer="@all")=>focusedMap(model,team,layer,t)?.markers.map(x=>x.label);
  assert.deepEqual(labels("East",100),["public"]);
  assert.deepEqual(labels(null,100,"East"),["public"]);
  assert.deepEqual(labels(null,2200),["public","orders","attack"]);
  assert.deepEqual(labels("East",2200),["public","attack"]);
  assert.deepEqual(labels("West",3000),[]);
  assert.deepEqual(labels("West",2200),["public","orders"]);
  assert.deepEqual(labels(null,2200,"East"),["public","attack"]);
  assert.equal(focusedMap(buildModel([snapshot(1,0,"East","private")]),"West","@all",0),null);
});

test("focus follows affiliation and crew at the playhead without excluding opponents", () => {
  const model=buildModel([spawn(1,"v","Civilian","vehicle"),spawn(2,"p","Blue"),
    row(3,300,"seat",{entity:"p",vehicle:"v"}),row(4,700,"appearance",{entity:"p",faction:"Red"}),
    row(5,1000,"death",{entity:"p"})]);
  const style=(id,t,key)=>unitEmphasis(actorAt(model,model.actors.get(id),t),key);
  assert.equal(style("v",500,"Blue"),"highlight");
  assert.equal(style("p",800,"Blue"),"muted");
  assert.equal(style("v",800,"Blue"),"muted");
  assert.equal(style("v",1000,"Red"),"muted");
  assert.equal(style("p",500,"Blue"),"highlight");
  assert.equal(style("p",500,null),"normal");
});

test("motion samples keep yaw, position, stance and bounds without copying full actor history", () => {
  const model=buildModel([spawn(1,"p","US"),row(2,20,"equipment",{entity:"p",weaponPrefab:"M16.et"})]);
  const actor=model.actors.get("p");
  appendRecords(model,Array.from({length:1000},(_,i)=>row(i+3,100*(i+1),"state",{
    entity:"p",position:[10+i,0,25],anglesDegrees:[0,i,0],stance:i<500?0:2,
  })));
  assert.equal(actor.states.length,4);
  assert.equal(actor.positions.length,1001);
  assert.deepEqual(bounds(model),[-20,-10,1039,55]);
  for(const [t,stance] of [[50100,2],[50050,0],[100000,2],[150,0]]) {
    const state=actorAt(model,actor,t);
    assert.equal(state.data.stance,stance);
    assert.equal(state.data.weaponPrefab,"M16.et");
    assert.equal(state.heading,(t/100-1)%360);
    assert.equal(state.position[0],9+t/100);
  }
});

test("bounded shot lookup agrees with a full scan across delayed contacts, grenade TTL and rewind", () => {
  const model=buildModel([spawn(1,"p","A")]);
  const shot=(n,t,id,type="shot")=>row(n,t,type,{entity:"p",projectileId:id,origin:[0,0,0],velocity:[800,0,0]});
  const hit=(n,t,id,x)=>row(n,t,"impact",{projectileId:id,position:[x,0,0]});
  appendRecords(model,[shot(2,20,"a"),shot(3,40,"g","grenade"),hit(4,50,"b",350),shot(5,60,"b")]);
  appendRecords(model,[hit(6,500,"a",500),hit(7,510,"a",1020),hit(8,7200,"g",170)]);
  const draw=(tracks,time)=>Array.from(tracks,x=>shotAt(x,time)).filter(Boolean);
  for (const t of [10200,10200.1,8040,680,80,90,35,600,1210,1500,50000,0])
    assert.deepEqual(draw(shotsAtTime(model,t),t),draw(model.shots.values(),t));
  assert.equal([...shotsAtTime(model,80000)].length,0);
});

test("checkpoints skip coincident events in both directions and combat density is incremental", () => {
  const model=buildModel([spawn(1,"p","A"),spawn(2,"q","B"),row(3,300,"death",{entity:"q",killer:"p"}),
    row(4,660,"death",{entity:"p"}),row(5,850,"impact",{position:[1,1,1]})]);
  const points=combatCheckpoints(model);
  assert.deepEqual(points.map(p=>p.timeMs),[300,300,660]);
  assert.equal(adjacentMoment(points,300,1),660);
  assert.equal(adjacentMoment(points,300,-1),undefined);
  assert.equal(adjacentMoment(points,660,-1),300);
  assert.equal(adjacentMoment(points,661,-1),660);
  const counts=activityBins(0,1000);
  counts.append(model.events);counts.append(model.events);
  assert.equal(counts.bins[0],2);
  appendRecords(model,[row(6,1000,"detonation",{position:[1,1,1]})]);
  counts.append(model.events);
  assert.equal(counts.bins[0],3);
  assert.ok(counts.path());
  assert.equal(activityBins(0,1e9).bins.length,480);
});

test("share links preserve only the recording, relative time, faction and a finite camera", () => {
  const link=momentLink("https://example.test/other?x=1",{serverId:"a",recordingId:"b"},15123,"A / B",{x:45,z:10,scale:.25});
  const url=new URL(link);
  assert.equal(url.pathname,"/playback");
  assert.equal(url.searchParams.get("server"),"a");
  assert.equal(url.searchParams.has("x"),false);
  const read=params=>readMoment(params,{fromMs:1000,untilMs:17000});
  assert.deepEqual(read(url.searchParams),{time:16123,focus:"A / B",view:{x:45,z:10,scale:.25}});
  assert.equal(read(new URLSearchParams("t=-5")),null);
  assert.equal(read(new URLSearchParams("t=NaN")),null);
  assert.equal(read(new URLSearchParams("t=1000&view=1,2,999")).time,17000);
  assert.equal(read(new URLSearchParams("t=3&view=1,2,0")).view,null);
  assert.equal(read(new URLSearchParams("t=3&view=1,,1")).view,null);
  assert.equal(read(new URLSearchParams("t=3&view=1,2,3,4")).view,null);
  assert.equal(read(new URLSearchParams("t=3&view=1,2,0.008")).view.scale,.008);
});

test("label collisions respect priority even across spatial bands",()=>{
  const claim=labelRows();
  assert.ok(claim([10,15,35,26]));
  assert.equal(claim([34,22,90,35]),false);
  assert.ok(claim([36,16,120,19]));
  assert.ok(claim([5,26,22,30]));
});

test("place names beside symbols without covering them or clipping them at the right edge",()=>{
  const claim=labelRows();
  claim([100,10,120,30],true);
  claim([110,12,137,30],true);
  assert.equal(placeName(claim,[84,20],10,30,12,200,false).x,44);
  assert.equal(placeName(claim,[84,20],10,30,12,200,false),null);
  assert.equal(placeName(claim,[84,20],10,30,12,200,true).x,94);
  assert.equal(placeName(claim,[184,20],10,30,12,200,false).x,144);
  assert.equal(nameColor("#000000"),"#9e9e9e");
  assert.equal(nameColor("#ffffff"),"#ffffff");
});

test("overlap selection honors the top drawn marker, labels, elevation and exact symbol footprint",()=>{
  const hit=(id,x,elevation)=>({id,p:[x,50],showIcon:true,hitRadius:9,radius:6,elevation});
  const hits=[hit("lower",25,11),hit("upper",25,18),hit("other",35,15),hit("far",50,42),
    {...hit("label",25,27),showIcon:false,labelBounds:[56,45,81,55]}];
  assert.equal(pickUnit(hits,25,50).id,"upper");
  assert.equal(pickUnit(hits,26,49).id,"upper");
  assert.equal(pickUnit(hits,58,50).id,"label");
  assert.equal(pickUnit(hits,12,50),undefined);
  assert.deepEqual(overlappingUnits(hits,"lower"),["upper","other","lower"]);
  assert.deepEqual(overlappingUnits(hits,"label"),[]);
  assert.deepEqual(overlappingUnits(hits,"missing"),[]);
});

test("compact replay IDs resolve the same packaged artwork as the roster and event briefing",()=>{
  const roster=readFileSync(new URL("../../dist/roster-metadata.en.json",import.meta.url),"utf8");
  const known=new Set();
  for(const [,id,path] of roster.matchAll(/\{([0-9A-F]{16})\}(UI\/Textures\/Editor\/EditableEntities\/Characters\/\w+\.edds)/g)){
    if(known.has(id) || !actorIcon({iconResource:path}))continue;
    known.add(id);
    const icon=actorIcon({iconResource:id});
    assert.deepEqual(icon,actorIcon({iconResource:path}));
    assert.ok(existsSync(new URL("../../dist"+icon.url,import.meta.url)));
  }
  assert.ok(known.size>=14);
  const role=actorIcon({iconResource:"{ee0b4cdea86fc24a}",iconName:"EditableEntity_Character_Medic"});
  assert.match(role.url,/loadout-.*Medic\.png$/);
  const group=markerIcon({iconResource:"1228936E5DB30403",iconName:"recon"});
  assert.equal(group.url,"/icons/groups/Blufor/recon.png");
  assert.ok(group.fullColor);
  assert.equal(markerIcon({iconResource:"{e23427cac80da8b7}",iconName:"arrow-large"}).url,"/icons/reforger/map-arrow-large.png");
  assert.equal(markerIcon({iconResource:"1228936E5DB30403",iconName:"../recon"}),null);
  assert.equal(actorIcon({iconResource:"https://example.test/other.png"}),null);
});
