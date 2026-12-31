// In-memory DOM fixtures only. All HTTP responses are synthetic.
import {test} from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {createRequire} from 'node:module';
import {setTimeout as wait} from 'node:timers/promises';
import {historyMatches,historyDay,lastPlayedDate,needsReview,noRecordedPlays} from '../../dist/mission-history.mjs';
import {createMissionBrowser} from '../../dist/mission-browser.mjs';
const {JSDOM}=createRequire(import.meta.url)('jsdom');
const now=Date.parse('2026-12-29T12:00:00Z');
const fresh={id:'zero',displayName:'Zero',author:'',type:'COOP',description:'',tags:[],mods:[],maxPlayers:10,
  playCount:0,nativeRecords:0,legacyPlayCount:0,regularMission:true,chartSamples:0};
const ready={id:fresh.id,installed:true,missingAddons:[]};
const old={...fresh,id:'old',displayName:'Old',legacyPlayCount:5,playCount:5,hasLegacyEntry:true,lastPlayedDay:'2025-07-01'};
const review={...fresh,id:'check',displayName:'Review',chartSamples:3};
const pack={available:true,checkedAt:'2026-12-29T12:00:00Z',version:'1.0.19',missions:[ready,{...ready,id:'old',installed:false}]};

const timed={...fresh,id:'timed',displayName:'Timed',playCount:1,nativeRecords:1,
  lastPlayedAt:new Date(2025,7,2,17,37,11).getTime()/1000};
test('Last played shows a short calendar date while sorting keeps the seconds',()=>{
  assert.equal(lastPlayedDate(fresh),'—');
  assert.equal(lastPlayedDate(old),'Jul 1, 2025');
  assert.equal(lastPlayedDate({...old,lastPlayedAt:Date.parse('2025-07-01T00:00:00Z')/1000}),'Jul 1, 2025');
  const later={...timed,id:'later',lastPlayedAt:timed.lastPlayedAt+1};
  assert.equal(lastPlayedDate(timed),'Aug 2, 2025');
  assert.equal(lastPlayedDate(later),'Aug 2, 2025');
  const browser=createMissionBrowser({modNames:[],missions:[timed,later]});
  const fields={type:[],map:[],author:[],label:[],mod:[]};
  assert.deepEqual(browser.find(fields,{sort:'last',direction:'desc'}).map(m=>m.id),['later','timed']);
});

test('installation, chart and actual play history are independent',()=>{
  assert.ok(noRecordedPlays(fresh));
  assert.ok(needsReview(review) && !noRecordedPlays(review));
  assert.ok(needsReview({...fresh,nativeRecords:2}));
  assert.ok(historyMatches(fresh,ready,'first','addons',now));
  for(const p of [undefined,{...ready,missingAddons:null},{...ready,missingAddons:['terrain']},{...ready,identityChanged:true}]){
    assert.ok(!historyMatches(fresh,p,'first','',now));
  }
  assert.ok(!historyMatches(fresh,ready,'none','new',now));
  const added={...ready,addedAt:'2026-12-26T12:00:00Z'};
  assert.ok(!historyMatches(old,added,'legacy','new',now));
  assert.ok(historyMatches(old,{...added,newMods:[0]},'legacy','new',now));
  assert.ok(!historyMatches(old,added,'none','new',now));
  assert.ok(!historyMatches(fresh,{...added,addedAt:'2026-11-01T00:00:00Z'},'','new',now));
  assert.ok(!historyMatches({...old,lastUpdated:'2026-11-01'},ready,'updated','',now));
});

const getText=file=>readFileSync(new URL('../../dist/'+file,import.meta.url),'utf8');
function setup(path,respond){
  const archive=path.startsWith('/missions/archive');
  const dom=new JSDOM(getText(archive?'mission-archive.html':'missions.html'),{
    url:'https://new.globalconflicts.net'+path,runScripts:'outside-only'});
  const w=dom.window;
  for(const key of ['window','document','location','history','Option','FormData','AbortController','sessionStorage','HTMLElement','HTMLInputElement','Element','Event']){
    globalThis[key]=w[key];
  }
  w.eval(getText('table-controls.js'));
  globalThis.GCTables=w.GCTables;
  globalThis.fetch=async(input,init)=>{
    assert.ok(!init?.method || init.method==='GET');
    const u=new URL(input,w.location.origin);
    const data=respond(u);
    return new Response(JSON.stringify(data),{status:data===undefined?403:200,headers:{'content-type':'application/json'}});
  };
  return {w,$:id=>w.document.getElementById((archive?'archive':'')+id)};
}
async function until(predicate){
  for(let i=0;i<150;i++){if(predicate())return;await wait(10);}
  assert.fail('UI fixture did not settle');
}

test('first picks, old plays and review filters in the catalog',async()=>{
  const {w,$}=setup('/missions?history=first',u=>{
    if(u.pathname==='/api/catalog/installations')return pack;
    if(u.pathname==='/api/catalog/browse')return {modNames:[],missions:[fresh,old,review,timed]};
    if(u.pathname==='/api/catalog/status')return {sources:[]};
  });
  const original=globalThis.setInterval;
  try{
    globalThis.setInterval=()=>0;
    await import('../../dist/missions.js?test=listing');
    await until(()=>$('missions').rows.length===1);
    const choose=(which,v)=>{const field=$('filter-'+which);field.value=v;field.dispatchEvent(new w.Event('change',{bubbles:true}));};
    assert.equal($('missions').querySelector('a').textContent,'Zero');
    choose('history','review');
    assert.equal($('missions').querySelector('a').textContent,'Review');
    assert.equal($('missions').querySelector('.history-label'),null);
    choose('history','legacy');choose('server','addons');
    assert.equal(w.location.search,'?history=legacy&server=addons');
    assert.match($('missions').textContent,/Not in installed pack/);
    assert.equal($('missions').rows[0].cells[6].textContent,historyDay('2025-07-01'));
    assert.equal($('missions').rows[0].cells[7].textContent,'5');
    $('filters').reset();await wait(5);
    assert.equal($('missions').rows.length,4);
    const row=Array.from($('missions').rows).find(r=>r.querySelector('a').textContent==='Timed');
    assert.equal(row.cells[6].textContent,'Aug 2, 2025');
    assert.equal(w.location.search,'');
  }finally{globalThis.setInterval=original;w.close();}
});

test('staff Add opens one dialog and saves a standalone mod through the pack endpoint',async()=>{
  const {w,$}=setup('/missions',u=>{
    if(u.pathname==='/api/catalog/browse')return {modNames:[],missions:[fresh]};
    if(u.pathname==='/api/catalog/status')return {sources:[]};
    if(u.pathname==='/api/catalog/installations')return pack;
    if(u.pathname==='/api/mission-launch/packs')return {};
    if(u.pathname==='/api/auth/csrf')return {token:'fixture'};
  });
  const original=globalThis.setInterval,read=globalThis.fetch,posts=[];
  try{
    globalThis.setInterval=()=>0;
    globalThis.fetch=async (url,init)=>{
      if(url==='/api/mission-launch/manual' && init.method!=='POST')return new Response(null,{status:204});
      if(init.method==='POST'){
        posts.push([url,init.headers['X-CSRF-TOKEN'],JSON.parse(init.body)]);
        return new Response(JSON.stringify({id:'shared-pack'}));
      }
      return read(url,init);
    };
    $('manualDialog').showModal=function(){this.open=true;};
    await import('../../dist/missions.js?test=staff-add');
    await until(()=>!$('addMission').hidden && $('missions').rows.length);
    assert.ok($('filters').contains($('addMission')));
    $('addMission').click();
    assert.ok($('manualDialog').open);
    const pick=value=>$('entryKind').querySelector('input[value="'+value+'"]').click();
    pick('pack');
    $('packName').value='Extra';
    $('packMods').value='0123456789ABCDEF';
    $('saveEntry').click();
    await until(()=>$('packStatus').textContent.includes('saved'));
    assert.deepEqual(posts,[['/api/mission-launch/packs','fixture',{label:'Extra',modIds:['0123456789ABCDEF']}]]);
    pick('manual');
    assert.equal($('modePack').value,'shared-pack');
    assert.ok(!$('saveEntry').disabled);
  }finally{globalThis.setInterval=original;w.close();}
});

test('New missions ignores baseline imports and preserves download and session warnings',async()=>{
  const since=days=>new Date(Date.now()-days*86400000).toISOString();
  const added={...fresh,id:'added',displayName:'New one',afterInitialSync:true,catalogSince:since(5)};
  const newer={...added,id:'latest',displayName:'Newer',catalogSince:since(1),nativeRecords:2};
  const baseline={...added,id:'baseline',displayName:'Baseline',afterInitialSync:false,lastUpdated:since(2)};
  const initial={...added,id:'initial',hasLegacyEntry:true,displayName:'Old website entry'};
  const older={...added,id:'stale',displayName:'Out of window',catalogSince:since(31)};
  const played={...added,id:'played',displayName:'Played',playCount:1,lastUpdated:since(1)};
  const excluded=['TRNG','TEST','BROKEN'].map(type=>({...fresh,id:type,type,displayName:type,regularMission:false}));
  const missions=[added,newer,baseline,initial,older,played,...excluded];
  const {w,$}=setup('/missions?history=new',u=>{
    if(u.pathname==='/api/catalog/installations')return {...pack,missions:[
      {...ready,id:added.id,missingAddons:['Terrain','Helicopter']},{...ready,id:newer.id}]};
    if(u.pathname==='/api/catalog/browse')return {modNames:[],missions};
    if(u.pathname==='/api/catalog/status')return {sources:[]};
  });
  const original=globalThis.setInterval;
  try{
    globalThis.setInterval=()=>0;
    await import('../../dist/missions.js?test=new');
    await until(()=>$('missions').rows.length===2 && $('missions').textContent.includes('add-ons missing'));
    const first=()=>$('missions').rows[0];
    assert.equal($('filter-type').placeholder,'3 excluded');
    assert.match($('filter-type').title,/Training, Testing, Broken/);
    const choose=value=>{
      $('filter-history').value=value;
      $('filter-history').dispatchEvent(new w.Event('change',{bubbles:true}));
    };
    assert.equal($('filter-history').value,'new');
    assert.equal($('catalog').querySelector('#newMissions,#updatedMissions,#addMode,a[href="/missions/archive"]'),null);
    assert.ok($('addMission').hidden);
    assert.match($('catalogDate').textContent,/Added/);
    assert.equal(first().querySelector('a').textContent,'Newer');
    assert.equal(first().cells[6].textContent,historyDay(newer.catalogSince.slice(0,10)));
    assert.doesNotMatch(first().textContent,/session|no confirmed play/i);
    assert.equal(first().querySelector('.history-label'),null);
    assert.match($('missions').textContent,/2 add-ons missing/);
    $('catalogDate').querySelector('button').click();
    assert.equal(first().querySelector('a').textContent,'New one');
    choose('');
    assert.match($('catalogDate').textContent,/Last played/);
    assert.equal(w.location.search,'');
    assert.equal($('missions').rows.length,6);
    assert.equal($('missions').querySelectorAll('.catalog-new').length,2);
    assert.ok($('clearFilters').disabled);
    $('filter-type').click();
    $('filter-type-options').querySelector('li').click();
    assert.equal($('missions').rows.length,9);
    assert.ok(!$('clearFilters').disabled);
    $('clearFilters').click();await wait(10);
    assert.equal($('missions').rows.length,6);
    assert.equal($('filter-type').placeholder,'3 excluded');
    choose('new');
    assert.equal(w.location.search,'?history=new');
    assert.equal($('missions').rows.length,2);
    assert.equal(first().querySelector('a').textContent,'Newer');
    choose('updated');
    assert.equal(w.location.search,'?history=updated');
    assert.equal($('missions').rows.length,2);
    assert.match($('catalogDate').textContent,/Last updated/);
    assert.equal(first().querySelector('a').textContent,'Played');
    assert.equal(first().cells[6].textContent,historyDay(played.lastUpdated.slice(0,10)));
    $('catalogDate').querySelector('button').click();
    assert.equal(first().querySelector('a').textContent,'Baseline');
    choose('new');
    $('filter-server').value='addons';
    $('filter-server').dispatchEvent(new w.Event('change',{bubbles:true}));
    assert.equal($('missions').rows.length,1);
    assert.equal($('filter-history').value,'new');
  }finally{globalThis.setInterval=original;w.close();}
});

test('Mods combines searchable dependencies and server status independently of play history',async()=>{
  const missions=['Needs map','Needs radio','Complete','Not installed','Unchecked'].map((displayName,i)=>({
    ...fresh,id:String(i),displayName,mods:[0],tags:i===0?['Seeder']:i===1?['Game mode']:[]
  }));
  const {w,$}=setup('/missions',u=>{
    if(u.pathname==='/api/catalog/browse')return {modNames:['Direct'],missions};
    if(u.pathname==='/api/catalog/installations')return {...pack,modNames:['Terrain','Radio'],missions:
      missions.map((m,i)=>({...ready,id:m.id,installed:i!==3,mods:i<3?[0,1]:null,
        newMods:i===1?[1]:[],beyondCore:[{count:1,bytes:2100000000},{count:0,bytes:0}][i],
        missingSize:i===0?{count:1,bytes:450000000}:null,
        missingAddons:[['Terrain'],['Radio'],[],[],null][i]}))};
    if(u.pathname==='/api/catalog/status')return {sources:[]};
  });
  const original=globalThis.setInterval;
  try{
    globalThis.setInterval=()=>0;
    await import('../../dist/missions.js?test=mods');
    await until(()=>$('missions').textContent.includes('add-on missing'));
    assert.equal($('filters').elements.namedItem('kind'),null);
    assert.equal($('missions').rows.length,5);
    assert.equal($('filter-server').closest('.mod-filter-field'),$('filter-mod').closest('.mod-filter-field'));
    const status=value=>{
      $('filter-server').value=value;
      $('filter-server').dispatchEvent(new w.Event('change',{bubbles:true}));
    };
    assert.deepEqual(Array.from($('filter-server').options,o=>o.value),['','addons','missing-mods','present','absent','new']);
    status('absent');assert.equal($('missions').rows.length,1);
    assert.match($('missions').textContent,/Needs map/);
    status('new');assert.equal($('missions').rows.length,1);
    assert.match($('missions').textContent,/Needs radio/);
    status('missing-mods');assert.equal($('missions').rows.length,2);
    assert.match($('missions').textContent,/1 add-on missing.*0\.45 GB/);
    assert.match($('missions').textContent,/Size unknown/);
    const extra=$('catalogTable').querySelector('th:last-child button');
    extra.click();
    assert.equal($('missions').rows[0].cells[9].textContent,'Core only');
    extra.click();
    assert.match($('missions').rows[0].cells[9].textContent,/2\.1 GB.*1 mod$/);
    $('filter-mod').click();
    Array.from($('filter-mod-options').children).find(li=>li.textContent==='Terrain').click();
    assert.equal($('missions').rows.length,1);
    assert.match($('missions').textContent,/Needs map/);
    status('addons');assert.equal($('missions').rows.length,1);
    assert.match($('missions').textContent,/Complete/);
    status('present');assert.equal($('missions').rows.length,1);
    $('clearFilters').click();await wait(10);
    assert.equal($('filter-server').value,'');
    assert.equal($('missions').rows.length,5);
    assert.equal(w.location.search,'');
  }finally{globalThis.setInterval=original;w.close();}
});

test('count-only history is one dated row, with no synthetic replay link',async()=>{
  const {w,$}=setup('/missions?id=old#missionAddons',u=>{
    switch(u.pathname){
      case '/api/catalog/installations':return pack;
      case '/api/catalog/maps':return [];
      case '/api/catalog/old':return {...old,metadata:{},available:true};
      case '/api/catalog/old/mods':return {verified:true,mods:[],complete:true};
      case '/api/mission-launch/access':return {allowed:false};
      case '/api/catalog/old/play-summary':return {...old,plays:5,legacyId:'old-source',recordedPlayers:0};
      case '/api/catalog/old/plays':return {nextOffset:null,plays:[{status:'legacy',credit:5,day:'2025-07-01',recordUrl:null}]};
      case '/api/media':return {items:[]};
      case '/api/events':return {events:[]};
    }
  });
  await import('../../dist/missions.js?test=detail');
  await until(()=>$('sessions').rows.length===1);
  assert.equal(w.document.activeElement,$('missionAddons'));
  assert.match($('sessions').textContent,/5 earlier plays/);
  assert.equal($('sessions').querySelectorAll('a').length,0);
  assert.equal($('historySource').querySelector('a').getAttribute('href'),'/missions/archive?mission=old-source');
  assert.match($('packStatusNote').textContent,/Not in installed pack/);
  w.close();
});

test('a mission summary hides the time while its play record retains it',async()=>{
  const {w,$}=setup('/missions?id=timed',u=>{
    switch(u.pathname){
      case '/api/catalog/installations':return pack;
      case '/api/catalog/maps':return [];
      case '/api/catalog/timed':return {...timed,metadata:{},available:true};
      case '/api/catalog/timed/mods':return {verified:true,mods:[],complete:true};
      case '/api/mission-launch/access':return {allowed:false};
      case '/api/catalog/timed/play-summary':return {...timed,plays:1,recordedPlayers:1};
      case '/api/catalog/timed/plays':return {nextOffset:null,plays:[{status:'completed',credit:1,startedAt:timed.lastPlayedAt}]};
      case '/api/media':return {items:[]};
      case '/api/events':return {events:[]};
    }
  });
  await import('../../dist/missions.js?test=timed');
  await until(()=>$('sessions').rows.length===1 && $('missionStats').querySelectorAll('dd').length===4);
  assert.equal($('missionStats').querySelectorAll('dd')[1].textContent,'Aug 2, 2025');
  assert.match($('sessions').rows[0].cells[0].querySelector('small').textContent,/37/);
  w.close();
});

test('old catalog links, retired scenarios and separate Arma 3 history',async()=>{
  const record={name:'Old <img>',metadata:{tags:['Night']},sourceId:'old-source',state:'linked',catalogId:'old',
    priorPlays:5,priorLastDay:'2025-07-01',plays:5,history:[]};
  const {w,$}=setup('/missions/archive?mission=old-source',u=>({missions:u.searchParams.get('game')==='arma3'
    ?[{...record,name:'PBO',state:'archive',catalogId:null,metadata:{type:'CO',terrainName:'Altis',size:{min:10,max:20}}},
      {...record,name:'Second',state:'archive',catalogId:null,metadata:{type:'TVT',terrainName:'Stratis'}}]:[record,
      {...record,name:'Retired',sourceId:'removed',state:'removed',catalogId:null},
      {...record,name:'Deleted after import',sourceId:'recently-removed',catalogId:null}]}));
  await import('../../dist/mission-archive.mjs?test=archive');
  await until(()=>$('List').querySelector('details[open]'));
  assert.match($('List').textContent,/5 earlier plays/);
  assert.equal($('List').querySelectorAll('img').length,0);
  $('Clear').click();$('State').value='retired';$('State').dispatchEvent(new w.Event('change'));
  assert.match($('List').textContent,/Retired/);
  assert.match($('List').textContent,/Deleted after import/);
  assert.equal($('List').querySelectorAll('a').length,0);
  $('Game').value='arma3';$('Game').dispatchEvent(new w.Event('change'));
  await until(()=>$('List').textContent.includes('PBO'));
  assert.equal($('List').querySelectorAll('th').length,6);
  $('Terrain').value='Altis';$('Terrain').dispatchEvent(new w.Event('change'));
  assert.doesNotMatch($('List').textContent,/Second/);
  $('Players').value='21';$('Players').dispatchEvent(new w.Event('input'));
  assert.match($('Count').textContent,/No matching/);
  $('Clear').click();$('Search').value='stratis';$('Search').dispatchEvent(new w.Event('input'));
  assert.match($('List').textContent,/Second/);
  assert.ok($('StateField').hidden);assert.equal($('List').querySelectorAll('a').length,0);
  w.close();
});

test('a cold catalog fills in Workshop estimates automatically without losing the search',async()=>{
  let warm=false,check;
  const {w,$}=setup('/missions',u=>{
    if(u.pathname==='/api/catalog/browse')return {modNames:[],missions:[
      {...fresh,modpackSize:warm?{estimated:true,complete:false,bytes:12000000000}:null},old]};
    if(u.pathname==='/api/catalog/installations')return warm?pack:{available:false};
    if(u.pathname==='/api/catalog/status')return {sources:[]};
  });
  Object.defineProperty(w.document,'hidden',{value:false});
  const original=globalThis.setInterval;
  try{
    globalThis.setInterval=(fn,ms)=>{if(ms===2000)check=fn;return 0;};
    await import('../../dist/missions.js?test=restart');
    await until(()=>check && $('missions').rows.length===2);
    const input=$('filters').elements.namedItem('name');
    input.value='zero';input.dispatchEvent(new w.Event('input',{bubbles:true}));
    assert.equal($('missions').rows[0].cells[8].textContent,'—');
    warm=true;check();
    await until(()=>$('missions').rows[0].cells[8].textContent==='≈ 12 GB');
    assert.equal($('missions').rows.length,1);
    assert.equal(input.value,'zero');
  }finally{globalThis.setInterval=original;w.close();}
});

test('Beyond core renders and sorts from catalog sizes without fresh server inventory',async()=>{
  const missions=[{...fresh,modpackSize:{beyondCore:{count:2,bytes:2300000000}}},
    {...old,modpackSize:{beyondCore:{count:0,bytes:0}}},review];
  const {w,$}=setup('/missions',u=>{
    if(u.pathname==='/api/catalog/browse')return {modNames:[],missions};
    if(u.pathname==='/api/catalog/installations')return {...pack,stale:true};
    if(u.pathname==='/api/catalog/status')return {sources:[]};
  });
  const original=globalThis.setInterval;
  try{
    globalThis.setInterval=()=>0;
    await import('../../dist/missions.js?test=core-sizes');
    await until(()=>$('missions').rows.length===3);
    const column=()=>Array.from($('missions').rows,row=>row.cells[9].textContent);
    const sort=$('catalogTable').querySelector('th:last-child button');
    sort.click();
    assert.deepEqual(column(),['Core only','2.3 GB · 2 mods','—']);
    sort.click();
    assert.deepEqual(column(),['2.3 GB · 2 mods','Core only','—']);
  }finally{globalThis.setInterval=original;w.close();}
});
