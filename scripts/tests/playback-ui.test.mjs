// In-memory page test. No browser or game connection. All identities and HTTP responses are synthetic.
import {test} from "node:test";
import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
import {createRequire} from "node:module";
import {setTimeout as wait} from "node:timers/promises";
import {pathToFileURL} from "node:url";
const {JSDOM} = createRequire(import.meta.url)("jsdom");
const pkg = process.env.GC_PLAYBACK_PACKAGE;
const page = readFileSync(pkg ? pkg + "/Pages/playback.html" : new URL("../../src/GC.Web/Pages/playback.html",import.meta.url), "utf8");
const entry = pkg ? pathToFileURL(pkg+"/dist/playback.js") : new URL("../../dist/playback.js",import.meta.url);
const record = {recordingId:"match",serverId:"server",missionName:"Two sides",startedAt:1234,missionId:"mission",world:"unknown"};
const tower = {...record, recordingId:"tower", missionName:"Overlapping units"};
const mark = label => ({label,position:[20,0,24],color:-1,size:16,rotation:0});
const layer = (faction, name) => ["map-state",{faction,markers:[mark(name)],shapes:[]}];
const spawn = (entity, faction, x) => ["spawn",{entity,kind:"player",playerIdentity:entity,playerName:entity,position:[x,0,20],faction}];
const rows = [
  [0,...layer("","Shared")],[0,...layer("Blue","Advance")],[0,...layer("Red","Defend")],
  [0,...spawn("Alpha","Blue",10)],[0,...spawn("Bravo","Red",40)],
  [1000,"damage",{entity:"Alpha",attacker:"Bravo",reportedDamage:12,sessionEventSequence:76}],
  [2000,"death",{entity:"Bravo",killer:"Alpha",position:[40,0,20],sessionEventSequence:99}],
  [3000,"map-state",{faction:"Blue",markers:[],shapes:[]}],
  [6000,"death",{entity:"Alpha",position:[10,0,20]}],
].map(([ms,type,data],i)=>({type,data,timeMs:ms+50,sequence:i+1}));
const summary = {fromMs:50,untilMs:7050,durationMs:7000,closed:true,allBatchesPresent:true,status:"complete",
  metadata:{...record,factions:[{key:"Blue",name:"BLUFOR",color:0xff1234ff},{key:"Red",name:"OPFOR",color:0xffdd3422},
    {key:"AI",name:"Non-player",color:0xff123456}]},
  recordCount:rows.length,validatedBatches:3,revisions:[0,1,2],recordTypes:{death:2}};

test("recording link, team buttons, map drawing, timing, inspection, controls and filters work together", async t => {
  const dom=new JSDOM(page, {url:"https://example.test/playback?server=server&recording=match&t=1.5&faction=Blue&terrain=worker",runScripts:"outside-only"});
  const {window}=dom, doc=window.document;
  t.after(()=>window.close());
  window.fetch=async()=>Response.json([]);
  window.eval(readFileSync(new URL("navigation.js",entry),"utf8"));
  const menu=doc.querySelector(".quiet-header .pages-toggle");
  const $=id=>doc.getElementById(id);
  const frames=[], paints=[], labels=[], sizes=[];
  const setGlobal=(key,value)=>{
    const old=Object.getOwnPropertyDescriptor(globalThis,key);
    Object.defineProperty(globalThis,key,{configurable:true,writable:true,value});
    t.after(()=>{ if(old)Object.defineProperty(globalThis,key,old);else delete globalThis[key]; });
  };
  for(const k of ["document","window","location","localStorage","Element","Option","Image","navigator","innerWidth","innerHeight"])
    setGlobal(k,window[k]);
  setGlobal("matchMedia",()=>({matches:false}));
  setGlobal("devicePixelRatio",1);
  setGlobal("ResizeObserver",class {constructor(cb){this.cb=cb;} observe(){sizes.push(this.cb);}});
  setGlobal("requestAnimationFrame",cb=>frames.push(cb));
  let clipboard;
  navigator.clipboard={writeText:async value=>{clipboard=value;}};
  const requests=[];
  const later=Promise.withResolvers();
  setGlobal("fetch",async url=>{
    requests.push(url);
    if (url.includes("/tower/batches/")) return Response.json(rows.slice(3,5).map((r,i)=>({
      ...r, sequence:i+1, data:{...r.data,position:[10,10+i*3,20],anglesDegrees:[0,270,0]}})));
    if (url.endsWith("/tower")) return Response.json({...summary,recordCount:2,revisions:[0],validatedBatches:1});
    if (url.includes("/batches/")) {
      if (url.endsWith("/0")) return Response.json(rows.slice(0,5));
      await later.promise;
      return Response.json(rows.slice(5));
    }
    if (url==="/api/session-data/recordings/server/match")
      return Response.json(summary,{headers:{"X-GC-Playback-Batches":"6"}});
    if (url.startsWith("/api/session-data/recordings?")) return Response.json({recordings:[record,tower],nextOffset:null});
    if (url==="/api/playback/maps") return Response.json([]);
    if (url.endsWith("/hit-locations")) return Response.json({6:"head",7:"rightLeg",9:"head",76:"leftArm",99:"upperTorso"});
    if (url.includes("/players")) return Response.json({players:[],nextAfter:null});
    return new Response(null,{status:403});
  });
  Object.defineProperties($("map"),{clientWidth:{value:1120},clientHeight:{value:740}});
  $("map").getBoundingClientRect=()=>({left:0,top:0,width:1120,height:740});
  doc.querySelector(".review-bar").getBoundingClientRect=()=>({bottom:130});
  doc.querySelector(".transport").getBoundingClientRect=()=>({top:660});
  window.HTMLCanvasElement.prototype.getContext=function(){
    const stack=[];
    return new Proxy({canvas:this,globalAlpha:1,getTransform:()=>({a:1}),measureText:s=>({width:s.length*7}),
      save(){stack.push(this.globalAlpha);},restore(){this.globalAlpha=stack.pop();},
      fill(){paints.push([this.fillStyle,this.globalAlpha]);},fillText(text){labels.push(text);}},
      {get:(o,k)=>o[k]??(()=>{})});
  };
  await import(entry.href);
  assert.ok(menu.querySelector("svg path"));
  assert.equal(menu.getAttribute("aria-label"),"Explore");
  assert.equal(doc.querySelector("body > .quiet-header"),null);
  assert.equal(doc.querySelector(".review-tools .pages-toggle"),menu);
  menu.click();
  assert.equal($("sitePages").hidden,false);
  assert.equal($("sitePages").querySelector('a[href="/"]').textContent,"Home");
  assert.ok($("sitePages").querySelector('a[href="/aar"]'));
  menu.dispatchEvent(new window.KeyboardEvent("keydown",{key:"Escape",bubbles:true}));
  assert.equal($("sitePages").hidden,true);
  for(let n=0;n<100 && $("play").disabled;n++)await wait(5);
  assert.equal($("play").disabled,false);
  assert.equal($("calendarToggle").disabled,false);
  assert.equal($("openExport").disabled,true);
  assert.match($("status").textContent,/Loading shared moment/);
  assert.equal($("timeline").valueAsNumber,50);
  assert.ok(requests.some(u=>u.endsWith("/batches/1?count=2")));
  later.resolve();
  for(let n=0;n<100 && !$("status").textContent.includes("fully loaded");n++)await wait(5);
  assert.match($("status").textContent,/fully loaded/);
  assert.equal(requests.filter(u=>u.includes("/batches/")).length,2);
  sizes.forEach(cb=>cb());
  let ms=performance.now();
  function frame(){paints.length=labels.length=0;frames.shift()(ms+=100);}
  frame();
  assert.equal($("timeline").valueAsNumber,1550);
  const flags=$("teamFocus").querySelectorAll("button");
  assert.equal(flags.length,3);
  assert.ok([...flags].every(b=>b.querySelector("svg") && b.getAttribute("aria-label")));
  assert.equal(flags[1].getAttribute("aria-pressed"),"true");
  assert.ok(labels.includes("Advance") && !labels.includes("Defend"));
  assert.deepEqual(paints,[["#a4ada5",.7],["#1234ff",1]]);
  flags[2].click();frame();
  assert.ok(labels.includes("Defend") && !labels.includes("Advance"));
  assert.deepEqual(paints,[["#a4ada5",.7],["#dd3422",1]]);
  assert.equal($("mapFaction").value,"Red");
  assert.equal($("actors").childElementCount,0);
  assert.equal($("events").childElementCount,0);
  $("shareMoment").click();
  assert.equal(new URL(clipboard).searchParams.get("faction"),"Red");
  assert.equal(new URL(clipboard).searchParams.get("t"),"1.5");
  flags[2].click();frame();
  assert.equal($("mapFaction").value,"@all");
  assert.ok(labels.includes("Advance") && labels.includes("Defend"));
  $("mapFaction").value="Blue";
  $("mapFaction").dispatchEvent(new window.Event("change",{bubbles:true}));frame();
  assert.ok(labels.includes("Advance") && !labels.includes("Defend"));
  assert.equal(flags[0].getAttribute("aria-pressed"),"false");
  assert.equal(paints.filter(([color])=>color==="#a4ada5").length,0);
  flags[0].click();frame();
  assert.equal($("mapFaction").value,"@all");
  assert.equal($("timelineCheckpoints").childElementCount,3);
  $("nextMoment").click();frame();
  assert.equal($("timeline").valueAsNumber,2050);
  assert.match($("unitName").textContent,/Bravo/);
  assert.match($("unitEvent").textContent,/Alpha killed Bravo · Upper torso/);
  assert.match($("unitCombatEvents").textContent,/Killed by Alpha · Upper torso/);
  assert.match($("timelineCheckpoints").querySelector(".kill").getAttribute("aria-label"),/Upper torso/);
  $("timelineCheckpoints").querySelector(".kill").click();frame();
  assert.match($("unitName").textContent,/Alpha/);
  assert.equal(flags[2].lastChild.textContent,"0");
  $("nextMoment").click();
  assert.equal($("timeline").valueAsNumber,6050);
  assert.match($("unitEvent").textContent,/Alpha died$/);
  assert.ok(!$("unitEvent").textContent.includes("Head"));
  assert.match($("unitCombatEvents").textContent,/Killed Bravo · Upper torso/);
  assert.equal(requests.filter(r=>r.endsWith("/hit-locations")).length,1);
  $("previousMoment").click();
  assert.equal($("timeline").valueAsNumber,2050);
  const drawer=id=>doc.querySelector('[data-drawer][aria-controls="'+id+'"]');
  drawer("activityPanel").click();
  assert.equal($("events").childElementCount,2);
  assert.match($("events").firstElementChild.textContent,/Upper torso/);
  assert.match($("events").lastElementChild.textContent,/Left arm/);
  $("events").lastElementChild.click();frame();
  assert.equal($("timeline").valueAsNumber,1050);
  assert.equal($("selection").hidden,false);
  assert.match($("unitName").textContent,/Alpha/);
  assert.match($("eventData").textContent,/reportedDamage/);
  $("unitCombatKind").value="received";$("unitCombatKind").onchange();
  assert.match($("unitCombatEvents").textContent,/Hit by Bravo · Left arm/);
  $("unitCombatEvents").firstElementChild.click();frame();
  assert.equal($("timeline").valueAsNumber,1050);
  drawer("rosterPanel").click();
  assert.ok($("activityPanel").hidden);
  assert.equal($("actors").childElementCount,2);
  $("search").value="Bravo";$("search").oninput();
  assert.equal($("actors").firstElementChild.hidden,true);
  $("actors").lastElementChild.querySelector("button").click();
  assert.equal($("followUnit").getAttribute("aria-pressed"),"true");
  $("followUnit").click();
  assert.equal($("followUnit").getAttribute("aria-pressed"),"false");
  $("clearUnit").click();
  assert.equal($("selection").hidden,true);
  $("none").click();frame();assert.equal(paints.length,0);
  $("all").click();frame();assert.equal(paints.length,2);
  drawer("filterPanel").click();
  $("annotations").click();frame();assert.ok(!labels.includes("Advance"));
  flags[1].click();frame();assert.ok(labels.includes("Advance"));
  $("timeline").value=3500;$("timeline").oninput({target:$("timeline")});frame();
  assert.equal($("mapCoverage").textContent.startsWith("0 markers"),true);
  $("resetFilters").click();frame();
  assert.equal($("search").value,"");
  assert.equal(flags[0].getAttribute("aria-pressed"),"true");
  $("filterPanel").querySelector("[data-close-drawer]").click();
  assert.equal(doc.querySelectorAll(".drawer:not([hidden])").length,0);
  $("rewind").click();assert.equal($("timeline").valueAsNumber,50);
  $("forward").click();assert.equal($("timeline").valueAsNumber,5050);
  $("play").click();frame();frame();$("play").click();
  assert.ok($("timeline").valueAsNumber > 5050);
  assert.equal($("play").getAttribute("aria-label"),"Play");
  doc.activeElement.blur();
  $("play").click();
  ms+=4000;frame();
  assert.equal(doc.querySelector(".transport").inert,true);
  assert.equal(doc.querySelector(".review-bar").inert,true);
  doc.dispatchEvent(new window.Event("pointermove"));
  assert.equal(doc.querySelector(".review-bar").inert,false);
  $("play").click();
  doc.dispatchEvent(new window.KeyboardEvent("keydown",{key:"ArrowLeft"}));
  assert.ok($("timeline").valueAsNumber < 1050);
  doc.dispatchEvent(new window.KeyboardEvent("keydown",{key:"]"}));
  assert.equal($("timeline").valueAsNumber,2050);
  drawer("infoPanel").click();
  doc.dispatchEvent(new window.KeyboardEvent("keydown",{key:"Escape"}));
  assert.ok($("infoPanel").hidden);
  $("recording").value="1";
  await $("recording").onchange({target:$("recording")});
  frame();
  assert.equal($("selection").hidden,true);
  assert.equal($("teamFocus").firstElementChild.getAttribute("aria-pressed"),"true");
  assert.equal($("timelineCheckpoints").childElementCount,0);
  assert.equal($("mapFaction").disabled,true);
  drawer("rosterPanel").click();
  $("actors").firstElementChild.querySelector("button").click();frame();
  assert.equal($("unitStack").hidden,false);
  assert.match($("stackPosition").textContent,/2 of 2/);
  assert.match($("unitDetails").textContent,/Elevation 10.0 m · Heading 270°/);
  $("nextUnit").click();frame();
  assert.match($("unitName").textContent,/Bravo/);
  assert.match($("unitDetails").textContent,/Elevation 13.0 m/);
  assert.match($("stackPosition").textContent,/1 of 2/);
  $("previousUnit").click();frame();
  assert.match($("unitName").textContent,/Alpha/);
  $("actors").lastElementChild.querySelector("input").click();frame();
  assert.equal($("unitStack").hidden,true);
  for(const button of doc.querySelectorAll("main button, dialog button")) {
    if (button.matches("[data-day], .timeline-checkpoint")) continue;
    assert.ok(button.querySelector('svg path[d]:not([d="undefined"])'),button.outerHTML);
    assert.ok(button.getAttribute("aria-label") || button.textContent.trim(),button.outerHTML);
  }
  assert.equal(doc.querySelectorAll("main [id]").length,new Set([...doc.querySelectorAll("main [id]")].map(x=>x.id)).size);
});
