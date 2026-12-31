const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict');
class Element{
  constructor(tag){this.children=[];this.tagName=tag;this.textContent=''}
  append(el){this.children.push(el)}
  replaceChildren(){this.children=[]}
  setAttribute(){}
}
const elements={},byId=id=>elements[id]??=new Element('div');
const mods=['Core','Lobby','Units','Missions','Workshop'].map(key=>({key,repository:'gc/'+key,branch:'dev',id:'example'}));
const status={agent:'test',steamcmd:true,fullTest:true,jobs:[]},posts=[];
let tick;
const context={document:{getElementById:byId,createElement:tag=>new Element(tag)},setInterval:f=>tick=f,confirm:()=>true,fetch:async(path,init)=>{
 if(init.method==='POST')posts.push(JSON.parse(init.body));
 return {ok:true,text:async()=>JSON.stringify({mods,status}),json:async()=>({token:'sample'})}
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
 console.log('OK: website startup with no manual publisher, five cards, scan, publish, active and unverified gates');
});
