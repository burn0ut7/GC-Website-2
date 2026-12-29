// In-memory DOM fixtures only. All HTTP responses are synthetic.
import {test} from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {createRequire} from 'node:module';
import {setTimeout as wait} from 'node:timers/promises';
import {historyMatches,historyDay,needsReview,noRecordedPlays} from '../../dist/mission-history.mjs';
const {JSDOM}=createRequire(import.meta.url)('jsdom');
const now=Date.parse('2026-12-29T12:00:00Z');
const fresh={id:'zero',displayName:'Zero',author:'',type:'COOP',description:'',tags:[],mods:[],maxPlayers:10,
  playCount:0,nativeRecords:0,legacyPlayCount:0,regularMission:true,chartSamples:0};
const ready={id:fresh.id,installed:true,missingAddons:[]};
const old={...fresh,id:'old',displayName:'Old',legacyPlayCount:5,playCount:5,hasLegacyEntry:true,lastPlayedDay:'2025-07-01'};
const review={...fresh,id:'check',displayName:'Review',chartSamples:3};
const pack={available:true,checkedAt:'2026-12-29T12:00:00Z',version:'1.0.19',missions:[ready,{...ready,id:'old',installed:false}]};

test('installation, chart and actual play history are independent',()=>{
  assert.ok(noRecordedPlays(fresh));
  assert.ok(needsReview(review) && !noRecordedPlays(review));
  assert.ok(needsReview({...fresh,nativeRecords:2}));
  assert.ok(historyMatches(fresh,ready,'first','present',now));
  for(const p of [undefined,{...ready,missingAddons:null},{...ready,missingAddons:['terrain']},{...ready,identityChanged:true}]){
    assert.ok(!historyMatches(fresh,p,'first','',now));
  }
  assert.ok(!historyMatches(fresh,ready,'none','new',now));
  const added={...ready,addedAt:'2026-12-26T12:00:00Z'};
  assert.ok(historyMatches(old,added,'legacy','new',now));
  assert.ok(!historyMatches(old,added,'none','new',now));
  assert.ok(!historyMatches(fresh,{...added,addedAt:'2026-11-01T00:00:00Z'},'','new',now));
  const back={...added,returnedAt:'2026-12-28T12:00:00Z'};
  assert.ok(historyMatches(fresh,back,'','returned',now) && !historyMatches(fresh,back,'','new',now));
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
    if(u.pathname==='/api/catalog/browse')return {modNames:[],missions:[fresh,old,review]};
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
    assert.match($('missions').textContent,/Activity to review/);
    choose('history','legacy');choose('server','missing');
    assert.equal(w.location.search,'?history=legacy&server=missing');
    assert.match($('missions').textContent,/Missing from server pack/);
    assert.equal($('missions').rows[0].cells[6].textContent,historyDay('2025-07-01'));
    assert.equal($('missions').rows[0].cells[7].textContent,'5');
    $('filters').reset();await wait(5);
    assert.equal($('missions').rows.length,3);
    assert.equal(w.location.search,'');
  }finally{globalThis.setInterval=original;w.close();}
});

test('count-only history is one dated row, with no synthetic replay link',async()=>{
  const {w,$}=setup('/missions?id=old',u=>{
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
  assert.match($('sessions').textContent,/5 earlier plays/);
  assert.equal($('sessions').querySelectorAll('a').length,0);
  assert.equal($('historySource').querySelector('a').getAttribute('href'),'/missions/archive?mission=old-source');
  assert.match($('packStatusNote').textContent,/Missing from GC/);
  w.close();
});

test('old catalog links, retired scenarios and separate Arma 3 history',async()=>{
  const record={name:'Old <img>',metadata:{tags:['Night']},sourceId:'old-source',state:'linked',catalogId:'old',
    priorPlays:5,priorLastDay:'2025-07-01',plays:5,history:[]};
  const {w,$}=setup('/missions/archive?mission=old-source',u=>({missions:u.searchParams.get('game')==='arma3'
    ?[{...record,name:'PBO',state:'archive',catalogId:null}]:[record,{...record,name:'Retired',sourceId:'removed',state:'removed',catalogId:null}]}));
  await import('../../dist/mission-archive.mjs?test=archive');
  await until(()=>$('List').querySelector('details[open]'));
  assert.match($('List').textContent,/5 earlier plays/);
  assert.equal($('List').querySelectorAll('img').length,0);
  $('Clear').click();$('State').value='retired';$('State').dispatchEvent(new w.Event('change'));
  assert.match($('List').textContent,/Retired/);
  assert.equal($('List').querySelectorAll('a').length,0);
  $('Game').value='arma3';$('Game').dispatchEvent(new w.Event('change'));
  await until(()=>$('List').textContent.includes('PBO'));
  assert.ok($('StateField').hidden);assert.equal($('List').querySelectorAll('a').length,0);
  w.close();
});
