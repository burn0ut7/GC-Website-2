import {strict as assert} from 'node:assert';
import {launchEditor,selectionModel} from '../../../dist/launch-mods.mjs';

const fixture=()=>({
  standard:true,installed:['baseline','broken'],roots:['owner','gear','shared'],locked:['owner'],baseline:['baseline'],
  packs:{standard:{label:'Standard GC',mods:{owner:'Owner'}},prop:{label:'Prop Hunt',mods:{prop:'Prop',shared:'Shared'}},
    ww2:{label:'World War II',mods:{ww2:'WW2',shared:'Shared'}}},
  mods:['owner','gear','shared','prop','ww2','broken','baseline'].map(id=>({id,name:id,dependencies:id==='prop'?['shared']:[]}))
});
const model=selectionModel(fixture());
assert.deepEqual(model.choice(),{standard:true,include:[],exclude:[],optional:['gear','shared']});
model.apply('ww2');model.apply('prop');
assert.deepEqual(model.choice().include,['prop']);
model.toggle('owner',false);model.toggle('shared',false);
assert.equal(model.state('owner'),'locked');
assert.deepEqual(model.choice().exclude,['shared']);
model.apply('mission');
assert.equal(model.state('baseline'),'absent');
assert.deepEqual(model.choice().exclude,[]);
model.toggle('broken',true);
assert.deepEqual(model.choice().include,['broken']);
model.toggle('broken',false);
assert.deepEqual(model.choice().exclude,[]);
model.reset();
model.allowMissing(false);
assert.deepEqual(model.choice().optional,[]);

class Element {
  constructor(tag){this.tag=tag;this.children=[];this.dataset={};this.value='';}
  setAttribute(key,value){this[key]=value;}
  append(...children){this.children.push(...children);}
  replaceChildren(...children){this.children=children;}
  add(option){if(!this.children.length)this.value=option.value;this.append(option);}
  get childElementCount(){return this.children.length;}
  focus(){}
  *walk(){yield this;for(const child of this.children)if(child instanceof Element)yield* child.walk();}
}
global.document={createElement:tag=>new Element(tag)};
global.Option=class{constructor(title,value){this.title=title;this.value=value;}};
const storage=new Map();
global.localStorage={setItem:(key,value)=>storage.set(key,value),getItem:key=>storage.get(key)};
const panel=new Element('section');
const read=launchEditor(panel,fixture());
const find=label=>[...panel.walk()].find(e=>e.textContent===label||e['aria-label']===label);
const select=key=>{const picker=find('Mod pack');picker.value=key;picker.onchange();};
const list=[...panel.walk()].find(e=>e.className==='launch-list');
const [mission,core,other]=list.children;
assert.ok(mission.open&&!core.open&&!other.open);
assert.ok([...mission.walk()].includes(find('gear')));
assert.ok([...core.walk()].includes(find('baseline')));
assert.ok([...other.walk()].includes(find('prop')));
const disk=find('broken');
assert.ok([...other.walk()].includes(disk)&&!disk.checked&&!disk.disabled);
disk.checked=true;disk.onchange();
assert.deepEqual(read().include,['broken']);
disk.checked=false;disk.onchange();
assert.deepEqual(read().include,[]);
select('prop');
assert.ok(read().include.includes('prop'));
assert.ok([...mission.walk()].includes(find('prop')));
assert.equal(find('baseline').checked,true);
core.open=true;
const shared=find('shared');
assert.equal(shared.type,'checkbox');
shared.checked=false;shared.onchange();
assert.ok(core.open);
assert.equal(find('shared'),shared);
assert.ok([...panel.walk()].some(e=>e.textContent?.includes('prop requires shared')));
assert.ok(find('owner').checked&&find('owner').disabled);
const setVersion=(id,value)=>{const field=find(id+' version');field.value=value;field.oninput();};
assert.ok(!find('owner version').disabled);
setVersion('owner','1.0.19');
setVersion('prop','2.0.1');
assert.deepEqual(read().versions,{owner:'1.0.19',prop:'2.0.1'});
assert.ok(read.validate());
const beforeRetry=read();
read.review('Last active mod: prop.');
assert.equal(find('prop').checked,true);
assert.ok(core.hidden);
assert.deepEqual(read(),beforeRetry);
read.review('No specific mod reported');
assert.ok(core.open&&!core.hidden);
find('New pack name').value='Infantry';find('Save pack').onclick();
const reload=launchEditor(panel,{...fixture(),standard:false,roots:[],locked:[]});
select(find('Mod pack').children.find(o=>o.title==='Infantry').value);
assert.deepEqual(reload().include,['gear','prop','baseline']);
assert.deepEqual(reload().versions,{prop:'2.0.1'});
setVersion('prop','latest');
assert.equal(reload.validate(),false);
setVersion('prop','');
assert.ok(reload.validate());
assert.equal(reload().versions,undefined);
find('Reset').onclick();
assert.deepEqual(reload().include,[]);
console.log('Passed preset switching, checkbox groups, search, exclusions, locked dependencies, saved packs and reset.');

const readShared=launchEditor(panel,{...fixture(),sharedVersions:{revision:'rev',pins:{owner:'1.0.19',broken:'3.4.5'}}});
assert.equal(find('owner version').value,'1.0.19');
assert.deepEqual(readShared().versions,{owner:'1.0.19'});
assert.equal(readShared().versionRevision,'rev');
select('mission');
assert.equal(find('owner version').value,'1.0.19');
find('broken').checked=true;find('broken').onchange();
assert.equal(readShared().versions.broken,'3.4.5');
setVersion('owner','');
assert.deepEqual(readShared().versions,{broken:'3.4.5'});
assert.ok([...panel.walk()].some(e=>e.textContent?.includes('owner → Latest')));
find('Reset').onclick();
assert.equal(find('owner version').value,'1.0.19');

const modeData=fixture();
modeData.standard=false;
modeData.profile={maps:[{label:'First',scenarioId:'a'},{label:'Second',scenarioId:'b'}],defaultPack:'kit',incompatible:['broken']};
modeData.revision='v1';
modeData.packs.kit={label:'Shared kit',mods:{ww2:'Kit'}};
modeData.locked=modeData.roots;
const modeModel=selectionModel(modeData);
assert.deepEqual(modeModel.choice(),{standard:false,include:['ww2'],exclude:[],optional:[],scenarioId:'a',revision:'v1'});
modeModel.selectMap('b');
modeModel.apply('standard');
modeModel.toggle('gear',false);
assert.equal(modeModel.choice().scenarioId,'b');
assert.equal(modeModel.choice().standard,true);
assert.equal(modeModel.state('gear'),'locked');
assert.throws(()=>modeModel.selectMap('unlisted'));
modeModel.reset();
assert.equal(modeModel.choice().scenarioId,'a');
assert.equal(modeModel.preset,'kit');
console.log('Game mode maps, shared defaults and protected roots passed.');

const readMode=launchEditor(panel,modeData);
const mapPicker=[...panel.walk()].find(e=>e.tag==='select'&&e.children.some(o=>o.value==='b'));
mapPicker.value='b';mapPicker.onchange();
select('standard');
assert.equal(readMode().scenarioId,'b');
assert.equal(readMode().standard,true);
find('Reset').onclick();
assert.equal(mapPicker.value,'a');
assert.equal(readMode().scenarioId,'a');
