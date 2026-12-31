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
async function boot(t,query='',intercept=()=>null){
  const {window:w}=new JSDOM(html,{url:'https://example.org/admin'+query});
  const d=w.document,calls=[];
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
      {at:3520,processStart:end-100,bytes:4600000000,cpu:27.5,players:20}];
    return Response.json({server,start:end-3600,end,frames:[],resources,sessions:[]});
  });
  const type=$('select[aria-label="Performance metric"]');
  assert.equal(type.value,'cpu');
  assert.doesNotMatch(type.textContent,/FPS/);
  assert.match($('.chart-value').textContent,/27.5% CPU/);
  assert.match($('table[aria-label="Server process"]').textContent,/4.6/);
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
