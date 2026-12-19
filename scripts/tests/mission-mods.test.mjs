import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import vm from 'node:vm';
import {addonGroups, isMissionSpecificMod} from '../../dist/mission-addons.mjs';

const source = readFileSync('dist/missions.js', 'utf8');
const code = source.slice(source.indexOf('async function showMods'), source.indexOf('async function showMission'));
const id = '1234567890ABCDEF';
const core = '65AD7BE594439A52';
async function show(pack, addonCoverage = 'runtime') {
  const m = {id:'sample', repository:'Global-Conflicts-ArmA/gc-reforger-missions', metadata:{
    addonCoverage, requiredAddonIds:[id,core], mods:['Stale label'],
    generated:{schemaVersion:3, loadedAddons:[{guid:id,title:'Terrain'},{guid:'FFFFFFFFFFFFFFFF',title:'Unused'}]}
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

test('offline runtime fallback excludes unrelated captures and shared mods', async()=>{
  const result = await show(null);
  assert.deepEqual(result.links.map(link=>link.name), ['Terrain']);
  assert.match(result.status,/unavailable/);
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
