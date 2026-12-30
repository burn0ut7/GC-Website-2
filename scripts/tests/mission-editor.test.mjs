import {test} from 'node:test';
import assert from 'node:assert/strict';
import {createRequire} from 'node:module';
import {readFileSync} from 'node:fs';
import {editForm} from '../../dist/mission-editor.mjs';
const {JSDOM}=createRequire(import.meta.url)('jsdom');

test('staff edits send only changed fields, explicit resets and play toggles',()=>{
  const dom=new JSDOM(readFileSync(new URL('../../dist/missions.html',import.meta.url),'utf8'));
  globalThis.document=dom.window.document;
  globalThis.Option=dom.window.Option;
  const form=document.querySelector('#missionEditor form');
  const read=editForm({version:'v1',fields:{name:'Example',missionType:'TVT',tags:['Old'],description:'Text'},
    overrides:['description'],plays:[{key:'a',status:'completed',removed:false,credit:1},{key:'b',status:'prior',removed:true,credit:4}]},
    form.querySelector('.edit-body'));
  assert.deepEqual(read(),{version:'v1',changes:{},reset:[],remove:[],restore:[]});
  form.elements.missionType.value='BROKEN';
  form.elements.tags.value='Night\n Airborne ';
  form.elements.maxPlayers.value='40';
  for(const box of form.querySelectorAll('input[type=checkbox]'))box.click();
  assert.equal(form.elements.description.disabled,true);
  assert.deepEqual(read(),{version:'v1',changes:{missionType:'BROKEN',tags:['Night','Airborne'],maxPlayers:40},
    reset:['description'],remove:['a'],restore:['b']});
  dom.window.close();
});
