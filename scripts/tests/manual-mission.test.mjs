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

import {createRequire} from 'node:module';
const {JSDOM}=createRequire(import.meta.url)('jsdom');
function dialog(t,maps=[{label:'Playable',scenarioId}]){
  const dom=new JSDOM(readFileSync(new URL('../../dist/missions.html',import.meta.url),'utf8'));
  const w=dom.window;
  const original=globalThis.FormData;
  Object.assign(globalThis,{document:w.document,Option:w.Option,FormData:w.FormData});
  t.after(()=>{dom.window.close();delete globalThis.document;delete globalThis.Option;globalThis.FormData=original;});
  const $=key=>document.getElementById(key);
  const calls=[],posts=[],form=$('manualForm');
  const editor=modeEditor(form,async path=>{
    calls.push(path);
    if(path.endsWith('/packs'))return {test:{label:'Test',mods:{[id]:'Example'}}};
    if(path.endsWith('/workshop-modes'))return {installed:{[id]:'Example'},modes:[]};
    return {name:'Example',id,maps};
  },async(path,body)=>{posts.push({path,body});return 'saved';});
  const choose=kind=>form.querySelector('input[value="'+kind+'"]').click();
  return {editor,$,form,calls,posts,choose};
}
test('installed Workshop lookup and single scenario selection stay in Mission',async t=>{
  const {editor,$,form,calls}=dialog(t);
  editor.reset();
  assert.deepEqual(calls,['/api/mission-launch/packs']);
  $('workshopPicker').open=true;
  await $('workshopPicker').ontoggle();
  const picker=$('workshopMode');
  picker.value=id;await picker.onchange();
  assert.equal(calls.at(-1),'/api/mission-launch/workshop-modes/'+id);
  assert.equal($('workshopMaps').querySelector('input').type,'radio');
  assert.equal($('useMode').hidden,false);
  assert.equal(picker.options.length,2);
  $('useMode').click();
  assert.equal(form.elements.entryType.value,'manual');
  assert.ok(form.checkValidity());
  assert.equal(editor.read().scenarioId,scenarioId);
  assert.deepEqual(editor.read().modIds,[id]);
});
test('a single mod can be saved as a shared pack without a scenario and reused in both drafts',async t=>{
  const {editor,$,form,posts,choose}=dialog(t);
  editor.reset();
  await Promise.resolve();
  form.elements.namedItem('name').value='Patrol';
  form.elements.scenarioId.value=scenarioId;
  form.elements.mods.value='1111111111111111';
  $('modePack').value='test';
  assert.deepEqual(editor.read().modIds,['1111111111111111',id]);
  choose('pack');
  assert.ok($('missionFields').disabled);
  $('packName').value='Vehicles';
  $('packMods').value='https://reforger.armaplatform.com/workshop/'+id+'-Vehicles '+id;
  assert.ok(form.checkValidity());
  await editor.savePack();
  assert.deepEqual(posts,[{path:'/api/mission-launch/packs',body:{label:'Vehicles',modIds:[id]}}]);
  choose('manual');
  assert.equal(editor.read().name,'Patrol');
  assert.deepEqual(editor.read().modIds,['1111111111111111',id]);
  choose('mode');
  assert.ok(!form.checkValidity());
  $('primaryMap').value='Arland';
  assert.ok(form.checkValidity());
  assert.equal(editor.read().profile.defaultPack,'saved');
  assert.deepEqual(editor.read().modIds,['1111111111111111']);
  editor.reset('pack');
  assert.equal(form.elements.scenarioId.value,'');
  assert.ok($('missionFields').disabled);
  $('packName').value='Test';
  $('packMods').value=id;
  assert.ok(form.checkValidity());
  $('packMods').value='https://example.com/'+id;
  await assert.rejects(editor.savePack(),/Workshop/);
  assert.equal(posts.length,1);
});
test('lookup of a mod without scenarios can add it to a mission without replacing its scenario',async t=>{
  const {editor,$,form}=dialog(t,[]);
  editor.reset();
  form.elements.scenarioId.value=scenarioId;
  $('lookupId').value=id;
  await $('lookupMode').onclick();
  assert.equal($('useMode').textContent,'Add to required mods');
  $('useMode').click();
  assert.deepEqual(editor.read().modIds,[id]);
  assert.equal(editor.read().scenarioId,scenarioId);
});
test('game mode keeps all chosen maps, and a fresh draft resets the form',async t=>{
  const {editor,$,form}=dialog(t,[{label:'One',scenarioId},{label:'Two',scenarioId:'{0123456789ABCDEF}Missions/Two.conf'}]);
  editor.reset('mode');
  $('lookupId').value=id;
  await $('lookupMode').onclick();
  $('useMode').click();
  assert.equal(editor.read().profile.maps.length,2);
  assert.ok(form.checkValidity());
  editor.reset();
  assert.equal(form.elements.entryType.value,'manual');
  assert.equal($('extraMaps').children.length,0);
  assert.ok($('modeFields').disabled);
});
