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

import {workshopMode,workshopId} from '../../dist/game-modes.mjs';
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
