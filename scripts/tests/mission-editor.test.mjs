import {test} from 'node:test';
import assert from 'node:assert/strict';
import {createRequire} from 'node:module';
import {readFileSync} from 'node:fs';
import {editForm,enableEditor} from '../../dist/mission-editor.mjs';
const {JSDOM}=createRequire(import.meta.url)('jsdom');

test('staff edits send only changed fields, explicit resets and play toggles',()=>{
  const dom=new JSDOM(readFileSync(new URL('../../dist/missions.html',import.meta.url),'utf8'));
  globalThis.document=dom.window.document;
  globalThis.Option=dom.window.Option;
  const form=document.querySelector('#missionEditor');
  const read=editForm({version:'v1',fields:{name:'Example',missionType:'TVT',tags:['Old'],description:'Text'},
    overrides:['description'],plays:[{key:'a',status:'completed',removed:false,credit:1},{key:'b',status:'prior',removed:true,credit:4}]},
    form);
  assert.deepEqual(read(),{version:'v1',changes:{},reset:[],remove:[],restore:[]});
  form.elements.missionType.value='BROKEN';
  form.elements.tags.value='Night\n Airborne ';
  form.elements.maxPlayers.value='40';
  for(const box of document.querySelectorAll('#missionEditor input[type=checkbox],#editPlays input[type=checkbox]'))box.click();
  assert.equal(form.elements.description.disabled,true);
  assert.deepEqual(read(),{version:'v1',changes:{missionType:'BROKEN',tags:['Night','Airborne'],maxPlayers:40},
    reset:['description'],remove:['a'],restore:['b']});
  dom.window.close();
});

test('staff can edit the visible title and change type directly without a dialog',async t=>{
  const dom=new JSDOM(readFileSync(new URL('../../dist/missions.html',import.meta.url),'utf8'));
  globalThis.document=dom.window.document;
  globalThis.Option=dom.window.Option;
  const state={version:'one',fields:{name:'TVT (20-30) Night Watch',missionType:'TVT',description:'Briefing'},overrides:[],plays:[]};
  let sent;
  t.mock.method(globalThis,'fetch',async(url,options)=>{
    if(url.endsWith('/access'))return {status:204};
    if(url.endsWith('/csrf'))return {json:async()=>({token:'test'})};
    if(options.method==='POST'){
      sent=JSON.parse(options.body);
      return {status:400,json:async()=>({error:'Try again'})};
    }
    return {ok:true,json:async()=>state};
  });
  const form=document.querySelector('#missionEditor');
  document.querySelector('#detail').hidden=false;
  const name=document.querySelector('#missionName');
  name.textContent='Night Watch';
  await enableEditor('example');
  assert.equal(document.querySelector('dialog#missionEditor'),null);
  const quick=document.querySelector('#missionType select');
  assert.equal(quick.value,'TVT');
  name.dispatchEvent(new dom.window.MouseEvent('dblclick'));
  assert.equal(document.activeElement,form.elements.namedItem('name'));
  assert.equal(document.activeElement.value,'Night Watch');
  assert.equal(document.activeElement.selectionEnd,11);
  document.activeElement.value='Dawn';
  await form.onsubmit({preventDefault(){}});
  assert.deepEqual(sent.changes,{name:'TVT (20-30) Dawn'});
  form.querySelector('.cancel-edit').click();
  assert.equal(form.querySelector('.inline-field'),null);
  quick.value='BROKEN';
  quick.dispatchEvent(new dom.window.Event('change'));
  assert.equal(form.elements.missionType.value,'BROKEN');
  await form.onsubmit({preventDefault(){}});
  assert.deepEqual(sent.changes,{missionType:'BROKEN'});
  form.querySelector('.cancel-edit').click();
  assert.equal(quick.value,'TVT');
  document.querySelector('#editMission').click();
  assert.ok(form.classList.contains('editing'));
  assert.equal(form.querySelector('h1 input').value,'Night Watch');
  assert.equal(document.querySelector('dialog[open]'),null);
  dom.window.close();
});
