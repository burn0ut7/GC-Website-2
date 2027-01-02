const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict');
// Exercise the exact read-only rollout check embedded in the signed workflow.
{
  const workflow=fs.readFileSync('.github/workflows/site-operations.yml','utf8').replaceAll('\r','');
  const program=workflow.split('stalled_lobby_check() {')[1].split("node -e '")[1].split("\n            '")[0];
  function safe(change={},server={},patch={}){
    const job={mod:'Lobby',state:'packing',upload_phase:'waiting',recovery_mode:'confirm',stop_requested:false,upload_attempt:5,
      target_version:'1.0.35',processing_until:null,detail:'Waiting for Workshop to confirm v1.0.35. Checking again in 30 seconds.',
      updated_at:new Date(),attempt_deadline:new Date(Date.now()+1200000),build_directory:'b'.repeat(32),...change};
    const snapshot={version:'1.0.0+4f44a81263df267ca378247a28c25c6d77f1dc27',database:'ready',workshopBusy:true,
      workshopPublisher:{run:{publish:true,test_packages:false,state:'running'},server_stopped:true,mods:[job],...server},...patch};
    const rejected={};
    let seen='';
    try {
      vm.runInNewContext(program,{require:()=>({readFileSync:()=>JSON.stringify(snapshot)}),
        process:{exit:()=>{throw rejected}},console:{log:message=>{seen=message}}});
    } catch(e){if(e!==rejected)throw e}
    return seen.length>0;
  }
  assert.equal(safe(),true);
  for(const change of [{state:'uploading'},{upload_phase:'sending'},{recovery_mode:''},{stop_requested:true},
      {attempt_deadline:new Date(Date.now()+300000)},{detail:'Building'},{mod:'Core'},{updated_at:new Date(0)},{processing_until:new Date()}])
    assert.equal(safe(change),false);
  assert.equal(safe({},{server_stopped:false}),false);
  assert.equal(safe({},{},{version:'other'}),false);
  console.log('Verified only the old, passive Lobby confirmation state qualifies for the repair window.');
}
const html=fs.readFileSync('src/GC.Web/Pages/workshop.html','utf8');
assert.doesNotMatch(html,/build and install|server files|\.zip|manual distribution/i);
class Element {
  constructor(tag){this.children=[];this.tagName=tag;this.textContent=''}
  append(el){this.children.push(el)}
  replaceChildren(){this.children=[]}
  setAttribute(key,value){this[key]=value}
}
const elements={},byId=id=>{
  assert.ok(html.includes('id="'+id+'"'),'missing markup for '+id);
  return elements[id]??=new Element('div');
};
const all=el=>[el,...el.children.flatMap(all)];
const text=id=>all(byId(id)).map(e=>e.textContent).join(' ');
const button=(id,label)=>all(byId(id)).find(e=>e.tagName==='button' && e.textContent===label);
const mods=['Core','Lobby','Units','Missions','Workshop'].map(key=>({key,repository:'gc/'+key,branch:key==='Lobby'?'main':'dev',id:'example'}));
const status={agent:'test',steamcmd:true,fullTest:true,jobs:[]},posts=[],confirmations=[];
const installed={Core:'1.0.2'};
let tick,allow=true,code=200;
const context={document:{getElementById:byId,createElement:tag=>new Element(tag)},setInterval:f=>tick=f,confirm:s=>{confirmations.push(s);return allow},fetch:async(path,init)=>{
  if(init.method==='POST'){
    assert.equal(init.headers['X-CSRF-TOKEN'],'sample');
    posts.push(JSON.parse(init.body));
    return {ok:code===200,status:code};
  }
  return {ok:true,text:async()=>JSON.stringify({mods,status,installed}),json:async()=>({token:'sample'})};
}};
vm.runInNewContext(fs.readFileSync('dist/workshop.js','utf8'),context);
const redraw=async()=>{tick();await new Promise(setImmediate);assert.equal(byId('notice').textContent,'')};
(async()=>{
  await new Promise(setImmediate);
  assert.equal(byId('mods').children.length,5);
  assert.equal(byId('sync').disabled,true);
  assert.equal(byId('scan').disabled,false);
  await byId('scan').onclick();assert.equal(posts.at(-1).action,'scan');
  status.agent=null;await redraw();
  assert.equal(byId('sync').disabled,false);
  await byId('sync').onclick();assert.equal(posts.at(-1).action,'sync');
  await byId('rehearse').onclick();assert.equal(posts.at(-1).action,'rehearse');
  assert.equal(posts.at(-1).website,true);
  status.jobs=mods.map(({key},i)=>({id:'sample-'+i,mod:key,state:'draft',run_id:'scan',estimated:true,
    notes:'Update '+key,revision:'a'.repeat(40),version:'1.0.3'}));
  await redraw();
  assert.match(text('versions'),/1.0.2.*1.0.3.*Needs review/);
  const fields=all(byId('mods')).filter(e=>e.tagName==='textarea');
  fields[0].value='Reviewed Core';fields[0].oninput();
  const picks=all(byId('versions')).filter(e=>e.type==='checkbox');
  assert.equal(picks.length,5);
  picks[0].checked=true;picks[0].onchange();
  assert.equal(byId('all-drafts').indeterminate,true);
  assert.equal(byId('selected').textContent,'Publish selected (1)');
  byId('all-drafts').checked=true;byId('all-drafts').onchange();
  assert.ok(picks.every(p=>p.checked));
  assert.equal(byId('all-drafts').indeterminate,false);
  assert.equal(byId('sync').hidden,true);
  assert.equal(byId('selected').textContent,'Publish selected (5)');
  allow=false;await byId('selected').onclick();assert.equal(posts.length,3);
  allow=true;await byId('selected').onclick();
  assert.match(confirmations.at(-1),/unconfirmed baseline/);
  const request=posts.at(-1);
  assert.equal(request.action,'selected');
  assert.equal(request.selection.length,5);
  assert.equal(request.selection[0].notes,'Reviewed Core');
  assert.equal(request.selection[4].revision,'a'.repeat(40));
  status.run={state:'running',publish:true,elapsed:525,created_at:new Date().toISOString(),detail:'Publishing independently'};
  for(const j of status.jobs) Object.assign(j,{state:'uploading',upload_attempt:2,elapsed:128,detail:'Upload in progress'});
  await redraw();
  status.jobs[0].build_directory='b'.repeat(32);
  await redraw();
  assert.ok(text('mods').includes('%LOCALAPPDATA%\\GC Workshop\\Core\\'+'b'.repeat(32)+'\\addon\\addon.gproj'));
  status.jobs[0].upload_phase='sending';
  for(const j of status.jobs.slice(1))j.upload_phase='queued';
  await redraw();
  assert.match(text('progress'),/1 uploading.*4 in queue/);
  assert.equal(all(byId('versions')).filter(e=>e.textContent==='In queue').length,4);
  assert.equal(byId('scan').disabled,true);
  assert.equal(byId('sync').disabled,true);
  assert.equal(all(byId('versions')).filter(e=>e.textContent==='Stop retries').length,5);
  status.jobs[0].attempt_deadline=new Date(Date.now()+1800000).toISOString();
  await redraw();
  assert.match(text('versions'),/If unconfirmed by .*restart from the approved files/);
  Object.assign(status.jobs[0],{recovery_mode:'confirm',upload_evidence:'L12 Files sent. Waiting for Workshop processing.'});
  await redraw();
  assert.match(text('versions'),/Waiting for Workshop/);
  Object.assign(status.jobs[0],{recovery_mode:'',upload_evidence:''});
  Object.assign(status.jobs[0],{state:'queued',retry_at:new Date().toISOString(),upload_phase:'waiting',detail:'Restart 1 in 30 seconds.'});
  await redraw();
  assert.match(text('versions'),/Restart scheduled.*Restart at.*Stop retries/);
  status.jobs[0].state='uploading';
  status.jobs[4].upload_phase='sending';
  Object.assign(status.jobs[0],{upload_phase:'waiting',retry_at:new Date().toISOString(),detail:'Workshop request timed out.'});
  Object.assign(status.jobs[1],{state:'failed',detail:'Check contributor permissions.'});
  status.jobs[2].state='published';status.jobs[3].state='verify';
  await redraw();
  assert.match(text('progress'),/1 uploading.*1 waiting/);
  assert.match(text('versions'),/timed out.*Next check at.*#2.*permissions.*Up to date.*Verify upload/);
  await button('versions','Stop retries').onclick();
  assert.equal(posts.at(-1).action,'stop');assert.equal(posts.at(-1).id,'sample-0');
  status.jobs[0].stop_requested=true;await redraw();
  assert.match(text('versions'),/Stopping retries/);
  await button('versions','Recheck').onclick();
  assert.equal(posts.at(-1).action,'recheck');assert.equal(posts.at(-1).id,'sample-3');
  Object.assign(status.jobs[3],{stop_requested:true,target_version:'1.0.4',recovery_mode:''});
  await redraw();
  assert.match(text('versions'),/Retries stopped.*Resume retries/);
  await button('versions','Resume retries').onclick();
  assert.equal(posts.at(-1).action,'resume');assert.equal(posts.at(-1).id,'sample-3');
  assert.equal(posts.at(-1).revision,'a'.repeat(40));
  status.jobs[3].stop_requested=false;
  status.run.state='failed';status.jobs[0].state='verify';status.jobs[4].state='published';
  Object.assign(status.jobs[1],{detail:'GitHub changed. Prepare again.'});
  await redraw();
  assert.equal(byId('sync').disabled,false);
  assert.equal(byId('rehearse').disabled,true);
  assert.match(text('recommendation'),/refresh old drafts/);
  code=409;
  await byId('sync').onclick();assert.match(text('notice'),/Refresh/);
  console.log('Workshop page verified selection, progress, retry control, rejection and recheck.');
})().catch(error=>{console.error(error);process.exitCode=1});
