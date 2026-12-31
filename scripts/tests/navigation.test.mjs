import {test} from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {createRequire} from 'node:module';
const {JSDOM}=createRequire(import.meta.url)('jsdom');
const source=readFileSync(new URL('../../dist/navigation.js',import.meta.url),'utf8');

test('Missions is keyboard accessible before session lookup and remains focused after refresh',async()=>{
  const {window:w}=new JSDOM('<header class="quiet-header"></header>',{
    url:'https://example.org/missions/archive',runScripts:'outside-only'});
  try{
    const d=w.document;
    let reply;
    w.fetch=()=>new Promise(resolve=>{reply=resolve;});
    w.eval(source);
    const button=d.querySelector('.pages-toggle');
    button.focus();
    const key=key=>d.activeElement.dispatchEvent(new w.KeyboardEvent('keydown',{key,bubbles:true}));
    key('ArrowDown');
    const links=[...d.querySelectorAll('.pages-panel a')];
    assert.equal(d.activeElement,links[0]);
    const missions=links.find(a=>a.pathname==='/missions');
    assert.equal(missions.textContent,'Missions');
    assert.equal(missions.getAttribute('aria-current'),'location');
    assert.equal(d.querySelectorAll('[aria-current]').length,1);
    missions.focus();
    reply({ok:true,json:()=>links.map(a=>({href:a.getAttribute('href'),label:a.pathname==='/account.html'?'Sign in':a.textContent}))});
    await new Promise(resolve=>setImmediate(resolve));
    assert.equal(d.activeElement,missions);
    assert.equal(d.querySelector('a[href="/account.html"] span').textContent,'Sign in');
    assert.equal(d.querySelectorAll('.pages-panel svg[aria-hidden=true]').length,links.length);
    key('Escape');
    assert.equal(d.activeElement,button);
    assert.equal(button.getAttribute('aria-expanded'),'false');
  }finally{w.close();}
});
