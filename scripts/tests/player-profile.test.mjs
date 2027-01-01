import {test} from 'node:test';
import assert from 'node:assert/strict';
import {createRequire} from 'node:module';
import {readFileSync} from 'node:fs';
import {statGroups,duration,distance,resource} from '../../dist/player-stats.mjs';

const {JSDOM}=createRequire(import.meta.url)('jsdom');
const html=readFileSync(new URL('../../src/GC.Web/Pages/player.html',import.meta.url),'utf8');
const identity='61111111-aaaa-eeee-bbbb-111111111111',server='11111111-eeee-bbbb-aaaa-111111111111';
const path='/account/player?identity='+identity;
const recent=Array.from({length:12},(_,i)=>({
  match:{server,session:server.slice(0,-2)+String(11-i).padStart(2,'0'),startedAt:1798588800-i*86400,
    name:['Operation Silver Birch','High Tide','Eastern Approach','The Last Crossing'][i%4]},
  seconds:[2400,3500,1600,1980,780,3340,2850,1320,3610,980,2600,1530][i],kills:3,aiKills:2,sessionDeaths:1,
  players:3,ai:2,longest:i>4?null:425-i*8,assists:3,treatments:6,deaths:1,
  complete:true,finished:true,state:'conscious'
}));
const match=recent[0].match;
const data={
  identity,name:'Raven',accountName:'Raven',sessions:48,coverage:{observed:[48,48,48]},
  totals:{playSeconds:149400,walkMetres:130600,leaderMissions:9,commanderMissions:3,radioSecondsClientReported:915,
    kills:65,aiKills:188,shots:11550,deaths:28,grenades:38,teamKills:1,bandagesOthers:51,driveMetres:34500,pilotMetres:8290},
  service:{enemyPlayerKills:64,enemyAIKills:188,matchShots:10700,matchDeaths:27,headshotKills:52,longestKillStreak:9,
    friendlyBandages:39,friendlySaline:11,friendlyMorphine:8,friendlyTourniquets:4,selfBandages:24,selfTourniquets:7,
    selfMorphine:1,selfSaline:0,unconsciousTreatments:12,patients:23,casualtiesLoaded:3,killAssists:22,aiKillAssists:34,
    smokeThrows:17,fragThrows:20,otherThrows:1,rocketLauncherShots:3,grenadeLauncherShots:16,chargesPlaced:2,minesPlaced:0,
    friendlyPlayerKills:1,friendlyAIKills:0,enemyIncapacitations:10,enemyAIIncapacitations:3,vehicleKills:3,
    deathsToEnemyPlayers:17,deathsToEnemyAI:9,firstKill:3,firstPlayerKill:2,explosiveKills:14,meleeKills:1,closeQuartersKills:7,
    longRangeKills:11,damageDealt:12874,damageReceived:2845,vehicleAssists:4,adsSeconds:5170,aliveSeconds:83311,
    incapacitations:12,recoveries:7,unconsciousSeconds:416,passengerSeconds:4389,passengerMetres:30430,driverSeconds:910,
    pilotSeconds:960,gunnerSeconds:2100,transportedPlayerMetres:82700,sprintMetres:51200,vehiclesRepaired:3,vehiclesRefueled:2},
  endings:{conscious:23,unconscious:1,dead:24},
  bests:{longestPlayerShotMetres:{match,weapon:'Rifle_M16A2_M203.et',value:424},longestPlayerKillMetres:{match,value:425},
    longestAIShotMetres:{match,weapon:'Rifle_AK74.et',value:372},longestAIKillMetres:{match,value:373},longestKillStreak:{match,value:9}},
  recent,assignments:[],factions:[{faction:'US',seconds:7200},{faction:'USSR',seconds:4500}],
  roles:['Rifleman','Medic','Squad Leader','Machine Gunner'].map((name,i)=>({name,seconds:65000/(i+1),selections:16-i*3})),
  weapons:['Rifle_M16A2_M203.et','Rifle_AK74.et','MG_M60.et','Launcher_RPG7.et'].map((weapon,i)=>({
    weapon,players:23-i*5,ai:72-i*19,rounds:6600-i*2100,ammo:[{projectile:'Projectile_M855.et',magazine:'Magazine_STANAG.et',rounds:120}]
  }))
};
const person={identity,name:'Raven',playSeconds:36000,votingSeconds:9300,lifetimeEligible:100000,eligibleSeconds:10200,
  sessions:12,longestKillMetres:425,status:'Member',linked:true,lastSeen:match.startedAt,...data.totals};
const delay=ms=>new Promise(resolve=>setTimeout(resolve,ms));
async function until(condition){
  for(let n=0;n<80;n++){if(condition())return;await delay(4);}
  assert.fail('Profile did not settle. '+document.querySelector('main').textContent.slice(0,260));
}
let version=0;
async function boot(t,page=path,respond=()=>null,write=false,dataset={}){
  const dom=new JSDOM(html,{url:'https://example.test'+page,pretendToBeVisual:true});
  const w=dom.window,d=w.document,calls=[];
  Object.assign(d.body.dataset,dataset);
  if(write)d.body.dataset.write='true';
  const $=s=>d.querySelector(s),all=s=>[...d.querySelectorAll(s)];
  w.HTMLDialogElement.prototype.showModal=function(){this.open=true;};
  w.HTMLDialogElement.prototype.close=function(){this.open=false;};
  const fetch=async (input,opts={})=>{
    const u=new URL(input,w.location),p=u.pathname;
    calls.push({u,opts});
    const custom=respond(u,opts);if(custom)return custom;
    if(p.endsWith('/player/activity'))return Response.json({events:[],next:null});
    if(p.endsWith('/player'))return Response.json(data);
    if(p.endsWith('/player/roles'))return Response.json({roles:[{name:'Member'}]});
    if(p.endsWith('/player/records'))return opts.method==='POST'?new Response(null,{status:204}):Response.json({items:[],next:null});
    if(p.endsWith('/player/media'))return Response.json({creatorId:null});
    if(p==='/api/auth/csrf')return Response.json({token:'test-token'});
    if(p.endsWith('/player/sessions'))return Response.json({sessions:recent.slice(0,4).map(({match:m},i)=>({
      serverId:m.server,sessionId:m.session,missionName:m.name,startedAt:m.startedAt,outcome:'Completed',
      longestKillMetres:i===0?425:null,counters:{kills:i,aiKills:i+2,deaths:1,playSeconds:2160},recordings:i===0?['abc']:[]
    })),nextOffset:u.searchParams.get('offset')==='0'?50:null});
    if(p.endsWith('/participation')||p.endsWith('/players'))return Response.json({players:[person],total:1,nextOffset:null});
    return new Response(null,{status:404});
  };
  const overrides={document:d,window:w,location:w.location,history:w.history,Option:w.Option,fetch,setInterval:()=>0};
  const previous=Object.fromEntries(Object.keys(overrides).map(k=>[k,globalThis[k]]));
  Object.assign(globalThis,overrides);t.after(()=>{w.close();Object.assign(globalThis,previous);});
  await import('../../dist/player.mjs?test='+ ++version);
  await until(()=>!$('#workspace[aria-busy]')&&!$('.surface[aria-busy=true]'));
  const go=async key=>{
    w.location.hash=key;
    await until(()=>$('[aria-current=page]')?.dataset.section===key&&!$('#workspace[aria-busy]')&&!$('.surface[aria-busy=true]'));
  };
  return {$,all,calls,w,go,dom};
}

test('formatted units, prefab names and missing measurements',()=>{
  assert.equal(duration(3599),'59m 59s');assert.equal(distance(1310),'1.31 km');
  assert.equal(resource('{1234}Prefabs/Weapons/Rifle_M16A2_M203.et'),'M16A2 M203');
  const groups=statGroups({...data,service:{smokeThrows:0},bests:{}});
  const rows=groups.find(g=>g.title==='Explosives').rows;
  assert.equal(rows[0].value,'—');assert.equal(rows[1].value,'0');
  const revives=service=>statGroups({...data,service}).find(g=>g.title==='Teammates').rows.find(r=>r.label==='Confirmed revives').value;
  assert.equal(revives({recoveries:5,unconsciousTreatments:3}),'—');
  assert.equal(revives({confirmedRevives:0}),'0');assert.equal(revives({confirmedRevives:7}),'7');
});
test('overview carries the mission and weapon, charts and stat finder work',async t=>{
  const {$,all,calls,go}=await boot(t);
  assert.equal($('h1').textContent,'Raven');
  assert.equal(all('.sample').length,12);
  assert.match($('.best-row').textContent,/425 m/);
  assert.match($('.best-row').closest('a').href,new RegExp(match.session));
  assert.match(all('.best-row')[1].textContent,/M16A2 M203/);
  $('[aria-label="Chart statistic"]').value='kills';$('[aria-label="Chart statistic"]').onchange();
  assert.equal($('.trend-caption strong').textContent,'5');
  const trend=$('[aria-label="Chart statistic"]');
  trend.value='longest';trend.onchange();
  assert.equal($('.trend-caption strong').textContent,'425 m');
  assert.equal(all('.column.unknown').length,7);
  trend.value='treatments';trend.onchange();assert.equal($('.trend-caption strong').textContent,'6');
  $('button[aria-label="Find a stat"]').click();
  const text=$('#inspector input');text.value='smoke';text.oninput();
  assert.equal($('.stat-results strong').textContent,'17');
  assert.equal($('.stat-results a').hash,'#combat/stat-explosives-smoke-grenades-thrown');
  text.value='ADS';text.oninput();assert.match($('.stat-results a').textContent,/Aiming down sights/);
  text.value='longest kill distance';text.oninput();assert.match($('.stat-results a').href,new RegExp(match.session));
  text.value='smoke';text.oninput();$('.stat-results a').click();
  await until(()=>document.activeElement?.id==='stat-explosives-smoke-grenades-thrown');
  for(const key of ['combat','medical','mobility','roles','weapons','participation','discord']){
    await go(key);assert.equal($('#notice').textContent,'',key);assert.ok($('#workspace').children.length,key);
    for(const b of all('button'))assert.ok(b.textContent.trim()||b.getAttribute('aria-label'),'Unlabelled button');
  }
  assert.equal(calls.filter(c=>c.u.pathname.endsWith('/player')).length,1);
  assert.ok(!$('.record-editor'));
});
test('empty profile tabs stay out of both pickers, including a stale GM link',async t=>{
  const {$,calls}=await boot(t,path+'#gm');
  for(const key of ['gm','media','records']){
    assert.equal($('#sections [data-section='+key+']'),null);
    assert.equal($('#section-picker option[value='+key+']'),null);
  }
  assert.equal($('#sections [aria-current]').dataset.section,'overview');
  assert.equal($('#section-picker').value,'overview');
  assert.ok(!calls.some(c=>/\/player\/(gm-events|records|media)$/.test(c.u.pathname)));
  assert.equal($('.admin-title a[href*="account"]'),null);
});
test('the first record is reachable without showing an empty Records tab',async t=>{
  const {$,w}=await boot(t,'/players?identity='+identity,()=>null,true);
  assert.equal($('#sections [data-section=records]'),null);
  const add=$('#controls [aria-label="Add record"]');
  assert.equal(add.hidden,false);add.click();
  await until(()=>$('.record-editor[open]'));
  const form=$('.record-editor form');
  form.querySelector('textarea').value='First entry';
  await form.onsubmit({preventDefault(){}});
  assert.equal($('#sections [aria-current]').dataset.section,'records');
  assert.equal($('#section-picker').value,'records');
  assert.equal(add.hidden,true);
  assert.equal(w.location.hash,'#records');
});
test('GM events follows Discord roles on desktop and mobile, with media and records loaded on demand',async t=>{
  const {$,all,calls,go}=await boot(t,path,u=>{
    if(u.pathname.endsWith('/player'))return Response.json({...data,sections:{gmEvents:true,records:true,mediaCreator:server}});
    if(u.pathname==='/api/media')return Response.json({items:[],total:0});
    if(u.pathname==='/api/media/creators')return Response.json([]);
    if(u.pathname==='/api/media/me')return Response.json({});
  });
  const community=['participation','discord','gm','media','records'];
  assert.deepEqual(all('#sections [data-section]').map(a=>a.dataset.section).slice(-community.length),community);
  assert.deepEqual(all('#section-picker option').map(o=>o.value).slice(-community.length),community);
  assert.ok(!calls.some(c=>c.u.pathname.startsWith('/api/media')||c.u.pathname.endsWith('/records')||c.u.pathname.endsWith('/gm-events')));
  for(const key of ['media','records']){
    assert.ok($('#section-picker option[value='+key+']'));await go(key);
    assert.equal($('#notice').textContent,'');
  }
  assert.ok(calls.some(c=>c.u.pathname==='/api/media'&&c.u.searchParams.get('creator')===server));
});
const gmRow={server,session:match.session,mission:'Operation Range',sequence:310,seconds:3803,occurredAt:1798588800000,
  action:'gm-take-control',target:'<b>Rifleman</b>',outcome:'applied',discord:null};
function gmPage(changes={}){
  return Response.json({events:[gmRow],total:1,missions:1,blocked:0,actions:{'gm-take-control':1},audit:false,next:null,...changes});
}
test('GM history loads only on demand, preserves filters and shows plain-text mission and target',async t=>{
  const {$,all,w,calls,go}=await boot(t,'/players?identity='+identity+'&period=7',u=>{
    if(u.pathname.endsWith('/player'))return Response.json({...data,sections:{gmEvents:true}});
    if(!u.pathname.endsWith('/gm-events'))return null;
    if(u.searchParams.has('cursor'))return gmPage({events:[{...gmRow,sequence:308,outcome:'blocked'}],total:2});
    if(u.searchParams.has('outcome'))return gmPage({events:[],total:0,actions:{},missions:0});
    return gmPage({actions:{'gm-move':1,'gm-take-control':2},total:2,next:'more'});
  },false,{public:'true'});
  assert.ok(!calls.some(c=>c.u.pathname.endsWith('/gm-events')));
  assert.ok($('#section-picker option[value=gm]'));
  await go('gm');
  const log=()=>calls.filter(c=>c.u.pathname.endsWith('/gm-events')).at(-1).u;
  assert.equal(log().pathname,'/api/session-data/game/player/gm-events');
  assert.equal(log().searchParams.get('identity'),identity);assert.ok(log().searchParams.has('since'));
  assert.equal($('.gm-results a').getAttribute('href'),'/sessions/'+server+'/'+match.session);
  assert.equal($('.gm-elapsed').textContent,'1:03:23');
  assert.equal($('.gm-when time').dateTime,new Date(gmRow.occurredAt).toISOString());
  assert.match($('.gm-results').textContent,/Take control/);assert.equal($('.gm-results b'),null);
  assert.equal($('[aria-label="GM action"] option:nth-child(2)').textContent,'Take control · 2');
  $('.gm-history .pager button').click();
  await until(()=>all('.gm-results tr[aria-current],.gm-results tbody tr').length===2);
  assert.equal(log().searchParams.get('cursor'),'more');
  assert.equal($('.gm-results .bad').textContent,'Blocked');
  const action=$('[aria-label="GM action"]');
  action.value='gm-take-control';action.onchange();
  await until(()=>!$('.surface[aria-busy]'));
  const search=$('[aria-label="Find a mission"]');search.value='Range';search.onkeydown({key:'Enter'});
  await until(()=>!$('.surface[aria-busy]'));
  const outcome=$('[aria-label="Result"]');outcome.value='failed';outcome.onchange();
  await until(()=>$('.gm-results .empty'));
  assert.ok(!log().searchParams.has('cursor'));
  assert.equal(log().searchParams.get('action'),'gm-take-control');
  assert.equal(log().searchParams.get('search'),'Range');
  assert.equal(log().searchParams.get('outcome'),'failed');
  assert.equal(w.location.hash,'#gm?action=gm-take-control&outcome=failed&search=Range');
  assert.equal(action.value,'gm-take-control');
});
test('Game Master only separates editor actions and requests from general administration',async t=>{
  const {$,calls,w}=await boot(t,path+'#gm',u=>{
    if(u.pathname.endsWith('/player'))return Response.json({...data,sections:{gmEvents:true}});
    if(!u.pathname.endsWith('/gm-events'))return null;
    const editor=u.searchParams.get('action')==='gm-*';
    return gmPage({actions:{'admin-tools':6,'game-master':2,'gm-take-control':3},total:editor?5:11,
      events:editor?[gmRow]:[{...gmRow,action:'admin-tools',outcome:'viewed',target:null}]});
  });
  assert.equal($('.gm-results .tag').textContent,'Viewed');
  const action=$('[aria-label="GM action"]');
  assert.equal(action.options[1].textContent,'Game Master only · 5');
  action.value='gm-*';action.onchange();
  await until(()=>!$('.surface[aria-busy]'));
  assert.equal(calls.filter(c=>c.u.pathname.endsWith('/gm-events')).at(-1).u.searchParams.get('action'),'gm-*');
  assert.equal(w.location.hash,'#gm?action=gm-*');
  assert.equal($('.gm-history .metrics div:nth-child(3) strong').textContent,'2');
  assert.equal($('.gm-results .tag').textContent,'Applied');
});
test('GM history links to an exact audit event and an existing Discord post only',async t=>{
  const discord='https://discord.com/channels/111111111111111111/222222222222222222/333333333333333333';
  const {$,all,calls}=await boot(t,path+'&server='+server+'&session='+match.session+'#gm?action=gm-take-control',u=>{
    if(u.pathname.endsWith('/player'))return Response.json({...data,sections:{gmEvents:true}});
    if(u.pathname.endsWith('/gm-events'))return gmPage({audit:true,events:[{...gmRow,discord},{...gmRow,discord:'https://other.test/'}]});
  });
  assert.equal($('.gm-results a').hash,'#admin?sequence=310');
  assert.equal(all('[aria-label="Open Discord log"]').length,1);
  assert.equal($('[aria-label="Open Discord log"]').href,discord);
  const req=calls.find(c=>c.u.pathname.endsWith('/gm-events')).u;
  assert.equal(req.pathname,'/api/account/game/player/gm-events');
  assert.equal(req.searchParams.get('session'),match.session);
  assert.equal(req.searchParams.get('action'),'gm-take-control');
  assert.equal($('[aria-label="Period"]'),null);
});
test('leaving GM events cancels outstanding requests without replacing the selected view',async t=>{
  let resolve;
  const waiting=new Promise(r=>{resolve=r;});
  const {$,calls,go}=await boot(t,path+'#gm',u=>{
    if(u.pathname.endsWith('/player'))return Response.json({...data,sections:{gmEvents:true}});
    if(u.pathname.endsWith('/gm-events'))return u.searchParams.has('search')?waiting:gmPage();
  });
  const field=$('[aria-label="Find a mission"]');field.value='slow';field.onkeydown({key:'Enter'});
  const pending=calls.at(-1);
  await go('combat');
  assert.ok(pending.opts.signal.aborted);
  resolve(gmPage());await new Promise(r=>setTimeout(r,5));
  assert.equal($('.gm-history'),null);
  assert.equal($('#sections [aria-current]').dataset.section,'combat');
});
test('mission page loads lazily and offers only available playback',async t=>{
  const {$,all,calls}=await boot(t,path+'#sessions');
  assert.equal(calls.filter(c=>c.u.pathname.endsWith('sessions')).length,1);
  assert.equal(all('a[aria-label=Playback]').length,1);
  assert.equal($('td[data-label="Longest kill"]').textContent,'425 m');
  assert.ok($('a[aria-label=Playback]').href.includes('recording=abc'));
  assert.ok($('.record-link').href.includes('server='+server));
  $('button[aria-label="Next page"]').click();
  await until(()=>$('button[aria-label="Previous page"]').disabled===false);
  const {u}=calls.findLast(c=>c.u.pathname.endsWith('sessions'));
  assert.equal(u.searchParams.get('offset'),'50');assert.equal(u.searchParams.get('compact'),'true');
});
test('safe weapon names, search and ammunition',async t=>{
  const {$,all}=await boot(t,path+'#weapons',url=>url.pathname.endsWith('/player')?Response.json({...data,name:'<img src=x>'}):null);
  assert.equal($('h1 img'),null);
  const input=$('input[type=search]');input.value='M16A2';input.oninput();
  assert.equal(all('tbody tr').length,1);
  $('.armory button.inline').click();assert.match($('#inspector').textContent,/M855/);
  $('#inspector button').click();$('button[aria-label="Find a stat"]').click();
  const find=$('#inspector input');find.value='M855';find.oninput();
  $('.stat-weapon').click();assert.match($('#inspector h2').textContent,/M16A2/);
});
const roleColors={'New Guy':0xf1c40f,Member:0x3498db,Voter:0x9b59b6,'Arma GM':0x00a7bc};
const tone=node=>node.style.getPropertyValue('--role-color');

test('voter time, role and Community help have separate aligned controls',async t=>{
  const row={...person,status:'Voter',votingSeconds:17*3600+180,lifetimeEligible:15*3600+17*60};
  const {$,all,calls}=await boot(t,path+'#participation',u=>u.pathname.endsWith('/participation')?
    Response.json({players:[row],roleColors}):null);
  assert.equal(all('.progress-track').length,1);
  const label=$('.progress-track .spread'),meter=$('progress');
  assert.equal(label.children.length,2);assert.equal(label.firstChild.textContent,'Voter');
  assert.equal(label.lastChild.textContent,'17h 3m / 3h');
  assert.equal(meter.value,10800);assert.equal(meter.max,10800);
  assert.equal(meter.getAttribute('aria-valuetext'),'17h 3m of 3h');
  for(const e of [meter,label.firstChild,$('#byline .tag bdi'),$('.community-title .tag bdi')])assert.equal(tone(e),'#9b59b6');
  assert.equal(tone($('.metrics .discord-role')),'#3498db');
  $('.community-title h2+button[aria-label="About Participation"]').click();
  assert.match($('#inspector').textContent,/20 lifetime hours.*3 eligible hours/);
  assert.equal(calls.some(c=>c.u.pathname.endsWith('/roles')),false);
});
test('New Guy progress uses lifetime Member time even in a short period',async t=>{
  const row={...person,status:'New Guy',eligibleSeconds:60,lifetimeEligible:15*3600+17*60};
  const {$,calls,go}=await boot(t,path+'&period=7#participation',u=>u.pathname.endsWith('/participation')?
    Response.json({players:[row],roleColors}):null);
  const meter=$('progress[aria-label="Member"]');
  assert.equal(meter.max,72000);assert.equal(meter.value,row.lifetimeEligible);
  assert.equal(tone(meter),'#3498db');
  assert.equal(tone($('#byline .tag bdi')),'#f1c40f');
  assert.match($('.progress-track').textContent,/15h 17m \/ 20h.*4h 43m left/);
  assert.match($('.metrics').textContent,/Member time1m/);
  assert.equal(tone($('progress[aria-label="Voter"]')),'#9b59b6');
  assert.ok(calls.find(c=>c.u.pathname.endsWith('/participation')).u.searchParams.has('since'));
  await go('medical');assert.equal($('#byline .tag').textContent,'New Guy');
});
test('Discord labels use validated colors and treat role names as text',async t=>{
  const roles=[{name:'Arma GM',color:0x00a7bc},{name:'<img src=x>',color:'red'},{name:'No color',color:0}];
  const {$,all}=await boot(t,path+'#discord',u=>u.pathname.endsWith('/roles')?Response.json({roles}):null);
  assert.equal(tone($('tbody .discord-role')),'#00a7bc');
  assert.equal(all('tbody .discord-role').length,1);
  assert.equal($('tbody img'),null);assert.match($('tbody').textContent,/<img src=x>/);
});
test('directory filters, profile access and staff record posting',async t=>{
  const {$,calls}=await boot(t,'/players?period=7',u=>u.pathname.endsWith('/players')?
    Response.json({players:[person],total:1,nextOffset:null,roleColors}):null);
  assert.equal(tone($('td .tag bdi')),'#3498db');
  assert.equal($('h1').textContent,'Player directory');
  assert.equal($('#context a'),null);
  assert.equal($('.player-hub [aria-current]').textContent,'Directory');
  assert.equal($('.player-hub a:last-child').search,'?view=leaderboard&period=7');
  const status=$('[aria-label="Community status"]');
  assert.equal(tone(status.querySelector('option[value="Voter"]')),'#9b59b6');
  status.value='Member';status.onchange();
  await until(()=>calls.some(c=>c.u.searchParams.get('status')==='Member')&&!$('.surface[aria-busy=true]'));
  assert.equal(tone(status),'#3498db');
  assert.ok(calls.at(-1).u.searchParams.has('since'));
  assert.match($('td a').href,/players\?identity=/);
  const mode=$('[aria-label="Player columns"]');mode.value='combat';mode.onchange();
  await until(()=>calls.some(c=>c.u.searchParams.get('sort')==='kills')&&!$('.surface[aria-busy=true]'));
  assert.match($('thead').textContent,/Grenades/);
  assert.match($('thead').textContent,/Longest kill/);assert.equal($('td a[href$="#combat"]').textContent,'425 m');
  const profileURL=new URLSearchParams($('td a[href$="#combat"]').search);
  assert.equal(profileURL.get('period'),'7');
  assert.equal(profileURL.get('status'),'Member');
  assert.equal(profileURL.get('columns'),'combat');
  assert.equal(calls.at(-1).u.searchParams.get('status'),'Member');
});
test('write permissions and CSRF for staff records',async t=>{
  const {$,calls}=await boot(t,'/players?identity='+identity+'#records',()=>null,true);
  const form=$('.record-editor form');form.querySelector('select').value='note';form.querySelector('select').onchange();
  form.querySelector('input').checked=true;form.querySelector('textarea').value='Test';
  await form.onsubmit({preventDefault(){}});
  const post=calls.find(c=>c.opts.method==='POST');
  assert.equal(post.opts.headers['X-CSRF-TOKEN'],'test-token');assert.equal(JSON.parse(post.opts.body).adminOnly,true);
});
test('legacy and empty dates never imply zero enemy kills',async t=>{
  const {$,calls,go}=await boot(t,path,u=>u.pathname.endsWith('/player')?Response.json({...data,
    service:{},bests:{},coverage:{observed:[0,0,0]},sessions:u.searchParams.has('since')?0:4,
    recent:recent.map(({match,seconds})=>({match,seconds}))}):null);
  assert.match($('.metrics').textContent,/Player kills · session/);
  const chart=$('[aria-label="Chart statistic"]');
  for(const key of ['longest','assists','confirmedRevives']){
    chart.value=key;chart.onchange();
    assert.equal(chart.value,key);assert.equal($('.trend-caption strong').textContent,'—');
    assert.equal($('.sample .column').classList.contains('unknown'),true);
  }
  const period=$('[aria-label=Period]');period.value='7';period.onchange();
  await until(()=>$('.empty'));assert.match($('.empty').textContent,/No missions/);
  assert.equal($('.best-row strong').textContent,'—');
  await go('medical');assert.equal($('#stat-teammates-confirmed-revives dd').textContent,'—');
  await go('combat');assert.equal($('#stat-kill-details-headshot-kills dd').textContent,'—');
  assert.equal(calls.filter(c=>c.u.pathname.endsWith('/player')).length,2);
});
test('aborted request cannot replace a newer period or error state',async t=>{
  let resolve;
  const slow=new Promise(done=>resolve=done);
  const {$,calls}=await boot(t,path,u=>u.pathname.endsWith('/player')&&u.searchParams.has('since')?slow:null);
  const period=$('[aria-label=Period]');period.value='7';period.onchange();
  period.value='all';period.onchange();
  await until(()=>!$('#workspace[aria-busy]'));
  assert.equal(calls.find(c=>c.u.pathname.endsWith('/player')&&c.u.searchParams.has('since')).opts.signal.aborted,true);
  resolve(Response.json({...data,name:'Stale'}));await delay(10);
  assert.equal($('h1').textContent,'Raven');
});
test('mission impacts stay separate from headshot kills and show gaps',async t=>{
  const {$}=await boot(t,path+'&server='+server+'&session='+match.session+'#combat',u=>u.pathname.endsWith('/player')?
    Response.json({...data,sessions:1,log:{revision:2,duration:300,
      stream:{closed:true,continuous:false,dropped:2,startedAt:match.startedAt,through:250},
      regions:{head:{dealt:3,received:1}}}}):null);
  assert.ok($('#workspace > .combat-activity:last-child'));
  assert.equal($('.hit-map dd').textContent,'3');
  assert.equal($('.hit-map svg').children.length,7);
  const select=$('[aria-label="Hit direction"]');select.value='received';select.onchange();
  assert.equal($('.hit-map dd').textContent,'1');
  $('button.coverage').click();assert.match($('#inspector').textContent,/Events dropped2/);
});
test('an unrecorded hit map shows both directions without zeroing unobserved hits',async t=>{
  const {$,all}=await boot(t,path+'&server='+server+'&session='+match.session+'#combat',u=>u.pathname.endsWith('/player')?
    Response.json({...data,sessions:1,log:{regions:{}}}):null);
  const select=$('[aria-label="Hit direction"]');
  for(const direction of ['dealt','received']){
    select.value=direction;select.onchange();
    assert.equal(all('.hit-map dd.unmeasured').length,7);
    assert.ok(all('.hit-map dd').every(x=>x.textContent==='—'));
  }
});
test('legacy weapon counts stay visible without inventing kill totals',async t=>{
  const {$}=await boot(t,path+'#weapons',u=>u.pathname.endsWith('/player')?
    Response.json({...data,coverage:{observed:[0,0,0]},service:{},bests:{},
      weapons:[{weapon:'M16.et',rounds:42,ammo:[],players:null,ai:null}]}):null);
  assert.match($('#workspace .stat-list').textContent,/Player—AI—/);
  assert.match($('.armory').textContent,/Player killsAI killsEnemy kills/);
  assert.match($('.armory tbody').textContent,/———42/);
  assert.match($('.armory').textContent,/Rounds/);
  $('.armory button.inline').click();assert.match($('#inspector').textContent,/Player kills—AI kills—Rounds42/);
});
test('unmeasured combat records stay visible and searchable across sections',async t=>{
  const {$,all,go}=await boot(t,path,u=>u.pathname.endsWith('/player')?Response.json({...data,
    coverage:{observed:[0,0,0]},service:{},bests:{},weapons:[]}):null);
  assert.equal(all('.best-row').length,3);
  assert.equal(all('a .best-row').length,0);
  assert.equal($('.best-row strong').textContent,'—');
  await go('combat');
  assert.match($('.metrics').textContent,/Longest kill—/);
  assert.match($('#workspace').textContent,/Vehicle destruction assists—/);
  $('button[aria-label="Find a stat"]').click();
  const input=$('#inspector input');
  for(const query of ['kill assists','confirmed headshot kills','longest kill distance','total damage dealt','total damage received',
    'friendly damage received','friendly damage dealt','enemy incapacitations caused','vehicles destroyed',
    'vehicle destruction assists','kills with explosives','first kill of the mission','longest kill streak','sprint distance','ADS','time spent aiming down sights','total damage dealt and received',
    'friendly damage dealt and received','distance traveled while sprinting']){
    input.value=query;input.oninput();
    assert.equal($('.stat-results strong')?.textContent,'—',query);
    assert.match($('.stat-results a').hash,/^#(combat|mobility)\/stat-/,query);
  }
  input.value='kills by individual weapon';input.oninput();assert.equal($('.stat-results a').hash,'#weapons');
  input.value='confirmed revives';input.oninput();
  assert.equal($('.stat-results a').hash,'#medical/stat-teammates-confirmed-revives');
  assert.equal($('.stat-results strong').textContent,'—');$('.stat-results a').click();
  await until(()=>document.activeElement?.id==='stat-teammates-confirmed-revives');
  assert.equal($('#stat-teammates-confirmed-revives dd').title,'Not recorded');
  assert.match($('.metrics').textContent,/Friendly treatments—Self treatments—Recoveries—Alive—/);
});
test('event log records link to their mission and explain partial coverage',async t=>{
  const {$,go}=await boot(t,path,u=>u.pathname.endsWith('/player')?Response.json({...data,
    coverage:{observed:[0,0,0],recovered:2,partialLogs:1,openLogs:1},service:{enemyPlayerKills:1,enemyAIKills:0},
    bests:{longestPlayerKillMetres:{match,value:486.5,fromLog:true}}}):null);
  assert.match($('.best-row').textContent,/Player · Event log486.5 m/);
  assert.match($('.best-row').closest('a').href,new RegExp(match.session));
  assert.match($('#workspace').textContent,/Teammates bandaged51/);
  $('button.coverage').click();assert.match($('#inspector').textContent,/Event log summaries2/);
  assert.match($('#inspector').textContent,/Finished matches with open logs1/);
  $('#inspector button').click();await go('combat');
  assert.match($('.metrics').textContent,/Enemy kills1Kill assists—Headshot kills—Longest kill486.5 m/);
  assert.equal($('#stat-enemy-players-longest-kill a').textContent,'486.5 m');
});
test('career hit locations switch directions and metrics for the selected date range',async t=>{
  const regions={head:{dealt:3,received:2,damageReceived:12.25,kills:2,deaths:1},
    upperTorso:{dealt:9,received:2,damageReceived:30,kills:0,deaths:0}};
  const {$,all}=await boot(t,path+'&period=30#combat',u=>u.pathname.endsWith('/player')?
    Response.json({...data,regions:u.searchParams.has('since')?regions:{},regionMissions:4}):null);
  assert.match($('.locations').textContent,/Hits by region · 4 missions/);
  assert.equal(all('.region-body [data-region]').length,7);
  assert.equal($('.region-list small').textContent,'25%');
  const measure=$('[aria-label="Location statistic"]'),direction=$('[aria-label="Hit direction"]');
  measure.value='kills';measure.onchange();
  assert.equal($('.region-data strong').textContent,'2');
  direction.value='received';direction.onchange();
  assert.equal(measure.options[2].text,'Deaths');
  assert.equal($('.region-data strong').textContent,'1');
  measure.value='damage';measure.onchange();
  assert.equal($('.region-data strong').textContent,'42.3');
  assert.equal($('.region-list dd').textContent,'12.3');
  assert.equal($('.region-list dd:last-child').textContent,'12.3');
  assert.equal(all('.region-list dd').at(-1).textContent,'0');
  $('.region-body [data-region]').onmouseenter();
  assert.ok($('.region-list .active'));
  $('.region-body [data-region]').onmouseleave();
  assert.ok(!$('.region-list .active'));
});

test('unlocated damage and a session-only hit count are never invented as kill locations',async t=>{
  const {$,all}=await boot(t,path+'#combat',u=>u.pathname.endsWith('/player')?
    Response.json({...data,regions:{},regionMissions:0}):null);
  assert.equal($('.region-data strong').textContent,'—');
  assert.ok(all('.region-list dd').every(e=>e.textContent==='—'));
  const measure=$('[aria-label="Location statistic"]');
  measure.value='kills';measure.onchange();
  assert.equal($('.region-data strong').textContent,'—');
});
test('career Activity scopes a selected opponent to their mission and restores the date filter',async t=>{
  const {$,calls}=await boot(t,path+'&period=30#combat',u=>u.pathname.endsWith('/player/activity')?
    Response.json({events:[{match,type:'kill',sequence:14,other:'rival',kind:'player',name:'Falcon',seconds:46,
      region:'upperTorso',weapon:'Rifle_M16.et'}]}):null);
  const latest=()=>calls.filter(c=>c.u.pathname.endsWith('/player/activity')).at(-1).u.searchParams;
  assert.ok(latest().has('since'));
  assert.ok($('#workspace > .combat-activity:last-child'));
  assert.match($('.combat-activity').textContent,/KilledFalconUpper torso/);
  $('.combat-activity button.inline').click();
  $('#inspector button.small').click();
  assert.equal(latest().get('session'),match.session);
  assert.equal(latest().get('opponent'),'rival');
  assert.equal(latest().get('identity'),identity);
  assert.ok(!latest().has('since'));
  await until(()=>!$('.combat-activity[aria-busy]'));
  $('[aria-label^="Clear opponent filter"]').click();
  assert.ok(latest().has('since')&&!latest().has('session'));
  await until(()=>!$('.combat-activity[aria-busy]'));
});

const rankedPlayers=Array.from({length:58},(_,i)=>({
  ...data,name:['Raven','Sparrow','Eagle','Kestrel'][i]??'Soldier '+i,identity:i?'user-'+i:identity,
  sessions:i===2?1:68-i,service:{...data.service,enemyAIKills:0,enemyPlayerKills:i<2?82:76-i,matchDeaths:i+1},
  ratios:{players:i<2?82:76-i,ai:0,deaths:i+1,playerDeaths:i,aiDeaths:1,missions:1}
}));
const boardURL='/players?view=leaderboard';
function boardData(u){
  if(u.pathname==='/api/session-data/game/leaderboard')return Response.json({players:rankedPlayers});
}

test('guest directory is the default, with public status and no account or voting details',async t=>{
  const {$,calls}=await boot(t,'/players',u=>u.pathname.endsWith('/players')?
    Response.json({players:[{...person,status:'New Guy',linked:undefined}],total:1,nextOffset:null,roleColors}):null,false,{public:'true'});
  assert.equal($('h1').textContent,'Player directory');
  assert.equal($('#context a'),null);
  assert.equal($('.player-hub a:last-child').search,'?view=leaderboard');
  assert.equal(calls[0].u.pathname,'/api/session-data/game/players');
  assert.ok(!calls.some(c=>c.u.pathname.includes('leaderboard')));
  assert.ok(!$('thead').textContent.includes('Eligible'));
  assert.equal($('td .tag').title,'');
});

test('public profile only uses gameplay reads and preserves the leaderboard return',async t=>{
  const {$,all,calls,go}=await boot(t,boardURL+'&category=players&identity='+identity+'#records',()=>null,false,{public:'true'});
  assert.equal($('#context'),null);
  assert.equal($('#sections [aria-current]').textContent,'Overview');
  assert.equal($('#recent-link'),null);
  assert.equal($('[href="#participation"]'),null);
  assert.deepEqual(all('#sections a').map(e=>e.dataset.section),['overview','combat','weapons','medical','mobility','roles','sessions']);
  await go('combat');await go('sessions');
  assert.ok(calls.every(c=>c.u.pathname.startsWith('/api/session-data/game/player')));
  assert.ok(!calls.some(c=>/participation|media|records|roles/.test(c.u.pathname)));
});

test('leaderboard applies multi-sort, keeps global rank through search and compares across pages',async t=>{
  const {$,all,calls,w}=await boot(t,boardURL,boardData,false,{public:'true',self:identity});
  const row=i=>all('tbody tr')[i];
  const cell=(i,j)=>row(i).cells[j].textContent;
  assert.equal($('h1').textContent,'Leaderboard');
  assert.equal($('.player-hub [aria-current]').textContent,'Leaderboard');
  assert.equal(all('tbody tr').length,50);
  assert.equal(cell(0,0),'1');assert.equal(cell(1,0),'1');assert.equal(cell(2,0),'3');
  assert.match($('.board-summary').textContent,/Your rank #1/);
  const sortDeaths=$('th [aria-label="Rank by Deaths"]');
  sortDeaths.dispatchEvent(new w.MouseEvent('click',{shiftKey:true}));
  assert.equal(cell(1,0),'2');assert.equal(row(0).querySelector('a').textContent,'Sparrow');
  assert.deepEqual(new URLSearchParams(w.location.search).getAll('order'),['-enemyKills','-matchDeaths']);
  row(0).querySelector('input').click();
  $('[aria-label="Next page"]').click();
  assert.equal(all('tbody tr').length,8);
  assert.equal(cell(0,0),'51');
  row(0).querySelector('input').click();
  const find=$('.leaderboard input[type=search]');find.value='Soldier 56';find.onkeydown({key:'Enter'});
  assert.equal(all('tbody tr').length,1);
  assert.equal(cell(0,0),'57');
  assert.equal(all('.board-chips button').length,2);
  const compare=all('.leaderboard .toolbar button').find(b=>b.textContent==='Compare');
  assert.ok(!compare.disabled);compare.click();
  assert.deepEqual(all('#inspector thead th').map(th=>th.textContent),['Stat','Sparrow','Soldier 50']);
  const q=$('#inspector input[type=search]');q.value='headshot';q.oninput();
  assert.match($('#inspector tbody').textContent,/Headshot kills/);
  $('#inspector [aria-label=Close]').click();
  $('.board-summary .small').click();
  assert.equal(find.value,'');assert.equal(w.document.activeElement.textContent,'Raven');
  assert.equal(calls.length,1);
});

test('leaderboard picks stats, weapons and roles, reverses ties on touch and preserves periods',async t=>{
  const {$,all,calls,w}=await boot(t,boardURL+'&period=30',boardData);
  assert.ok(calls[0].u.searchParams.has('since'));
  assert.equal($('.player-hub a').search,'?period=30');
  const mode=$('[aria-label="Leaderboard category"]');
  mode.value='weapons';mode.onchange();
  const weapon=$('[aria-label="All weapons"]');
  weapon.selectedIndex=1;weapon.onchange();
  assert.match($('thead').textContent,/Player kills/);
  assert.ok($('tbody .primary-stat').textContent!=='—');
  mode.value='roles';mode.onchange();
  const role=$('[aria-label="All roles"]');
  role.selectedIndex=1;role.onchange();
  assert.match($('thead').textContent,/Selections/);
  mode.value='locations';mode.onchange();
  const region=$('[aria-label="All regions"]');region.value='head';region.onchange();
  assert.ok($('tbody .primary-stat').textContent==='—');
  assert.equal($('tbody .place').textContent,'—');
  const columns=all('.leaderboard .toolbar button').find(b=>b.textContent==='Columns');
  columns.click();
  const find=$('#inspector input[type=search]');find.value='sprint';find.oninput();
  $('#inspector [aria-label="Rank by Sprint distance"]').click();
  assert.equal(mode.value,'custom');
  assert.match($('tbody .primary-stat').textContent,/51.2 km/);
  $('[aria-label="Sort by multiple stats"]').click();
  $('#inspector .pager button').click();
  const direction=$('[aria-label="Direction 1"]');
  direction.value='asc';direction.onchange();
  $('#inspector .accent').click();
  assert.equal($('th[aria-sort]').getAttribute('aria-sort'),'ascending');
  assert.equal(new URLSearchParams(w.location.search).getAll('order').length,2);
  const min=$('[aria-label="Minimum missions"]');min.value='20';min.onchange();
  assert.equal($('.leaderboard .pager [role=status]').textContent,'1–48 of 48');
  assert.match($('tbody a').getAttribute('href'),/category=custom/);
  assert.equal(calls.length,1);
  const period=$('[aria-label="Period"]');period.value='7';period.onchange();
  await until(()=>!$('#workspace[aria-busy=true]'));
  assert.equal(calls.length,2);
  assert.equal($('[aria-label="Leaderboard category"]').value,'custom');
  assert.equal($('th[aria-sort]').getAttribute('aria-sort'),'ascending');
});

test('unknown leaderboard options and empty results are safe',async t=>{
  const {$,calls}=await boot(t,boardURL+'&category=custom&field=__proto__&order=-toString&minimum=no&offset=-3',
    ()=>Response.json({players:[]}),false,{public:'true'});
  assert.match($('.leaderboard tbody').textContent,/No missions/);
  assert.equal($('th[aria-sort]').textContent,'Enemy kills');
  assert.equal(calls.length,1);
});

test('numeric columns filter together and Reset restores all players',async t=>{
  const {$,all,calls,w}=await boot(t,boardURL,boardData);
  $('[aria-label="Filter by stat"]').click();
  $('#inspector [aria-label="Minimum Enemy kills"]').value='76';
  $('#inspector [aria-label="Maximum Deaths"]').value='1';
  $('#inspector [aria-label="Minimum Longest kill (m)"]').value='300';
  $('#inspector form').onsubmit({preventDefault(){}});
  assert.equal(all('tbody tr').length,1);
  assert.equal($('tbody a').textContent,'Raven');
  assert.equal($('[aria-label="Filter by stat"]').getAttribute('aria-pressed'),'true');
  assert.match(w.location.search,/min0=76/);
  $('[aria-label="Remove filter for Deaths"]').click();
  assert.equal(all('tbody tr').length,2);
  $('[aria-label="Filter by stat"]').click();
  $('#inspector .pager button.small').click();
  assert.equal(all('tbody tr').length,50);
  assert.equal(calls.length,1);
});
test('a personal profile links directly to a preselected row with the same dates',async t=>{
  const {$}=await boot(t,path+'&period=30#combat');
  const target=$('[aria-label="View on leaderboard"]');
  assert.equal(target.pathname,'/players');
  const query=new URLSearchParams(target.search);
  assert.equal(query.get('period'),'30');
  assert.equal(query.get('view'),'leaderboard');
  assert.equal(query.get('focus'),identity);
  assert.equal(query.get('compare'),identity);
});
test('leaderboard shortcuts open and focus the right page even outside the top 50',async t=>{
  const {$,w}=await boot(t,boardURL+'&focus=user-56&compare=user-56',boardData);
  assert.equal(w.document.activeElement.textContent,'Soldier 56');
  assert.equal($('tbody .picked .place').textContent,'57');
  assert.ok($('tbody .picked input').checked);
  assert.ok(!w.location.search.includes('focus='));
});

test('a missing custom field cannot move a threshold to a different stat',async t=>{
  const {$,w,all}=await boot(t,boardURL+'&category=custom&field=weapons.absent.kills&field=sessions&min0=900&min1=20',boardData);
  assert.equal($('th[aria-sort]').textContent,'Missions');
  assert.equal(all('tbody tr').length,48);
  assert.equal(new URLSearchParams(w.location.search).get('min0'),'20');
  assert.ok(!w.location.search.includes('900'));
});
test('a missing weapon cannot apply its filters to all weapons',async t=>{
  const {$,all}=await boot(t,boardURL+'&category=weapons&subject=weapons.unknown&min0=900',boardData);
  assert.equal($('[aria-label="All weapons"]').value,'');
  assert.equal(all('tbody tr').length,50);
  assert.equal($('[aria-label="Filter by stat"]').getAttribute('aria-pressed'),'false');
});
test('profile shortcuts match canonical game UUIDs regardless of letter case',async t=>{
  const {$,w}=await boot(t,boardURL+'&focus='+identity.toUpperCase()+'&compare='+identity.toUpperCase(),boardData);
  assert.equal(w.document.activeElement.textContent,'Raven');
  assert.equal($('tbody .picked a').textContent,'Raven');
});

test('older periods start on measured medical, survival and vehicle columns and respect explicit unmeasured sorts',async t=>{
  const legacy={...rankedPlayers[0],service:{},totals:{bandagesOthers:8,driveMetres:101},bests:{},
    endings:{conscious:0,unconscious:0,dead:0},ratios:{missions:4,deathless:3}};
  const {$,w}=await boot(t,boardURL+'&category=aid',()=>Response.json({players:[legacy]}));
  const mode=$('[aria-label="Leaderboard category"]');
  assert.equal($('tbody .primary-stat').textContent,'8');
  assert.equal($('tbody .place').textContent,'1');
  $('th [aria-label="Rank by Treatments given"]').click();
  assert.equal($('tbody .place').textContent,'—');
  assert.equal(new URLSearchParams(w.location.search).get('order'),'-treatments');
  mode.value='survival';mode.onchange();
  assert.equal($('tbody .primary-stat').textContent,'75%');
  assert.equal($('tbody tr').cells[2].textContent,'—');
  mode.value='vehicles';mode.onchange();
  assert.equal($('tbody .primary-stat').textContent,'101 m');
  assert.ok($('th [aria-label="Rank by Vehicles destroyed"]'));
});
