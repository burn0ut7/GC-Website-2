import {test} from 'node:test';
import assert from 'node:assert/strict';
import {createRequire} from 'node:module';
import {readFileSync} from 'node:fs';
import {sessionOutcome,activityBins,combine,matchLength,participant,playersFor,range} from '../../dist/mission-stats.mjs';

const {JSDOM}=createRequire(import.meta.url)('jsdom');
const html=readFileSync(new URL('../../src/GC.Web/Pages/game-record.html',import.meta.url),'utf8');
const server='11111111-1111-1111-1111-111111111111',session='22222222-2222-2222-2222-222222222222';
const route='/sessions/'+server+'/'+session,api='/api/session-data/game'+route;
const path='/api/session-data/missions/'+server+'/'+session;
const match={server,session,startedAt:1798588800,name:'Operation Silver Birch'};
const metadata={serverName:'Global Conflicts',missionName:match.name,world:'Worlds/Arland.ent',author:'Atlas',
  description:'A Ranger platoon raids the airfield on Arland.',endTitle:'Victory',endMessage:'The platoon reached the extraction point.',
  winningFactions:['US'],commanders:[{name:'Eagle',identity:'one',faction:'US'}],
  factions:[{key:'US',name:'US Army'},{key:'USSR',name:'Soviet Army'}],observedSeconds:9199.7,
  phases:[{phase:'PREGAME',sessionSeconds:0},{phase:'SLOTTING',sessionSeconds:128.34},{phase:'BRIEFING',sessionSeconds:151.31},
    {phase:'GAME',sessionSeconds:154.7},{phase:'POSTGAME',sessionSeconds:5674.7}]};
test('graded match results preserve the winning coalition and draw has no winner',()=>{
  for(const grade of ['Decisive victory','Victory','Pyrrhic victory']){
    const result={...metadata,winningFactions:['US','UK'],outcomeLabel:grade};
    assert.deepEqual(sessionOutcome(result,'completed'),['Outcome','US Army & British Military · '+grade]);
  }
  assert.deepEqual(sessionOutcome({outcomeLabel:'Draw',winningFactions:[]},'completed'),['Outcome','Draw']);
  assert.deepEqual(sessionOutcome(metadata,'completed'),['Winning team','US Army']);
});

test('the report gives each faction its own grade and replaces an older title',async t=>{
  const record={...report,metadata:{...metadata,outcomeLabel:'Pyrrhic victory',endTitle:'Stale title',
    factionResults:{US:'Pyrrhic victory',USSR:'Pyrrhic defeat'}}};
  const {w}=await boot(t,route,u=>u.pathname===api?Response.json(record):null);
  const text=w.document.body.textContent;
  assert.match(text,/US Army.*Pyrrhic victory/s);
  assert.match(text,/Soviet Army.*Pyrrhic defeat/s);
  assert.doesNotMatch(text,/Stale title/);
});

const regions={head:{dealt:5,received:1,damageDealt:270,damageReceived:12.4,kills:2,deaths:0},
  upperTorso:{dealt:12,received:4,damageDealt:520,damageReceived:90,kills:2,deaths:1},
  leftArm:{dealt:2,received:0,damageDealt:30,damageReceived:0,kills:0,deaths:0},
  lowerTorso:{dealt:5,received:2,damageDealt:137,damageReceived:42,kills:1,deaths:0}};
const roster=['Eagle','Kestrel','Raven','Swift'].map((name,i)=>({
  identity:['one','two','three','four'][i],name,faction:i<3?'US':'USSR',role:['Rifleman','Medic','Machine Gunner','Rifleman'][i]+'.et',
  group:i<3?'Alpha 1':'Bravo 1',totals:{shots:[57,12,111,15][i],aiKills:i,kills:0,deaths:0,playSeconds:3000-i*135,walkMetres:810-i*50,
    bandagesOthers:i===1?1:0,leaderMissions:i===0?1:0,commanderMissions:i===0?1:0},
  service:{enemyPlayerKills:0,enemyAIKills:i,killAssists:0,aiKillAssists:i===2?2:0,damageDealt:127+i*41,
    damageReceived:42,matchDeaths:0,headshotKills:i<2?0:1,matchShots:[57,12,111,15][i],longestKillStreak:i,
    friendlyBandages:i===1?1:0,friendlySaline:0,friendlyMorphine:0,friendlyTourniquets:0,patients:i===1?1:0,
    explosiveKills:0,adsSeconds:120,sprintMetres:406,aliveSeconds:3200},
  bests:i?{longestAIKillMetres:{value:755-i*110,weapon:'Rifle_M16A2.et'}}:{},
  regions:i===1?regions:{},coverage:{},endings:{conscious:1,unconscious:0,dead:0},
  weapons:[{weapon:'Rifle_M16A2.et',players:0,ai:i,rounds:[57,12,111,15][i]}]
}));
const report={serverId:server,sessionId:session,startedAt:match.startedAt,status:'completed',missionName:match.name,
  metadata,recordedPlayers:4,editTag:'tag',catalogId:session,
  totals:{shots:195,aiKills:6,walkMetres:2940,kills:0,deaths:0,bandagesOthers:1,playSeconds:11190},
  scoreboard:{players:roster,regions,patients:1},profiles:false,profileIdentities:[],adminEvents:false,
  summary:{recordingIds:['north','south'],eventTypes:{shot:195,damage:74,aiKill:6},eventCount:275,
    streams:{session:{available:true,closed:true,metadata:{startedAt:match.startedAt}},stats:{available:true},history:{available:true}},
    activity:[...[1,3,2,5,8,3,10,8,2,3,1,1,6,12,19,24,6,3,1,4,9,13,5,2,4,7,3,13,11,5,1].map((count,i)=>({type:'shot',minute:i*3+2,count})),
      {type:'damage',minute:3,count:74},{type:'aiKill',minute:23,count:6}]}};
function player(p){
  return {...p,sessions:1,coverage:{observed:[1,1,1]},regions,regionMissions:1,
    bests:Object.fromEntries(Object.entries(p.bests).map(([k,v])=>[k,{...v,match}])),
    roles:[{name:'Rifleman',seconds:2400,selections:1}],factions:[{faction:p.faction,seconds:2400}],
    assignments:[{role:p.role,group:p.group,faction:p.faction,from:5,until:2405,seconds:2400}],
    recent:[{match,seconds:2400,state:'conscious'}],
    weapons:p.weapons.map(w=>({...w,ammo:[{projectile:'M855.et',magazine:'STANAG.et',rounds:12}]}))};
}
let version=0;
const wait=ms=>new Promise(resolve=>setTimeout(resolve,ms));
async function until(condition){
  for(let i=0;i<100;i++){if(condition())return;await wait(5);}
  assert.fail('Report did not settle. '+document.querySelector('main').textContent.trim().slice(0,310));
}
async function boot(t,url=route,custom=()=>null){
  const dom=new JSDOM(html,{url:'https://example.test'+url,pretendToBeVisual:true});
  const w=dom.window,d=w.document,calls=[];
  const $=s=>d.querySelector(s),all=s=>[...d.querySelectorAll(s)];
  w.HTMLDialogElement.prototype.showModal=function(){this.open=true;};
  w.HTMLDialogElement.prototype.close=function(){this.open=false;};
  const fetch=async(input,options={})=>{
    const u=new URL(input,w.location),p=u.pathname;
    calls.push({u,options});
    const res=custom(u,options);
    if(res)return res;
    if(p===api)return Response.json(report);
    if(p===api+'/player')return Response.json(player(roster.find(r=>r.identity===u.searchParams.get('identity'))));
    if(p===api+'/player/activity'){
      const incoming={match,sequence:13,type:'kill',incoming:true,seconds:160,other:'one',name:'Eagle',kind:'player',
        region:'leftArm',credit:'lastPlayerDamage',weapon:'Rifle_M16A2.et'};
      const hit={match,sequence:10,type:'damage',incoming:false,seconds:140,other:'ai:275',kind:'ai',unit:'Rifleman.et',
        region:'lowerTorso',damage:12.5,weapon:'Rifle_M16A2.et'};
      const kill={...hit,type:'aiKill',sequence:11,seconds:142,region:'upperTorso',damage:null};
      return Response.json({events:u.searchParams.get('kind')==='dealt'?[hit]:[incoming,kill],next:null});
    }
    if(p===path+'/hit-locations')return Response.json({13:'leftArm',11:'upperTorso'});
    if(p===path+'/players')return Response.json({players:roster,nextAfter:null});
    if(p===path+'/events')return Response.json({events:[{sequence:1,sessionSeconds:133,type:'shot',actor:'one',
      actorName:'Eagle',targetName:'Target',weapon:'Rifle_M16A2.et'}],nextAfterSequence:null});
    if(p==='/api/session-data/game/sessions')return Response.json({sessions:[{...report,missionId:session,map:'Arland',
      recordingIds:['north','south']}],nextOffset:null});
    if(p==='/api/me')return Response.json({name:'Eagle'});
    if(p==='/api/account/steam')return Response.json({connection:{status:'matched'}});
    return new Response(null,{status:403});
  };
  const overrides={document:d,window:w,location:w.location,history:w.history,Option:w.Option,fetch};
  const previous=Object.fromEntries(Object.keys(overrides).map(k=>[k,globalThis[k]]));
  Object.assign(globalThis,overrides);t.after(()=>{w.close();Object.assign(globalThis,previous);});
  await import('../../dist/game-record.js?test='+ ++version);
  const ready=()=>!$('#workspace[aria-busy=true]')&&!$('.surface[aria-busy=true]');
  const go=async key=>{
    const hash=key.startsWith('#')?key:'#'+key;
    if(w.location.hash!==hash){
      const changed=new Promise(resolve=>w.addEventListener('hashchange',resolve,{once:true}));
      w.location.hash=hash;await changed;
    }
    await until(ready);
  };
  await until(ready);
  return {$,all,w,dom,calls,go};
}

test('mission measurements preserve scope, maxima, unique patients and minute boundaries',()=>{
  assert.equal(matchLength(metadata),5520);
  assert.equal(matchLength({}),null);
  const players=playersFor({...report.scoreboard,players:roster.map(p=>({...p,service:{...p.service,patients:1}}))},metadata);
  const total=combine(players,report.totals,report.scoreboard);
  assert.equal(range(total),645);
  assert.equal(total.service.longestKillStreak,3);
  assert.equal(total.service.patients,1);
  assert.equal(total.weapons.length,1);
  assert.equal(total.weapons[0].rounds,195);
  const bins=activityBins([{minute:0,type:'shot',count:7},{minute:3,type:'shot',count:2},{minute:3,type:'damage',count:9}],'shot',5700);
  assert.ok(bins.length<=40);
  assert.deepEqual(bins.slice(0,2),[{start:0,end:180,value:7},{start:180,end:360,value:2}]);
});

test('overview opens a time-filtered timeline and switches between recordings',async t=>{
  const {$,all,calls,go}=await boot(t);
  assert.equal($('#title').textContent,match.name);
  assert.equal($('#sections [aria-current]').dataset.section,'overview');
  assert.equal($('.standout a').textContent,'Kestrel');
  assert.equal($('.standout strong').textContent,'645 m');
  assert.deepEqual(all('.metrics strong').map(e=>e.textContent),['US Army','4','1h 32m','6']);
  assert.ok(!calls.some(c=>c.u.pathname.endsWith('/events')||c.u.pathname.endsWith('/player')));
  assert.ok(!$('#sections [data-section=admin]'));
  const pick=$('[aria-label="Choose recording"]');
  pick.value='south';pick.onchange();
  assert.match($('#playback .accent').href,/recording=south/);
  assert.ok($('#workspace > .profile-split:last-child > .surface:last-child .activity-chart'));
  const type=$('[aria-label="Combat activity"]');
  type.value='damage';type.onchange();
  assert.equal($('.activity-caption strong').textContent,'74');
  await go($('.activity-bars a').hash);
  const u=calls.at(-1).u;
  assert.equal(u.pathname,path+'/events');
  assert.equal(u.searchParams.get('type'),'damage');
  assert.equal(u.searchParams.get('fromSeconds'),'180');
  assert.equal(u.searchParams.get('beforeSeconds'),'360');
  assert.equal($('.event-people a').hash,participant('one'));
  $('.timeline-result .inline').click();
  assert.match($('#inspector').textContent,/M16A2/);
  $('#inspector .compact').click();
  $('.time-filter').click();
  await until(()=>!$('.surface[aria-busy]'));
  assert.ok(!calls.at(-1).u.searchParams.has('fromSeconds'));
  const input=$('input[type=search]');input.value='M16A2';input.onkeydown({key:'Enter'});
  assert.equal(calls.at(-1).u.searchParams.get('search'),'M16A2');
  await until(()=>!$('.surface[aria-busy]'));
});

test('mission totals and weapons drill into named players and scoped individual statistics',async t=>{
  const {$,all,calls,go}=await boot(t,route+'#combat');
  $('.region-body [data-region="head"]').dispatchEvent(new window.MouseEvent('click'));
  assert.equal($('#inspector tbody a').hash,participant('two','combat'));
  assert.equal($('#inspector tbody td:last-child').textContent,'5');
  $('#inspector .compact').click();
  const type=$('[aria-label="Location statistic"]');
  type.value='kills';type.onchange();
  $('.region-list button').click();
  assert.equal($('#inspector tbody td:last-child').textContent,'2');
  $('#inspector .compact').click();
  const best=$('[aria-label^="Enemy AI · Longest kill"]');
  assert.equal(best.textContent,'645 m');best.click();
  assert.equal($('#inspector tbody a').textContent,'Kestrel');
  await go($('#inspector tbody a').hash);
  assert.equal($('.player-name h2').textContent,'Kestrel');
  assert.ok(!$('#inspector').open);
  assert.ok(!$('.player-heading a[href^="/players"]'));
  assert.ok(!$('.hit-map'));
  assert.ok($('#workspace > .combat-activity:last-child'));
  assert.match($('.combat-activity').textContent,/Killed byEagleLeft arm/);
  assert.match($('.combat-activity').textContent,/KilledRifleman · AI 275Upper torso/);
  $('.combat-activity .inline').click();
  assert.match($('#inspector').textContent,/Hit locationLeft arm/);
  assert.match($('#inspector').textContent,/Earlier damage/);
  $('#inspector button.small').click();
  assert.equal(calls.at(-1).u.searchParams.get('opponent'),'one');
  assert.equal(calls.at(-1).u.searchParams.get('kind'),'all');
  await until(()=>!$('.combat-activity[aria-busy]'));
  $('[aria-label^="Clear opponent filter"]').click();
  assert.ok(!calls.at(-1).u.searchParams.has('opponent'));
  const mode=$('[aria-label="Combat events"]');mode.value='dealt';mode.onchange();
  await until(()=>$('td.hit-location')?.textContent==='Lower torso');
  assert.match($('.combat-activity').textContent,/12.5/);
  assert.equal($('.player-tabs [aria-current]').textContent,'Combat');
  assert.equal(calls.at(-1).u.searchParams.get('identity'),'two');
  await go(participant('two'));
  assert.ok($('#workspace > .combat-activity:last-child'));
  assert.equal($('a[href="#player/two/roles"]').hash,participant('two','roles'));
  assert.ok(!$('#workspace a[href="#combat"]'));
  for(const key of ['weapons','medical','mobility','roles']){
    await go(participant('two',key));
    assert.ok($('.player-tabs [aria-current]'));
  }
  assert.match($('#workspace').textContent,/Assignments/);
  assert.equal(calls.filter(c=>c.u.pathname===api+'/player').length,1);
  await go('weapons');
  assert.equal($('tbody td:last-child').textContent,'195');
  $('tbody button.inline').click();
  assert.equal(all('#inspector tbody tr').length,4);
  assert.equal($('#inspector tbody a').hash,participant('four','weapons'));
  await go('medical');
  assert.match($('#workspace').textContent,/Confirmed revives—/);
  await go('mobility');
  assert.match($('#workspace').textContent,/2.94 km/);
  await go('details');
  assert.match($('#workspace').textContent,/Mission phases/);
});

test('roster filters survive viewing a player and private links follow permissions',async t=>{
  const {$,all,go}=await boot(t,route+'#players',u=>u.pathname===api?
    Response.json({...report,profiles:true,adminEvents:true,summary:{...report.summary,eventTypes:{admin:42}}}):null);
  const input=$('#workspace input');
  input.value='kest';input.oninput();
  const mode=$('[aria-label="Player statistics"]');
  mode.value='combat';mode.onchange();
  assert.equal(all('tbody tr').length,1);
  assert.ok($('#sections [data-section=admin]'));
  await go($('tbody a').hash);
  assert.match($('[aria-label="Player profile"]').href,/\/players\?identity=two$/);
  await go($('[aria-label="Next player"]').hash);
  assert.equal($('.player-name h2').textContent,'Raven');
  assert.equal($('.player-tabs [aria-current]').textContent,'Combat');
  await go('players');
  assert.equal($('#workspace input').value,'kest');
  assert.equal($('[aria-label="Player statistics"]').value,'combat');
  await go('admin');
  assert.ok($('[aria-label="Include routine admin actions"]'));
});

test('an authorized GM link starts at the matching action and can clear the selection',async t=>{
  const {$,calls,w}=await boot(t,route+'#admin?sequence=310',u=>{
    if(u.pathname===api)return Response.json({...report,adminEvents:true,summary:{...report.summary,eventTypes:{admin:42}}});
    if(u.pathname===path+'/events')return Response.json({events:[{sequence:310,sessionSeconds:90,type:'admin',
      actor:'one',detail:'gm-spawn | unit | applied'}]});
  });
  const events=()=>calls.filter(c=>c.u.pathname===path+'/events').at(-1).u.searchParams;
  assert.equal(events().get('afterSequence'),'309');assert.equal(events().get('type'),'admin');
  assert.equal(events().get('significantAdminOnly'),null);
  assert.ok($('.timeline-result tr[aria-current=true]'));
  $('[aria-label="Clear selected event"]').click();
  await until(()=>!$('.surface[aria-busy=true]'));
  assert.equal(events().get('afterSequence'),'0');assert.ok(!w.location.hash.includes('sequence='));
  assert.equal($('.timeline-result tr[aria-current]'),null);
});
test('stale or malformed player links cannot replace a newer screen or request another identity',async t=>{
  let release;
  const pending=new Promise(resolve=>{release=resolve;});
  const {$,go,w,calls}=await boot(t,route+'#player/%25%xy',u=>u.pathname===api+'/player'?pending:null);
  assert.ok($('table[aria-label="Mission players"]'));
  assert.ok(!calls.some(c=>c.u.pathname.endsWith('/player')));
  w.location.hash=participant('one');
  await until(()=>calls.some(c=>c.u.pathname.endsWith('/player')));
  const request=calls.at(-1);await go('combat');
  assert.ok(request.options.signal.aborted);
  release(Response.json(player(roster[0])));await wait(10);
  assert.ok($('.locations'));assert.ok(!$('.player-name'));
});

test('a legacy mission keeps totals, empty maps, playback and admin links honest',async t=>{
  const old={...report,summary:null,scoreboard:{players:roster.map(p=>({...p,service:{},bests:{},weapons:[]}))}};
  const {$,all,go}=await boot(t,route+'#admin',u=>u.pathname===api?Response.json(old):null);
  assert.ok($('[aria-label="Playback unavailable"]').disabled);
  assert.equal($('#sections [aria-current]').dataset.section,'overview');
  assert.equal(all('.metrics strong').at(-1).textContent,'195');
  assert.match($('#workspace').textContent,/Kills · session/);
  await go('combat');
  assert.equal($('.region-data strong').textContent,'—');
  assert.equal(all('.region-list dd').length,7);
  assert.ok(!all('.region-list dd').some(n=>n.textContent!=='—'));
  assert.equal($('[aria-label^="Session totals · Shots fired"]').textContent,'195');
});

test('play history preserves query filters, sorting and a direct link to recording selection',async t=>{
  const {$,calls}=await boot(t,'/sessions?search=birch&replay=true&mine=true');
  await until(()=>$('tbody .strong'));
  assert.equal($('tbody .strong').pathname,route);
  assert.equal($('tbody [aria-label^="Play "]').hash,'#playback');
  const list=()=>calls.filter(c=>c.u.pathname==='/api/session-data/game/sessions').at(-1).u.searchParams;
  assert.equal(list().get('search'),'birch');assert.equal(list().get('mine'),'true');
  assert.equal(list().get('replay'),'true');
  $('thead button').click();
  assert.equal(list().get('sort'),'mission');assert.equal(list().get('direction'),'asc');
  await until(()=>!$('.surface[aria-busy]'));
  $('[aria-label="Clear filters"]').click();
  assert.ok(!list().has('replay')&&!list().has('search'));
  await until(()=>!$('.surface[aria-busy]'));
});

test('editing stays behind management access and retrieves the complete set of assignments on demand',async t=>{
  const {$,calls}=await boot(t,route+'#edit',u=>u.pathname==='/api/session-management/access'?new Response(null,{status:204}):null);
  await until(()=>$('.session-edit-form')&&calls.some(c=>c.u.pathname===path+'/players'));
  assert.ok($('#inspector').open);
  assert.ok($('[aria-label^="Delete play record"]'));
  assert.ok(calls.every(c=>!c.options.method));
});
test('timeline names only verified hit locations, including the target side of a kill',async t=>{
  const {all,$}=await boot(t,route+'#timeline?identity=one',u=>u.pathname===path+'/events'?
    Response.json({events:[
      {sequence:10,type:'damage',actor:'one',target:'two',damageType:3,reportedDamage:12,hitRegion:'rightLeg'},
      {sequence:11,type:'kill',actor:'one',target:'two',hitRegion:'head'},
      {sequence:12,type:'death',actor:'three',target:'one',hitRegion:'head'},
      {sequence:13,type:'death',actor:'three',target:'one'}
    ]}):null);
  const events=all('.timeline-result tbody tr');
  assert.match(events[0].textContent,/Right leg/);
  assert.match(events[1].textContent,/Upper torso/);
  assert.doesNotMatch(events[2].textContent,/Head/);
  assert.match(events[3].textContent,/Left arm/);
  events[3].querySelector('button').click();
  assert.match($('#inspector').textContent,/Hit locationLeft arm/);
  assert.ok(!$('#inspector svg[data-region]'));
});
