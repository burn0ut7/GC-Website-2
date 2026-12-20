import {strict as assert} from 'node:assert';
import {launchEditor,selectionModel} from '../../../dist/launch-mods.mjs';

const fixture=()=>({
  standard:true,roots:['owner','gear','shared'],locked:['owner'],baseline:['baseline'],
  packs:{standard:{label:'Standard GC',mods:{owner:'Owner'}},prop:{label:'Prop Hunt',mods:{prop:'Prop',shared:'Shared'}},
    ww2:{label:'World War II',mods:{ww2:'WW2',shared:'Shared'}}},
  mods:['owner','gear','shared','prop','ww2','broken','baseline'].map(id=>({id,name:id,dependencies:id==='prop'?['shared']:[]}))
});
const model=selectionModel(fixture());
assert.deepEqual(model.choice(),{standard:true,include:[],exclude:[],optional:['gear','shared']});
model.active.add('ww2');model.active.add('prop');model.active.delete('prop');
assert.deepEqual(model.choice().include,['ww2']);
model.edits.set('owner','off');model.edits.set('shared','off');
assert.equal(model.state('owner'),'locked');
assert.deepEqual(model.choice().exclude,['shared']);
model.reset();model.active.delete('standard');
assert.equal(model.state('baseline'),'absent');
model.edits.set('broken','on');
assert.deepEqual(model.choice().include,['broken']);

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
find('Prop Hunt').onclick();
assert.ok(read().include.includes('prop'));
const select=find('shared load setting');
select.value='off';select.onchange();
assert.ok([...panel.walk()].some(e=>e.textContent?.includes('prop requires shared')));
assert.equal(find('owner load setting').disabled,true);
const beforeRetry=read();
read.review('Last active mod: prop.');
assert.equal(find('prop load setting').value,'on');
assert.equal(find('gear load setting'),undefined);
assert.deepEqual(read(),beforeRetry);
read.review('No specific mod reported');
find('New pack name').value='Infantry';find('Save pack').onclick();
const reload=launchEditor(panel,{...fixture(),standard:false,roots:[],locked:[]});
find('Infantry').onclick();
assert.deepEqual(reload().include,['gear','prop','baseline']);
find('Reset').onclick();
assert.deepEqual(reload().include,[]);
console.log('Passed pack composition, exclusions, optional gear, locked dependencies, saved packs and reset.');
