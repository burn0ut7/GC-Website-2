import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import vm from 'node:vm';
import {isMissionSpecificMod} from '../../dist/mission-addons.mjs';

const source = readFileSync('dist/missions.js', 'utf8');
const code = source.slice(source.indexOf('async function showMods'), source.indexOf('async function showMission'));
const id = '1234567890ABCDEF';
const core = '65AD7BE594439A52';
async function show(pack, repository = 'Global-Conflicts-ArmA/gc-reforger-missions') {
  const m = {id:'sample', repository, metadata:{
    addonCoverage:'runtime', requiredAddonIds:[id,core], mods:['Stale label'],
    generated:{schemaVersion:2, loadedAddons:[
      {guid:id,title:'Terrain'},
      {guid:'FFFFFFFFFFFFFFFF',title:'Unused',referencedByResource:true},
      {guid:'EEEEEEEEEEEEEEEE',title:'Editor prefab',referencedByPlacedPrefab:true}
    ]}
  }};
  const calls = [];
  const elements = {requiredMods:{replaceChildren(...rows){this.rows = rows;}}, modsStatus:{}, modpackSize:{}};
  await vm.runInNewContext(code + ';showMods(m)', {
    m, isMissionSpecificMod, $:key=>elements[key],
    node:()=>({append(link){this.link=link;}}), link:(name,url)=>({name,url}),
    displayPackSize:(el,size)=>el.size=size, get:async path=>{
      calls.push(path);
      assert.deepEqual(elements.requiredMods.rows,[]);
      if (!pack) throw new Error('offline');
      return pack;
    }
  });
  assert.deepEqual(calls,['/api/catalog/sample/mods']);
  return {links:elements.requiredMods.rows.map(row=>row.link), status:elements.modsStatus.textContent, size:elements.modpackSize.size};
}

test('shared and server-configured mods are hidden without changing the total',async()=>{
  const size={bytes:3000000000,complete:true};
  const mods=[{id,name:'Terrain'},{id:core,name:'Core'},{id:'DDDDDDDDDDDDDDDD',name:'Server utility'}];
  const result=await show({complete:true,size,mods,missionSpecificIds:[id],coreVerified:true});
  assert.deepEqual(result.links.map(link=>link.name),['Terrain']);
  assert.equal(result.size,size);
  for(const id of ['6A1AF6DD9938A580','6A6B47EE931B1A21','647C19ACB69E7915'])
    assert.equal(isMissionSpecificMod({id,name:'Renamed'}),false);
});

test('partial responses show only returned Workshop entries and retain the lower bound', async()=>{
  const size = {bytes:21800000000,complete:false};
  const result = await show({complete:false,size,mods:[{id:core,name:'Core'},{id:'ABCDEF1234567890',name:'Weapons'}]});
  assert.deepEqual(result.links.map(link=>link.name), ['Weapons']);
  assert.equal(result.links[0].url,'https://reforger.armaplatform.com/workshop/ABCDEF1234567890');
  assert.match(result.status,/Additional mods/);
  assert.equal(result.size,size);
});

test('empty, unavailable and unverified lists never draw from mission metadata', async()=>{
  for (const repository of ['Global-Conflicts-ArmA/gc-reforger-missions','manual']) {
    for (const [pack,message] of [
      [{complete:true,mods:[]},/No mission-specific/],
      [{complete:false,mods:[]},/Additional mods/],
      [{verified:false},/waiting/],
      [null,/unavailable/]
    ]) {
      const result = await show(pack,repository);
      assert.deepEqual(result.links,[]);
      assert.match(result.status,message);
    }
  }
});

test('complete responses use Workshop names without a warning', async()=>{
  const result = await show({complete:true,mods:[{id,name:'Updated terrain'}]});
  assert.deepEqual(result.links.map(link=>link.name), ['Updated terrain']);
  assert.equal(result.status,'');
});
