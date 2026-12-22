import test from 'node:test';
import assert from 'node:assert/strict';
import {readMissionConfig, workshopIds} from '../../dist/manual-mission.mjs';
import {readFileSync} from 'node:fs';

const scenarioId='{EF7893ED38F56317}Missions/TheLocalPub/GCTC_ProvingGrounds.conf';
const id='6579047172DCEBB4';
test('import keeps only public mission fields and preserves Workshop order',()=>{
  const game={scenarioId,mods:[{modId:id,version:'1'},id.toLowerCase(),'623555110E2B2CA0'],maxPlayers:90,password:'private',name:'host'};
  assert.deepEqual(readMissionConfig(JSON.stringify({game,bindAddress:'private'})),{scenarioId,modIds:[id,'623555110E2B2CA0'],maxPlayers:90});
  assert.deepEqual(readMissionConfig(JSON.stringify({scenarioId})),{scenarioId,modIds:[],maxPlayers:''});
});
test('manual Workshop lists and malformed inputs',()=>{
  assert.deepEqual(workshopIds(''),[]);
  assert.deepEqual(workshopIds(id+', '+id.toLowerCase()),[id]);
  assert.deepEqual(workshopIds(JSON.stringify([{modId:id}])),[id]);
  for(const text of ['not JSON','{}',JSON.stringify({scenarioId,mods:[null]}),JSON.stringify({scenarioId,maxPlayers:-2})])
    assert.throws(()=>readMissionConfig(text));
});
test('a single dialog is reachable outside the catalog and detail sections',()=>{
  const html=readFileSync(new URL('../../dist/missions.html',import.meta.url),'utf8');
  for(const id of ['manualDialog','addMission','addFromDetail','importMission','missionJson','applyMission'])
    assert.equal(html.split('id="'+id+'"').length,2);
  assert.ok(html.indexOf('id="manualDialog"')<html.indexOf('id="catalog"'));
});

import {modeEditor,workshopMode,workshopId} from '../../dist/game-modes.mjs';
test('Workshop manifest import keeps only owned playable scenarios',()=>{
  const manifest={id,name:'Another mode',revision:{scenarios:[
    {name:'Town',gameId:scenarioId,ownerId:id},{name:'Duplicate',gameId:scenarioId},
    {name:'Foreign',ownerId:'1111111111111111',gameId:'{1234567890ABCDEF}Missions/Other.conf'},
    {name:'Broken',gameId:'invalid'}
  ]}};
  assert.deepEqual(workshopMode(manifest),{id,name:'Another mode',maps:[{label:'Town',scenarioId}]});
  assert.throws(()=>workshopMode({...manifest,revision:{scenarios:[]}}));
});

test('Workshop lookups accept IDs and Workshop links only',()=>{
  assert.equal(workshopId(id.toLowerCase()),id);
  assert.equal(workshopId('https://reforger.armaplatform.com/workshop/'+id+'-SomeMod/scenarios'),id);
  for(const invalid of ['test','https://example.org/'+id,'../other'])assert.throws(()=>workshopId(invalid));
});

test('an installed mod without a local scenario manifest resolves on selection',async()=>{
  class Element{
    constructor(){this.value='';this.options=[];this.children=[];}
    setAttribute(){}
    add(option){this.options.push(option);}
    append(...items){this.children.push(...items);}
    replaceChildren(){this.children=[];}
  }
  const elements=new Map();
  const getElementById=key=>{
    if(!elements.has(key))elements.set(key,new Element());
    return elements.get(key);
  };
  globalThis.document={getElementById,createElement:()=>new Element()};
  globalThis.Option=class{constructor(text,value){this.textContent=text;this.value=value;}};
  try{
    const calls=[];
    const editor=modeEditor({elements:{mods:new Element(),maxPlayers:new Element(),scenarioId:new Element()}},async path=>{
      calls.push(path);
      if(path.endsWith('/packs'))return {};
      if(path.endsWith('/workshop-modes'))return {installed:{[id]:'Example'},modes:[]};
      return {name:'Example',id,maps:[{label:'Playable',scenarioId}]};
    });
    editor.startMode();await Promise.resolve();
    const picker=getElementById('workshopMode');
    assert.equal(picker.options[0].value,id);
    picker.value=id;await picker.onchange();
    assert.equal(calls.at(-1),'/api/mission-launch/workshop-modes/'+id);
    assert.equal(getElementById('workshopMaps').children.length,1);
    assert.equal(getElementById('useMode').hidden,false);
    assert.equal(picker.options.length,1);
  }finally{delete globalThis.document;delete globalThis.Option;}
});
