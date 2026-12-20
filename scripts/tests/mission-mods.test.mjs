import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import vm from 'node:vm';
import {addonGroups, isMissionSpecificMod} from '../../dist/mission-addons.mjs';

const source = readFileSync('dist/missions.js', 'utf8');
const code = source.slice(source.indexOf('async function showMods'), source.indexOf('async function showMission'));
const id = '1234567890ABCDEF';
const core = '65AD7BE594439A52';
async function show(pack, addonCoverage = 'runtime', schemaVersion = 3) {
  const m = {id:'sample', repository:'Global-Conflicts-ArmA/gc-reforger-missions', metadata:{
    addonCoverage, requiredAddonIds:[id,core], mods:['Stale label'],
    generated:{schemaVersion, loadedAddons:[
      {guid:id,title:'Terrain'},
      {guid:'FFFFFFFFFFFFFFFF',title:'Unused',referencedByResource:true},
      {guid:'EEEEEEEEEEEEEEEE',title:'Editor prefab',referencedByPlacedPrefab:true}
    ]}
  }};
  const elements = {requiredMods:{replaceChildren(...rows){this.rows = rows;}}, modsStatus:{}, modpackSize:{}};
  await vm.runInNewContext(code + ';showMods(m)', {
    m, addonGroups, isMissionSpecificMod, $:key=>elements[key],
    node:()=>({append(link){this.link=link;}}), link:(name,url)=>({name,url}),
    displayPackSize:(el,size)=>el.size=size, get:async()=>{
      if (!pack) throw new Error('offline');
      return pack;
    }
  });
  return {links:elements.requiredMods.rows.map(row=>row.link), status:elements.modsStatus.textContent, size:elements.modpackSize.size};
}

test('partial results retain Workshop dependencies and named runtime requirements', async()=>{
  const size = {bytes:21800000000,complete:false};
  const result = await show({complete:false,size,mods:[{id,name:id},{id:core,name:'Core'},{id:'ABCDEF1234567890',name:'Weapons'}]});
  assert.deepEqual(result.links.map(link=>link.name), ['Terrain','Weapons']);
  assert.equal(result.links[0].url,'https://reforger.armaplatform.com/workshop/'+id);
  assert.match(result.status,/Additional mods/);
  assert.equal(result.size,size);
});

test('runtime IDs govern offline and partial lists across editor snapshot versions', async()=>{
  for (const schema of [2,3,4,null]) {
    const result = await show(null,'runtime',schema);
    assert.deepEqual(result.links.map(link=>link.name), ['Terrain']);
    assert.match(result.status,/unavailable/);
    const dependency = {id:'ABCDEF1234567890',name:'Weapons'};
    const partial = await show({complete:false,mods:[dependency]},'runtime',schema);
    assert.deepEqual(partial.links.map(link=>link.name), ['Terrain','Weapons']);
  }
});

test('runtime snapshots supply labels only, while legacy missions retain their references', ()=>{
  const metadata = {
    requiredAddonIds:[id], mods:['Stale label'],
    generated:{schemaVersion:2,loadedAddons:[
      {guid:id.toLowerCase(),title:'Terrain'},
      {guid:'FFFFFFFFFFFFFFFF',title:'Extra',referencedByResource:true}
    ]}
  };
  const runtime = addonGroups({...metadata,addonCoverage:'runtime'});
  assert.deepEqual(runtime.required,[{id,name:'Terrain'}]);
  assert.deepEqual(runtime.captured.map(row=>row.name),['Extra']);
  assert.deepEqual(addonGroups(metadata).required.map(row=>row.name),['Extra','Stale label','Terrain']);
});

test('complete responses use Workshop names without a warning', async()=>{
  const result = await show({complete:true,mods:[{id,name:'Updated terrain'}]});
  assert.deepEqual(result.links.map(link=>link.name), ['Updated terrain']);
  assert.equal(result.status,'');
});

test('unverified GC missions stay gated', async()=>{
  for (const result of [await show(null,'editorCapture'),await show({verified:false})]) {
    assert.deepEqual(result.links,[]);
    assert.match(result.status,/waiting/);
  }
});
