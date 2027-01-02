import {test} from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {createRequire} from 'node:module';
import {bestPoint,nearest} from '../../dist/admin-timeline.mjs';
const {JSDOM}=createRequire(import.meta.url)('jsdom');
const html=readFileSync(new URL('../../src/GC.Web/Pages/admin.html',import.meta.url),'utf8');
const server='10368f3e-6c9e-4433-b3e5-26b6afaca7ec',session='38d566a8-e2f8-4359-ba32-320a4fc5b342';
const mission='11111111-1111-1111-1111-111111111111',id='22222222-2222-2222-2222-222222222222';
const start=1798671600;
const run={name:'Operation Aspen',status:'completed',server,session,mission,start,end:start+3600,recording:id,
  fps:38.5,min:12,low:3,frame:605,players:28,seconds:28000,ai:42,map:'Everon',samples:200};
const other={...run,session:id,name:'Harbor Run',frame:null,min:50,low:0,mission:null};
const overview={from:start-172800,until:start+432000,sessions:[run,other],uniquePlayers:34,intake:{issues:1},
  host:{server,at:new Date(),started:new Date(),players:22,limit:60,phase:'GAME',mission:run.name}};
const report={session:run,frames:[{at:21.3,maxMs:160,fps:32,errors:1,warnings:2},{at:100.2,maxMs:605,fps:12,errors:3,warnings:1}],
  history:[{from:0,at:60,fps:40,samples:5},{from:60,at:120,fps:34,samples:5,low:1}],
  phases:[{at:10,name:'GAME'}],dropped:0,eventOffset:3};
const player={name:'Raven',identity:'raven-44',account:id,seconds:900,sessions:1,kills:3,friendly:1};
const account={id,name:'Raven',status:'active',revision:'17',discord:'99',player:player.identity,creator:id,created_at:new Date()};
const post={id,title:'<img src="invalid">',name:player.name,status:'visible',provider:'discord',kind:'video',revision:'44',files:2,account:id,mission};
const events={origin:start,offset:3,items:[{sessionSeconds:96,type:'shot',actor:'raven-44',actorName:'Raven',sequence:90}]};
const base='/api/admin/workspace/';
const tick=()=>new Promise(resolve=>setImmediate(resolve));
async function until(test){
  for(let i=0;i<200;++i){if(test())return;await new Promise(r=>setTimeout(r,2));}
  assert.fail('Workspace did not settle. '+document.getElementById('workspace')?.textContent.slice(0,300));
}
let version=0;
async function boot(t,query='',intercept=()=>null,mode='admin'){
  const {window:w}=new JSDOM(html,{url:'https://example.org/admin'+query});
  const d=w.document,calls=[];
  d.querySelector('main.admin').dataset.access=mode;
  const $=selector=>d.querySelector(selector),all=selector=>[...d.querySelectorAll(selector)];
  w.scrollTo=()=>{};
  w.HTMLDialogElement.prototype.showModal=function(){this.open=true;};
  w.HTMLDialogElement.prototype.close=function(){this.open=false;this.dispatchEvent(new w.Event('close'));};
  const fetch=async (input,options={})=>{
    const url=new URL(input,w.location),path=url.pathname;
    calls.push({url,options});
    const custom=intercept(url,options);
    if(custom)return custom;
    if(path==='/api/auth/csrf')return Response.json({token:'example-token'});
    if(options.method==='POST'||options.method==='PUT'||options.method==='DELETE')return new Response(null,{status:204});
    if(path==='/api/catalog/browse')return Response.json({missions:[{id:mission,displayName:run.name,map:run.map,author:'Author'}]});
    if(path==='/api/mission-editor/access')return new Response(null,{status:204});
    if(path===base+'overview')return Response.json(overview);
    if(path===base+'issues')return Response.json({rows:[{server,id:session,stream:'session',revision:12,status:'failed',code:'fixture',bytes:15000}]});
    if(path===base+'players')return Response.json([player]);
    if(path===base+'review/accounts')return Response.json({rows:[account,{...account,id:mission}],self:mission});
    if(path===base+'review/media')return Response.json({rows:[post]});
    if(path===base+'review/activity')return Response.json({rows:[{category:'sessions',action:'Edited session',target:run.name,server,session}]});
    if(path===base+'sessions/'+server+'/'+session)return Response.json(report);
    if(path===base+'sessions/'+server+'/'+session+'/log')return Response.json(events);
    if(path===base+'server/'+server)return Response.json({...run,frames:report.frames});
    if(path==='/api/admin/storage')return Response.json({status:'Ready',host:'local'});
    throw Error(path);
  };
  const overrides={window:w,document:d,location:w.location,history:w.history,Option:w.Option,fetch};
  const previous=Object.fromEntries(Object.keys(overrides).map(k=>[k,globalThis[k]]));
  Object.assign(globalThis,overrides);
  t.after(()=>{w.close();Object.assign(globalThis,previous);});
  const ready=()=>until(()=>$('[aria-busy="false"]'));
  const click=async element=>{assert.ok(element);element.click();await tick();await ready();};
  const go=view=>click($('#adminNav [data-view="'+view+'"]'));
  const set=async (control,val,event='change')=>{
    control.value=val;control.dispatchEvent(new w.Event(event,{bubbles:true}));await tick();await ready();
  };
  await import('../../dist/admin.js?case='+(++version));
  await ready();
  return {w,d,$,all,calls,ready,click,go,set};
}

const archived={...run,counted:false,launch:'quiet',peakPlayers:1,reachedGame:false,
  logs:{available:true,expires:'2027-02-15T18:00:00Z',files:4,missions:2,bytes:2345000,warnings:2,errors:1,
    crash:true,disconnects:3,flagged:1}};
const protectedRun={...other,counted:true,weekendOverride:true,launch:'unmatched',peakPlayers:0,reachedGame:false};
const archivePath=base+'sessions/'+server+'/'+session;
function engineFixture(url){
  if(url.pathname===base+'overview')return Response.json({...overview,sessions:[archived,protectedRun]});
  if(url.pathname===archivePath)return Response.json({...report,session:archived});
  if(url.pathname===base+'sessions')return Response.json({sessions:url.searchParams.get('filter')==='weekend'?[protectedRun]:[archived],
    next:url.searchParams.has('offset')?null:40});
  if(url.pathname===archivePath+'/console'){
    const page=url.searchParams.get('after');
    return Response.json({rows:[{line:41,level:'error',text:'<img src=x onerror=alert(1)> Console diagnostic'}],
      next:page==='41'?null:41});
  }
  if(url.pathname===archivePath+'/disconnects')return Response.json({rows:[
    {line:41,at:'2026-12-31T01:00:04.456Z',player:'<script>Test</script>',group:1,code:4,reason:'Timeout',flagged:true}
  ],next:null});
  return null;
}
test('session filters keep the historical override counted and page all dates without loading file contents',async t=>{
  const {$,all,set,calls,click,w}=await boot(t,'?view=sessions',engineFixture);
  const prior=()=>calls.filter(r=>r.url.pathname.endsWith('/console')||r.url.pathname.endsWith('/disconnects'));
  assert.equal(all('a[download]').length,1);
  assert.match($('a[download]').href,/logs\.zip$/);
  assert.match($('a[download]').title,/4 files.*2 missions/);
  assert.equal(prior().length,0);
  const filter=$('select[aria-label="Filter sessions"]');
  for(const [key,name] of [['excluded',run.name],['counted',other.name],['weekend',other.name],['flagged',run.name],
    ['quiet',run.name],['crash',run.name],['logs',run.name]]){
    await set(filter,key);
    assert.equal(all('tbody tr').length,1,key);
    assert.equal($('tbody .strong').textContent,name);
  }
  await set($('#days'),'all');
  assert.equal($('#days').value,'all');
  assert.equal(calls.at(-1).url.pathname,base+'sessions');
  assert.equal(calls.at(-1).url.searchParams.get('filter'),'logs');
  await click([...all('.pager a')].find(a=>a.textContent==='Next'));
  assert.match(w.location.search,/offset=40/);
  await set($('select[aria-label="Filter sessions"]'),'weekend');
  assert.equal($('tbody .strong').textContent,other.name);
  assert.doesNotMatch(w.location.search,/offset/);
  assert.equal(prior().length,0);
});
test('engine diagnostics load on demand, filter, page and jump from a departure to an escaped console line',async t=>{
  const {$,all,calls,click,set}=await boot(t,'?view=session&server='+server+'&session='+session,engineFixture);
  assert.match($('.reporting').textContent,/Excluded.*Peak 1 player.*No gameplay.*Quiet launch/);
  assert.equal($('.server-logs a[download]').pathname,archivePath+'/logs.zip');
  assert.equal(calls.filter(c=>c.url.pathname.endsWith('/console')).length,0);
  await click($('.server-logs details summary'));
  await until(()=>$('.server-logs table button.inline'));
  assert.equal(calls.find(c=>c.url.pathname.endsWith('/disconnects')).url.searchParams.get('flagged'),'true');
  assert.match($('.server-logs table').textContent,/01:00:04.456.*Timeout.*1 \/ 4/);
  assert.equal($('.server-logs script'),null);
  await click($('.server-logs table button.inline'));
  await until(()=>$('.engine-line.selected'));
  const last=()=>calls.filter(c=>c.url.pathname.endsWith('/console')).at(-1).url.searchParams;
  assert.equal(last().get('after'),'37');assert.equal(last().get('filter'),'all');
  assert.equal($('.engine-line img'),null);
  assert.match($('.engine-line').textContent,/onerror=alert/);
  await set($('[aria-label="Console filter"]'),'issues');
  assert.equal(last().get('filter'),'issues');
  await set($('[aria-label="Console scope"]'),'launch');
  assert.equal(last().get('launch'),'true');
  $('input[aria-label="Search console"]').value='disconnect & reset';
  await click($('button[aria-label="Search log"]'));
  assert.equal(last().get('q'),'disconnect & reset');
  await click(all('.engine-output .pager button').find(b=>b.textContent==='Next'));
  assert.equal(last().get('after'),'41');
  await click(all('.engine-output .pager button').find(b=>b.textContent==='Previous'));
  assert.equal(last().get('after'),'0');
});
test('staff see disconnect summaries without console access or original files',async t=>{
  const {$,calls}=await boot(t,'?view=session&panel=console&server='+server+'&session='+session,engineFixture,'read');
  assert.match($('.server-logs').textContent,/3 disconnects/);
  assert.equal($('.server-logs a[download]'),null);
  assert.equal($('[aria-label="Console filter"]'),null);
  assert.equal(calls.some(c=>c.url.pathname.endsWith('/console')),false);
});
test('archive expiry keeps the mission and its disconnects accessible',async t=>{
  const {$,calls}=await boot(t,'?view=session&panel=disconnects&server='+server+'&session='+session,
    url=>url.pathname===archivePath?Response.json({...report,session:{...archived,logs:{...archived.logs,available:false}}}):engineFixture(url));
  await until(()=>$('.server-logs table'));
  assert.match($('.server-logs').textContent,/Expired.*Timeout/);
  assert.equal($('.server-logs a[download]'),null);
  assert.equal($('.server-logs .inline'),null);
  assert.equal(calls.some(c=>c.url.pathname.endsWith('/console')),false);
});

test('dashboard drills down by review, period and batch, preserves links and avoids duplicate reads',async t=>{
  const {$,all,go,click,calls,set}=await boot(t);
  assert.equal(all('.bucket').length,7);
  assert.equal($('.live-label strong').textContent,run.name);
  await click($('.metrics a.hot'));
  assert.equal(all('tbody tr').length,1);
  assert.equal($('tbody .strong').textContent,run.name);
  assert.equal(calls.filter(c=>c.url.pathname===base+'overview').length,1);
  await set($('select[aria-label="Filter sessions"]'),'');
  assert.equal(all('tbody tr').length,2);
  await set($('input[type=search]'),'harbor','input');
  assert.equal($('tbody .strong').textContent,other.name);
  assert.match(location.search,/q=harbor/);
  await set($('#days'),'30');
  assert.equal(calls.at(-1).url.searchParams.get('days'),'30');
  await go('overview');await click($('.review-line:last-child'));
  assert.match($('tbody .strong').href,/data\?stream=session/);
  assert.ok($('tbody a[download]').href.endsWith('/batches/12'));
  await go('missions');
  assert.equal($('a[href="/missions/archive"]').textContent,'Mission archive');
  assert.ok($('td.end a').href.endsWith('id='+mission+'&edit=1'));
  await go('tools');
  assert.equal($('#storageStatus').textContent,'Ready · local');
  assert.ok($('#intakeIssues').href.includes('days=30'));
});

test('worst frame opens the right UTC log, supports metric changes, filtering, scrubbing and linked actors',async t=>{
  const {$,all,calls,set,click}=await boot(t,'?view=session&server='+server+'&session='+session);
  const log=()=>calls.filter(c=>c.url.pathname.endsWith('/log')).at(-1).url.searchParams;
  assert.equal(log().get('from'),'70');
  assert.equal(log().get('until'),'130');
  assert.match($('.chart-value').textContent,/605 ms/);
  assert.match($('a[download]').href,/from=70&until=130&download=true/);
  assert.ok($('a[href="/missions?id='+mission+'"]'));
  assert.ok($('a[href="/sessions/'+server+'/'+session+'"]'));
  assert.ok($('a[href*="/admin/data?stream=session"]'));
  assert.ok($('a[href*="/playback?server="]'));
  assert.equal($('table[aria-label="Events"] a').getAttribute('href'),'/players?identity=raven-44');
  assert.equal(all('table[aria-label="Engine samples"] tbody tr').length,1);
  assert.match($('table[aria-label="Events"] tbody').textContent,/605 ms max/);
  await set($('select[aria-label="Log view"]'),'frames');
  assert.equal($('.sample-pane').hidden,false);
  await set($('select[aria-label="Log view"]'),'log');
  await click($('button[title="Previous flagged sample"]'));
  assert.equal(log().get('from'),'0');
  await set($('select[aria-label="Log window in seconds"]'),'120');
  await set($('select[aria-label="Event type"]'),'admin');
  await set($('.chart-control'),'420');
  assert.equal(log().get('from'),'360');
  assert.equal(log().get('kind'),'admin');
  assert.match(location.search,/at=420/);
  await set($('select[aria-label="Performance metric"]'),'mean');
  assert.match($('.chart-key').textContent,/Interval means/);
  assert.equal(nearest(report.frames,50).at,21.3);
  assert.equal(bestPoint(report.history),120);
});

test('the server log links to the session at its own elapsed time and respects the selected hour',async t=>{
  const {$,set}=await boot(t,'?view=server&server='+server,(url)=>{
    if(url.pathname===base+'server/'+server)
      return Response.json({server,start,end:start+3600,frames:report.frames,sessions:[{...run,start:start-50,end:start+200}]});
  });
  const related=()=>$('#workspace a.text-link[href*="view=session"]');
  assert.equal(new URL(related().href).searchParams.get('at'),'150');
  await set($('.chart-control'),'900');
  assert.equal(related(),null);
  assert.match($('#workspace a.review-line').textContent,/Operation Aspen/);
  assert.equal(new URL(location.href).searchParams.get('end'),String(start+3600));
});

test('independent process samples fill the server log without inventing FPS or bridging restarts',async t=>{
  const now=Math.floor(Date.now()/60000)*60;
  const {$,calls,set,click}=await boot(t,'?view=server&server='+server,url=>{
    if(url.pathname!==base+'server/'+server)return;
    const end=Number(url.searchParams.get('until')||now);
    const resources=[{at:3500,processStart:end-4000,bytes:4100000000,cpu:43.2,players:18},
      {at:3510,processStart:end-100,bytes:4200000000,cpu:null,players:19},
      {at:3520,processStart:end-100,bytes:4600000000,cpu:27.5,players:20,receiveMbps:7,sendMbps:15.5}];
    return Response.json({server,start:end-3600,end,frames:[],resources,sessions:[]});
  });
  const type=$('select[aria-label="Performance metric"]');
  assert.equal(type.value,'cpu');
  assert.doesNotMatch(type.textContent,/FPS/);
  assert.match($('.chart-value').textContent,/27.5% CPU/);
  assert.match($('table[aria-label="Server process"]').textContent,/4.6/);
  await set(type,'receiveMbps');
  assert.match($('.chart-value').textContent,/7 Mbps down/);
  await set(type,'sendMbps');
  assert.match($('.chart-value').textContent,/15.5 Mbps up/);
  await set($('.offset input'),new Date((now-300)*1000).toISOString().slice(11,19));
  assert.equal($('.chart-control').value,'3300');
  await set(type,'ram');
  assert.equal($('.chart-line').getAttribute('d').match(/M/g).length,2);
  await set($('.chart-control'),'40');
  assert.doesNotMatch($('.chart-value').textContent,/GB/);
  await set($('.hour-picker input'),new Date((now-7200)*1000).toISOString().slice(0,16));
  await click($('.hour-picker button'));
  assert.equal(calls.at(-1).url.searchParams.get('until'),String(now-7200));
});

test('a process sample between paginated events stays in the timeline exactly once',async t=>{
  const {$,all,click}=await boot(t,'?view=session&server='+server+'&session='+session,url=>{
    if(url.pathname===base+'sessions/'+server+'/'+session)return Response.json({...report,
      resources:[{at:98,cpu:23,bytes:4200000000,players:4,processStart:start-100}]});
    if(url.pathname.endsWith('/log')){
      const later=url.searchParams.has('after');
      return Response.json({...events,next:later?null:90,items:[{...events.items[0],sessionSeconds:later?96:91}]});
    }
  });
  const body=()=>$('table[aria-label="Events"]').textContent;
  const turn=title=>click(all('button').find(b=>b.textContent===title));
  assert.doesNotMatch(body(),/GB RAM/);
  await turn('Next events');
  assert.equal(body().match(/GB RAM/g)?.length,1);
  await turn('Previous events');
  assert.doesNotMatch(body(),/GB RAM/);
});

test('mission downloads distinguish partial, estimated, missing and verified sizes and lead to the add-ons',async t=>{
  const {$,set}=await boot(t,'?view=missions',url=>{
    if(url.pathname==='/api/catalog/browse')return Response.json({missions:[
      {id:mission,displayName:'Partial',modpackSize:{bytes:2589000000,complete:false}},
      {id,displayName:'Estimate',modpackSize:{bytes:12450000000,complete:false,estimated:true}},
      {id:session,displayName:'Missing'},
      {id:server,displayName:'Verified',modpackSize:{bytes:5290000000,complete:true}}
    ]});
  });
  const filter=$('select[aria-label="Filter missions"]');
  assert.match($('tbody').textContent,/5.29 GB/);
  for(const [key,text] of [['unknown','Unknown'],['partial','≥ 2.58 GB'],['estimate','≈ 12.45 GB']]){
    await set(filter,key);
    assert.equal($('tbody').children.length,1);
    assert.equal($('tbody a[href$="#missionAddons"]').textContent,text);
  }
});

test('section selector, data groups, mobile sort and typed filters keep their place',async t=>{
  const {$,set}=await boot(t);
  await set($('#adminView'),'players');
  await set($('input[type=search]'),'raven','input');
  await set($('select[aria-label="Player statistics"]'),'team');
  assert.match($('thead').textContent,/Bandages/);
  assert.equal($('input[type=search]').value,'raven');
  await set($('.mobile-sort'),'led:desc');
  assert.match($('th[aria-sort=descending]').textContent,/Leadership/);
  await set($('#days'),'90');
  assert.equal($('select[aria-label="Player statistics"]').value,'team');
  assert.equal($('input[type=search]').value,'raven');
});

test('account, player and media changes require explicit selections, escape text, and include CSRF and revision',async t=>{
  const {$,all,calls,click,go,set}=await boot(t,'?view=accounts');
  const posts=()=>calls.filter(c=>c.options.method==='POST');
  assert.equal(all('tbody button.small').length,1);
  await click($('tbody button.small'));
  assert.ok($('#review').open && $('#review [type=submit]').disabled);
  await set($('#review select'),'ban');
  assert.match($('.consequence').textContent,/Game access stays unchanged/);
  await click($('#review button[aria-label=Close]'));assert.equal(posts().length,0);
  await click($('tbody button.small'));await set($('#review select'),'sign-out');
  $('#review textarea').value='Suspicious session';await click($('#review [type=submit]'));
  assert.equal(posts()[0].options.headers['X-CSRF-TOKEN'],'example-token');
  assert.deepEqual(JSON.parse(posts()[0].options.body),{action:'sign-out',expectedStatus:'active',revision:'17',reason:'Suspicious session'});
  await go('media');
  assert.equal($('tbody img'),null);assert.equal($('td .strong').textContent,post.title);
  await click($('tbody button.small'));await set($('#review select'),'remove');
  assert.match($('.consequence').textContent,/original Discord message/);
  assert.match($('.consequence').textContent,/2 attachments/);
  await set($('#review select'),'hide');await click($('#review [type=submit]'));
  assert.deepEqual(JSON.parse(posts()[1].options.body),{action:'hide',revision:'44',files:2,reason:''});
  await go('players');await click($('tbody button.small'));
  await until(()=>$('#review').open);
  await set($('#review select'),'note');$('#review textarea').value='Example';await click($('#review [type=submit]'));
  assert.equal(posts()[2].url.searchParams.get('identity'),player.identity);
  assert.deepEqual(JSON.parse(posts()[2].options.body),{kind:'note',adminOnly:true,message:'Example'});
  await go('activity');assert.ok($('tbody a').href.includes('session='+session));
});

test('stale moderation fails visibly and a temporary read failure can be retried',async t=>{
  let first=true;
  const {$,go,set,click}=await boot(t,'',(url,options)=>{
    if(first && url.pathname===base+'overview'){first=false;return new Response(null,{status:503});}
    if(options.method==='POST')return new Response(null,{status:409});
  });
  assert.match($('#workspace').textContent,/503/);await click($('#workspace button'));
  assert.ok($('.metrics'));
  await go('media');await click($('tbody button.small'));await set($('#review select'),'hide');
  await click($('#review [type=submit]'));assert.match($('#review .error').textContent,/changed/);
  assert.equal($('#review').open,true);
});

test('an inspector link selects the exact host, session, and original files',async t=>{
  const src=readFileSync(new URL('../../src/GC.Web/Pages/data.html',import.meta.url),'utf8');
  const {window:w}=new JSDOM(src,{url:'https://example.org/admin/data?stream=session&id='+session+'&server='+server,runScripts:'outside-only'});
  t.after(()=>w.close());
  w.eval(readFileSync(new URL('../../dist/table-controls.js',import.meta.url),'utf8'));
  const fetch=async input=>{
    const url=new URL(input,w.location);
    if(url.pathname==='/api/admin/data')return Response.json({streams:[]});
    if(url.pathname==='/api/admin/explorer'){
      for(const [key,value] of Object.entries({id:session,server,stream:'session',search:session}))assert.equal(url.searchParams.get(key),value);
      return Response.json({rows:[{id:session,serverId:server,world:'Everon',received:new Date(),batches:1,ready:1,bytes:80}],nextOffset:null});
    }
    if(url.pathname==='/api/admin/missions/'+server+'/'+session)return Response.json({streams:{session:{available:true,closed:true}}});
    if(url.pathname==='/api/admin/explorer/'+server+'/session/'+session+'/batches')
      return Response.json({rows:[{revision:4,status:'projected',bytes:80}]});
    throw Error(input);
  };
  for(const [key,value] of Object.entries({window:w,document:w.document,Node:w.Node,location:w.location,Option:w.Option,GCTables:w.GCTables,fetch})){
    const saved=globalThis[key];globalThis[key]=value;t.after(()=>{globalThis[key]=saved;});
  }
  await import('../../dist/data-explorer.js?deep');
  await tick();await tick();
  assert.equal(w.document.querySelector('[data-pane=files]').getAttribute('aria-pressed'),'true',w.document.querySelector('#listStatus').textContent);
  assert.ok(w.document.querySelector('#recordContent a').href.endsWith('/batches/4'));
  assert.ok(w.document.querySelector('#detailIdentity a[href*="view=session"]'));
});

test('mission edit shortcuts require the editor policy before creating fields',async t=>{
  const src=readFileSync(new URL('../../dist/missions.html',import.meta.url),'utf8');
  const {window:w}=new JSDOM(src,{url:'https://example.org/missions?id='+mission+'&edit=1'});
  t.after(()=>w.close());
  let allow=false;
  const fetch=async url=>url.endsWith('/access')?new Response(null,{status:allow?204:403}):
    Response.json({fields:{name:run.name,missionType:'COOP'},overrides:[],plays:[]});
  for(const [key,value] of Object.entries({window:w,document:w.document,location:w.location,Option:w.Option,fetch})){
    const saved=globalThis[key];globalThis[key]=value;t.after(()=>{globalThis[key]=saved;});
  }
  const {enableEditor}=await import('../../dist/mission-editor.mjs');
  const form=w.document.getElementById('missionEditor');
  await enableEditor(mission);
  assert.equal(form.classList.contains('editing'),false);
  allow=true;await enableEditor(mission);
  assert.ok(form.classList.contains('editing'));
  assert.equal(form.elements.namedItem('name').value,run.name);
});

function weekData(){
  const now=new Date();
  const day=new Date(now.getFullYear(),now.getMonth(),now.getDate()-2).getTime()/1000;
  const otherDay=new Date(now.getFullYear(),now.getMonth(),now.getDate()-1).getTime()/1000;
  const when=day+5*3600;
  const m1={name:'Birch',session,missionId:mission,start:day-900,end:day+300};
  const m2={name:'<b>Aspen</b>',session:id,missionId:null,start:when,end:when+5200};
  const report={observedUntil:otherDay,servers:[{id:server,name:'GC',missions:[m1,m2],segments:[
    {from:day,until:day+300,players:7},{from:when+2,until:when+900,players:11},
    {from:when+900,until:when+3300,players:4}
  ]}]};
  const players=[
    {...player,platform:'steam',first_seen:day-900,periods:[[[server,day-900,day+300]],[[server,when+300,when+600]]]},
    {...player,name:'Lark',platform:'psn',identity:'two',first_seen:when+900,periods:[[[server,when+900,when+1500]]]},
    {...player,name:'Night',platform:'psn',identity:'three',first_seen:otherDay+100,periods:[[[server,otherDay+100,otherDay+300]]]}
  ];
  return {day,otherDay,when,report,players};
}

test('a day replaces the bars, filters the roster and opens the exact session clock',async t=>{
  const {report,players,day,otherDay,when}=weekData();
  players[0].longest=425.5;
  players[0].longest_match=[server,'fixture'];
  const {$,all,w,calls,click,set}=await boot(t,'?view=players&stats=combat',url=>{
    if(url.pathname===base+'players')return Response.json(players);
    if(url.pathname===base+'players/timeline')return Response.json(report);
  });
  const reads=path=>calls.filter(c=>c.url.pathname===base+path);
  assert.match($('thead').textContent,/Longest kill/);
  assert.equal($('td a[href$="#combat"]').textContent,'425.5 m');
  assert.equal(new URL($('td a[href$="#combat"]').href).searchParams.get('session'),'fixture');
  assert.equal(all('.player-activity .weekday').length,7);
  assert.equal(reads('players/timeline').length,0);
  assert.equal(all('.player-activity .bucket')[4].querySelector('.bar-count').textContent,'2');
  let scrolled=0;w.scrollTo=()=>scrolled++;
  await click(all('.player-activity .bucket')[4]);
  assert.equal(scrolled,0);
  assert.equal(all('.bucket').length,0);
  assert.equal(reads('players').length,1);
  const clock=reads('players/timeline')[0].url.searchParams;
  assert.equal(+clock.get('from'),day);
  assert.equal(+clock.get('until'),otherDay);
  assert.equal(all('table[aria-label=Players] tbody tr').length,2);
  assert.equal($('.day-values strong').textContent,'11');
  const control=$('.chart-control');
  assert.ok(+control.min>0&&+control.max<otherDay-day-1);
  assert.equal(all('.mission-band:not([hidden])').length,1);
  const width=()=>+control.max-control.min+1;
  const initial=width();
  const plot=$('.day-plot');
  plot.getBoundingClientRect=()=>({left:100,width:800});
  const wheel=new w.WheelEvent('wheel',{clientX:300,deltaY:-100,bubbles:true,cancelable:true});
  plot.dispatchEvent(wheel);
  assert.ok(wheel.defaultPrevented&&width()<initial);
  await click($('.day-peak'));
  assert.equal(width(),initial);
  await set($('select[aria-label="Mission by load time"]'),'0');
  assert.equal(+control.min,0);
  assert.equal($('.day-values strong').textContent,'7');
  await click($('.day-peak'));
  await click($('[aria-label="Show full day"]'));
  assert.equal(width(),otherDay-day);
  assert.equal($('.day-plot .chart-line').getAttribute('d').match(/M/g).length,2);
  assert.match($('.day-plot .chart-line').getAttribute('d'),/C/);
  await click($('.day-mode'));
  assert.doesNotMatch($('.day-plot .chart-line').getAttribute('d'),/C/);
  assert.equal($('.day-values strong').textContent,'11');
  await click($('.day-mode'));
  assert.match($('.day-plot .chart-line').getAttribute('d'),/C/);
  assert.equal(all('.mission-band').length,2);
  assert.equal($('.mission-band[aria-current]').title.endsWith('<b>Aspen</b>'),true);
  assert.equal($('.mission-band b'),null);
  const log=()=>new URL($('a[aria-label="Inspect session at selected time"]').href).searchParams;
  assert.equal(log().get('session'),id);
  assert.equal(log().get('at'),'2');
  assert.equal($('a[aria-label="Open mission"]').hidden,true);
  await click($('.mission-band'));
  assert.ok($('a[href="/missions?id='+mission+'"]'));
  assert.equal(log().get('session'),session);
  assert.equal(log().get('at'),'900');
  const slider=$('.chart-control');
  slider.dispatchEvent(new w.KeyboardEvent('keydown',{key:'ArrowRight',bubbles:true}));
  assert.equal(log().get('at'),'960');
  await set(slider,400,'input');
  assert.equal($('.day-values strong').textContent,'—');
  assert.equal($('a[aria-label="Inspect session at selected time"]').hidden,true);
  await set($('select[aria-label="Mission by load time"]'),'1');
  assert.equal(+slider.value,when-day);
  await set(slider,when-day+902);
  assert.equal($('.day-values strong').textContent,'4');
  assert.equal(new URLSearchParams(location.search).get('at'),String(when+902));
  await set($('select[aria-label="Player statistics"]'),'team');
  assert.equal($('.chart-control').value,String(when-day+902));
  await click($('.platforms a[href*="platform=console"]'));
  assert.equal(reads('players/timeline').length,1);
  assert.equal($('.chart-control').value,String(when-day+902));
  assert.equal($('.day-values strong').textContent,'1');
  assert.equal($('table[aria-label=Players] .strong').textContent,'Lark');
  assert.equal($('select[aria-label="Player statistics"]').value,'team');
  assert.equal($('a[aria-label="Back to unique players"]'),null);
  // Browser history restores the original chart after the platform filter and drill-down.
  const changed=new Promise(resolve=>w.addEventListener('popstate',resolve,{once:true}));
  w.history.go(-2);
  await changed;
  await until(()=>all('.bucket').length===7);
  assert.equal(all('.bucket').length,7);
  assert.equal($('.day-plot'),null);
  assert.equal(new URLSearchParams(location.search).has('bucket'),false);
  assert.equal(new URLSearchParams(location.search).has('at'),false);
  assert.equal(new URLSearchParams(location.search).has('platform'),false);
  assert.equal(reads('players').length,1);
});

test('direct links, empty days and failed timeline requests keep navigation and the player table usable',async t=>{
  let attempts=0;
  const {$,all,click,calls,set}=await boot(t,'?view=players&bucket=2&filter=new&q=Raven',url=>{
    if(url.pathname===base+'players/timeline'){
      if(!attempts++)return new Response(null,{status:503});
      return Response.json({observedUntil:Number(url.searchParams.get('until')),servers:[]});
    }
  });
  assert.ok($('.player-day'));
  assert.match($('.player-timeline').textContent,/503/);
  assert.ok($('table[aria-label=Players]'));
  await click($('.player-timeline button'));
  assert.match($('.day-empty').textContent,/No player counts/);
  assert.equal($('.day-plot .chart-control'),null);
  assert.equal($('.day-plot .chart-line').getAttribute('d'),'');
  await click($('a[aria-label="Next day"]'));
  assert.match(location.search,/bucket=3/);
  assert.equal($('input[type=search]').value,'Raven');
  assert.equal($('select[aria-label="Filter players"]').value,'new');
  await click($('a[aria-label="Previous day"]'));
  assert.equal(attempts,3);
  await set($('#days'),'30');
  assert.equal(all('.bucket').length,30);
  assert.equal(calls.at(-1).url.searchParams.get('days'),'30');
  assert.doesNotMatch(location.search,/bucket/);
});

test('a late chart response cannot replace the current section',async t=>{
  let resolve;
  const pending=new Promise(ok=>{resolve=ok;});
  const {$,all,go,calls}=await boot(t,'?view=players',url=>{
    if(url.pathname===base+'players/timeline')return pending;
  });
  all('.bucket')[1].click();await tick();
  await go('tools');
  resolve(Response.json(weekData().report));await tick();
  assert.equal(calls.find(c=>c.url.pathname===base+'players/timeline').options.signal.aborted,true);
  assert.equal($('.day-plot'),null);
  assert.ok($('#storageStatus'));
});

test('staff can review media but cannot manage accounts, edit missions or access tools',async t=>{
  const {$,all,go,w}=await boot(t,'?view=players',()=>null,'read');
  assert.ok($('table[aria-label=Players]'));
  assert.equal($('#adminNav [data-view=tools]'),null);
  assert.ok(!all('button').some(b=>b.textContent==='Add record'));
  for(const view of ['accounts','media','activity','missions']){
    await go(view);
    assert.ok($('table'));
    assert.equal($('#workspace a[href*="edit=1"],#workspace a[href*="add="]'),null);
    assert.ok(!all('#workspace tbody button').some(b=>b.textContent==='Manage'),view);
    assert.equal(all('#workspace tbody button').some(b=>b.textContent==='Review'),view==='media');
  }
  assert.equal(w.document.querySelector('#notice').textContent,'');
});

test('staff can only hide and remove posts, including grouped Discord attachments',async t=>{
  const {$,all,click,set,calls}=await boot(t,'?view=media',()=>null,'read');
  for(const action of ['hide','remove']){
    await click($('tbody button.small'));
    assert.deepEqual(all('#review select option').map(o=>o.value),['','hide','remove']);
    await set($('#review select'),action);
    assert.match($('.consequence').textContent,/2 attachments/);
    if(action==='remove')assert.match($('.consequence').textContent,/original Discord message/);
    await click($('#review [type=submit]'));
    const sent=calls.filter(c=>c.options.method==='POST').at(-1);
    assert.equal(sent.url.pathname,base+'media/'+post.id);
    assert.deepEqual(JSON.parse(sent.options.body),{action,revision:post.revision,files:2,reason:''});
  }
});

test('member direct links stay read-only with no tools, export or private columns',async t=>{
  const {$,all,go,calls}=await boot(t,'?view=tools',()=>null,'member');
  assert.equal($('#adminView').value,'overview');
  assert.equal($('#adminView option[value=tools],#adminNav [data-view=tools],#workspace a[href*="view=issues"]'),null);
  for(const view of ['sessions','missions','players','accounts','media','activity']){
    await go(view);
    assert.ok($('table'),view);
    assert.equal($('#workspace [download],#workspace a[href*="add="]'),null);
    assert.ok(!all('#workspace .toolbar button,#workspace tbody button').some(b=>['CSV','Manage','Review','Add record'].includes(b.textContent)));
    assert.doesNotMatch($('#workspace').textContent,/Discord ID|Linked records|Private player note/);
  }
  assert.ok(!calls.some(c=>/storage|issues|mission-editor/.test(c.url.pathname)));
});

test('Arma GM Tools show batch issues without infrastructure or backup links',async t=>{
  const {$,calls,click}=await boot(t,'?view=tools',()=>null,'write');
  assert.ok($('#intakeIssues'));
  assert.equal($('#storageStatus,#workspace [download],#workspace a[href="/admin/database"]'),null);
  assert.ok(!calls.some(c=>c.url.pathname==='/api/admin/storage'));
  await click($('#intakeIssues'));
  assert.ok($('table'));
  assert.equal($('a[download]'),null);
});

test('staff direct issues links cannot load tools or export reports',async t=>{
  const {$,go,calls}=await boot(t,'?view=issues',()=>null,'read');
  assert.equal($('#adminView').value,'overview');
  assert.ok(!calls.some(c=>c.url.pathname===base+'issues'));
  await go('sessions');
  assert.doesNotMatch($('#workspace').textContent,/CSV/);
});
