const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict');
class Element{
  constructor(tag){this.style={};this.children=[];this.tagName=tag;this.textContent=''}
  append(el){this.children.push(el)}
  replaceChildren(){this.children=[]}
  setAttribute(){}
}
const elements={},byId=id=>elements[id]??=new Element('div');
const mods=['Core','Lobby','Units','Missions','Workshop'].map(key=>({key,repository:'gc/'+key,branch:key==='Lobby'?'main':'dev',id:'example'}));
const status={agent:'test',steamcmd:true,fullTest:true,jobs:[]},posts=[];
let tick;
let installed={},serverBuilds=[];
const context={document:{getElementById:byId,createElement:tag=>new Element(tag)},setInterval:f=>tick=f,confirm:()=>true,fetch:async(path,init)=>{
 if(init.method==='POST')posts.push(JSON.parse(init.body));
 return {ok:true,text:async()=>JSON.stringify({mods,status,installed,serverBuilds}),json:async()=>({token:'sample'})}
}};
vm.runInNewContext(fs.readFileSync('dist/workshop.js','utf8'),context);
setImmediate(async()=>{
 assert.equal(byId('mods').children.length,5);
 assert.equal(byId('sync').disabled,true);
 assert.equal(byId('scan').disabled,false);
 await byId('scan').onclick();assert.equal(posts[0].action,'scan');
 status.agent='publish';tick();await new Promise(setImmediate);assert.equal(byId('sync').disabled,false);
 await byId('sync').onclick();assert.equal(posts[1].action,'sync');
 await byId('rehearse').onclick();assert.equal(posts[2].action,'rehearse');status.run={state:'running',publish:true,created_at:new Date().toISOString(),detail:'Updating'};
 tick();await new Promise(setImmediate);assert.equal(byId('sync').disabled,true);
 status.run.state='complete';status.jobs=[{mod:'Core',state:'verify'}];
 tick();await new Promise(setImmediate);assert.equal(byId('scan').disabled,true);
 status.agent=null;status.steamcmd=false;status.fullTest=false;status.jobs=[];tick();await new Promise(setImmediate);
 assert.equal(byId('rehearse').disabled,false);
 await byId('rehearse').onclick();assert.equal(posts[3].website,true);assert.equal(posts[3].action,'rehearse');
 status.dispatch=true;tick();await new Promise(setImmediate);assert.equal(byId('rehearse').disabled,true);
 status.run={id:'run',state:'running',publish:true,elapsed:90,created_at:new Date().toISOString(),detail:'Publishing'};
 status.timings={Core:{samples:2,average_seconds:120,last_seconds:110,last_test:35,last_published:new Date().toISOString()}};
 status.jobs=[{mod:'Core',run_id:'run',state:'uploading',elapsed:50,detail:'Uploading',activity:[{at:new Date().toISOString(),message:'Validating scripts'}]},
   {mod:'Units',run_id:'run',state:'draft',notes:''}];
 tick();await new Promise(setImmediate);
 const content=el=>[el.textContent,...el.children.map(content)].join(' ');
 assert.match(content(byId('progress')),/1m 10s remaining/);
 assert.match(content(byId('progress')),/partial estimate/);
 assert.match(content(byId('mods')),/About 2m/);
 assert.match(content(byId('mods')),/Validating scripts/);
 assert.match(content(byId('mods')),/Awaiting first timed publish/);
 status.jobs[0].elapsed=150;tick();await new Promise(setImmediate);
 assert.match(content(byId('progress')),/Taking longer than average/);
 assert.doesNotMatch(content(byId('progress')),/remaining/);
 status.files={offline:true,state:'idle'};status.run=null;status.jobs=[];status.manual={active:null,packages:[{id:'sample-id',built_at:new Date().toISOString(),bytes:500,sha256:'hash',
   revisions:Object.fromEntries(mods.map(m=>[m.key,'0123456789']))}]};
 tick();await new Promise(setImmediate);
 assert.match(content(byId('packages')),/Install on server/);
 const lobby=byId('selection').children[1].children[0];
 lobby.checked=false;lobby.onchange();
 await byId('manual').onclick();assert.equal(posts.at(-1).action,'build-install');
 assert.equal(posts.at(-1).mod,'Core,Units,Missions,Workshop');
 status.lastBuild={id:'new',manual_mods:['Core'],state:'requested',created_at:new Date().toISOString()};
 tick();await new Promise(setImmediate);
 assert.match(content(byId('buildStatus')),/Build queued/);
 Object.assign(status.lastBuild,{state:'running',detail:'Core packing',elapsed:22});
 tick();await new Promise(setImmediate);
 assert.match(content(byId('buildStatus')),/Core packing/);
 Object.assign(status.lastBuild,{state:'failed',detail:'Check dependencies',activity:[{message:'Core validation'},{message:'Check dependencies'}]});
 tick();await new Promise(setImmediate);
 assert.match(content(byId('buildStatus')),/Build failed.*Core validation.*Check dependencies.*earlier attempts/);
 assert.doesNotMatch(content(byId('buildStatus')),/succeeded/);
 Object.assign(status.lastBuild,{state:'complete',id:'sample-id'});
 status.manual.packages[0].build_number=12;
 tick();await new Promise(setImmediate);
 assert.match(content(byId('buildStatus')),/Build 12 saved but not installed/);
 status.files={offline:true,state:'applying',target:'sample-id'};tick();await new Promise(setImmediate);
 assert.match(content(byId('buildStatus')),/Installing build 12/);
 assert.equal(byId('manual').disabled,true);
 status.manual.active='sample-id';tick();await new Promise(setImmediate);
 assert.equal(byId('disable').hidden,false);
 await byId('disable').onclick();assert.equal(posts.at(-1).revision,'sample-id');
 status.manual.active=null;status.files={offline:true,state:'idle'};
 status.jobs=[{mod:'Core',state:'current',version:'1.0.2'},{mod:'Lobby',state:'draft',estimated:true,notes:''}];
 tick();await new Promise(setImmediate);
 assert.match(content(byId('versions')),/Up to date/);
 assert.match(content(byId('versions')),/Needs review/);
 status.run={state:'complete',test_packages:true,detail:'5 awaiting baseline review'};
 status.jobs=mods.map(m=>({mod:m.key,state:'draft',estimated:true,notes:'',run_id:'test'}));
 tick();await new Promise(setImmediate);
 assert.match(byId('recommendation').textContent,/Select a mod marked Needs review/);
 assert.match(byId('run').textContent,/Nothing was published/);
 assert.match(byId('runDetail').textContent,/5 awaiting baseline review/);
 byId('filesMode').onclick();assert.equal(byId('normalPanel').hidden,true);
 assert.equal(byId('filesPanel').hidden,false);
 status.files.installed='sample-id';tick();await new Promise(setImmediate);
 assert.match(content(byId('packages')),/Restore Workshop files/);
 assert.match(content(byId('delivery')),/not confirmed/);
 installed=Object.fromEntries(mods.map(m=>[m.key,'0.0.12']));
 serverBuilds=mods.map(m=>m.key);
 tick();await new Promise(setImmediate);
 assert.match(content(byId('delivery')),/Updater ready/);
 assert.equal(byId('sync').disabled,true);
 console.log('OK: website startup, scan, publish, job gates, timing, partial estimates and overruns');
});
