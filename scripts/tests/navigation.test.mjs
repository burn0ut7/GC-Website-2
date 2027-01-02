import {test} from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync,readdirSync} from 'node:fs';
import {createRequire} from 'node:module';
const {JSDOM}=createRequire(import.meta.url)('jsdom');
const source=readFileSync(new URL('../../dist/navigation.js',import.meta.url),'utf8');
const tick=()=>new Promise(resolve=>setImmediate(resolve));
const adminPages=[{href:'/',label:'Home'},{href:'/account/player',label:'My stats'},{href:'/admin',label:'Administration'},{href:'/diagnostics',label:'Diagnostics'}];

test('page templates and scripts leave Back navigation to browser history',()=>{
  for(const directory of ['../../dist/','../../src/GC.Web/Pages/']){
    const base=new URL(directory,import.meta.url);
    for(const name of readdirSync(base).filter(name=>/\.(?:html|js|mjs)$/.test(name))){
      const body=readFileSync(new URL(name,base),'utf8');
      assert.doesNotMatch(body,/\bhistory\.(?:back\s*\(|go\s*\(\s*-1\s*\))|data-icon=["']back["']|aria-label=["']Back(?: to [^"']*)?["']/i,name);
      if(name.endsWith('.html')){
        const page=JSDOM.fragment(body);
        for(const item of page.querySelectorAll('a,button'))
          assert.doesNotMatch(item.textContent.trim(),/^(?:←|Back(?: to\b|$))/i,name);
      }
    }
  }
});

test('Explore keeps the same order across cached and refreshed menus with the brand as the only home link',async t=>{
  const {window:w}=new JSDOM('<header class="quiet-header"></header>',{url:'https://example.org/server-mods',runScripts:'outside-only'});
  t.after(()=>w.close());
  const d=w.document,marker='a'.repeat(32);
  d.cookie='__Host-GC.Menu='+marker+'; Secure; Path=/';
  w.localStorage.setItem('gc.menu.3',JSON.stringify({marker,at:Date.now()-60000,admin:true,stats:true,diagnostics:true}));
  w.fetch=async()=>Response.json(adminPages);
  w.eval(source);
  const labels=()=>[...d.querySelectorAll('.pages-panel a')].map(a=>a.textContent);
  const expected=['Events','Mods','After Action Report','Media','Donations','Account','Administration'];
  assert.deepEqual(labels(),expected);
  await tick();
  assert.deepEqual(labels(),expected);
  assert.equal(d.querySelectorAll('a[href="/"]').length,1);
  assert.equal(d.querySelector('.quiet-brand').pathname,'/');
  assert.ok(d.querySelector('.pages-panel a[href="/server-mods"][aria-current="page"] svg path'));
  assert.ok(d.querySelector('.pages-panel a[href="/account.html"] svg path'));
});

test('first click after sign-in uses the matching temporary display hint and defers to the response',async t=>{
  const {window:w}=new JSDOM('<header class="quiet-header"></header>',{url:'https://example.org/events',runScripts:'outside-only'});
  t.after(()=>w.close());
  let finish;
  w.fetch=()=>new Promise(resolve=>{finish=()=>resolve({ok:true,json:()=>[{href:'/',label:'Home'}]});});
  for(const key of ['Menu','FirstMenu'])w.document.cookie='__Host-GC.'+key+'='+'e'.repeat(32)+'; Secure; Path=/';
  w.eval(source);w.document.querySelector('.pages-toggle').click();
  assert.ok(w.document.querySelector('a[href="/admin"]'));
  finish();await tick();
  assert.equal(w.document.querySelector('a[href="/admin"]'),null);
  w.sessionStorage.clear();w.document.querySelector('header').replaceChildren();w.mountNavigation();
  assert.equal(w.document.querySelector('a[href="/admin"]'),null);
  w.document.cookie='__Host-GC.Menu='+'b'.repeat(32)+'; Secure; Path=/';
  w.document.querySelector('.pages-toggle').click();
  assert.equal(w.document.querySelector('a[href="/admin"]'),null);
});

test('Explore warms staff links before the first click, keeps them across opens and scopes them to sign-in',async t=>{
  const {window:w}=new JSDOM('<header class="quiet-header"></header>',{url:'https://example.org/events',runScripts:'outside-only'});
  t.after(()=>w.close());
  const d=w.document;
  const switchLogin=char=>d.cookie='__Host-GC.Menu='+char.repeat(32)+'; Secure; Path=/';
  const admin=()=>d.querySelector('a[href="/admin"]');
  const button=()=>d.querySelector('.pages-toggle');
  switchLogin('a');
  let requests=0,complete;
  w.fetch=()=>{requests++;return new Promise(resolve=>{complete=pages=>resolve({ok:true,json:()=>pages});});};
  w.eval(source);
  assert.equal(requests,1);
  button().click();button().click();
  complete(adminPages);await tick();
  const link=admin();
  assert.ok(link);
  button().click();button().click();button().click();
  assert.equal(requests,1);
  assert.equal(admin(),link);
  d.querySelector('.quiet-header').replaceChildren();
  w.mountNavigation();
  button().click();assert.ok(admin());
  assert.equal(requests,1);
  button().click();switchLogin('b');button().click();
  assert.equal(admin(),null);
  assert.equal(requests,2);
  complete(adminPages);await tick();
  assert.ok(admin());
  d.cookie='__Host-GC.Menu=; Secure; Path=/; Max-Age=0';
  w.dispatchEvent(new w.PageTransitionEvent('pageshow',{persisted:true}));
  assert.equal(admin(),null);
  complete([{href:'/account.html',label:'Sign in'}]);await tick();
  assert.equal(d.querySelector('.pages-panel a').textContent,'Sign in');
});

test('Events restores the same sign-in after idle time and across tabs while the role check is pending',async t=>{
  for(const [key,age] of [['sessionStorage',315000],['localStorage',45000],['localStorage',86400000]]){
    const {window:w}=new JSDOM('<header class="quiet-header"></header>',{url:'https://example.org/events',runScripts:'outside-only'});
    t.after(()=>w.close());
    const marker='f'.repeat(32);
    w.document.cookie='__Host-GC.Menu='+marker+'; Secure; Path=/';
    w[key].setItem('gc.menu.3',JSON.stringify({marker,at:Date.now()-age,admin:true}));
    let checks=0,finish;
    w.fetch=()=>{checks++;return new Promise(resolve=>{finish=()=>resolve({ok:true,json:()=>[{href:'/',label:'Home'}]});});};
    w.eval(source);
    w.document.querySelector('.pages-toggle').click();
    assert.ok(w.document.querySelector('a[href="/admin"]'),key+' first paint at '+age);
    assert.equal(checks,1);
    finish();await tick();
    assert.equal(w.document.querySelector('a[href="/admin"]'),null);
    w.document.querySelector('header').replaceChildren();w.mountNavigation();
    assert.equal(w.document.querySelector('a[href="/admin"]'),null);
  }
});

test('a refreshed menu removes revoked links and never restores arbitrary cached URLs',async t=>{
  const {window:w}=new JSDOM('<header class="quiet-header"></header>',{url:'https://example.org/events',runScripts:'outside-only'});
  t.after(()=>w.close());
  const marker='c'.repeat(32);
  w.document.cookie='__Host-GC.Menu='+marker+'; Secure; Path=/';
  w.sessionStorage.setItem('gc.menu.3',JSON.stringify({marker,at:Date.now()-25000,admin:true,href:'https://invalid.test/'}));
  w.fetch=async()=>({ok:true,json:()=>[{href:'/',label:'Home'}]});
  w.eval(source);
  assert.ok(w.document.querySelector('a[href="/admin"]'));
  assert.equal(w.document.querySelector('a[href="https://invalid.test/"]'),null);
  await tick();
  assert.equal(w.document.querySelector('a[href="/admin"]'),null);
});

test('Sign in is first and keyboard accessible before session lookup and remains focused after refresh',async()=>{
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
    assert.deepEqual(links.map(a=>a.textContent),['Sign in','Events','Mods','After Action Report','Media','Donations']);
    assert.equal(links[0].pathname,'/account.html');
    assert.equal(d.querySelectorAll('[aria-current]').length,0);
    reply({ok:true,json:()=>links.map(a=>({href:a.getAttribute('href'),label:a.pathname==='/account.html'?'Sign in':a.textContent}))});
    await new Promise(resolve=>setImmediate(resolve));
    assert.equal(d.activeElement,links[0]);
    assert.equal(d.querySelector('a[href="/account.html"] span').textContent,'Sign in');
    assert.equal(d.querySelectorAll('.pages-panel svg[aria-hidden=true]').length,links.length);
    key('Escape');
    assert.equal(d.activeElement,button);
    assert.equal(button.getAttribute('aria-expanded'),'false');
  }finally{w.close();}
});

test('temporary database outage keeps this login’s menu only',async t=>{
  const {window:w}=new JSDOM('<header class="quiet-header"></header>',{url:'https://example.org/events',runScripts:'outside-only'});
  t.after(()=>w.close());
  const marker='1'.repeat(32);
  w.document.cookie='__Host-GC.Menu='+marker+'; Secure; Path=/';
  w.localStorage.setItem('gc.menu.3',JSON.stringify({marker,at:Date.now()-10000,admin:true}));
  w.fetch=async()=>new Response('',{status:503});
  w.eval(source);
  await tick();
  assert.ok(w.document.querySelector('a[href="/admin"]'));
  w.document.cookie='__Host-GC.Menu='+'2'.repeat(32)+'; Secure; Path=/';
  w.document.querySelector('.pages-toggle').click();
  assert.equal(w.document.querySelector('a[href="/admin"]'),null);
});
