import {test} from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {createRequire} from 'node:module';
const {JSDOM}=createRequire(import.meta.url)('jsdom');
const html=readFileSync(new URL('../../dist/account.html',import.meta.url),'utf8');
const source=readFileSync(new URL('../../dist/account.js',import.meta.url),'utf8');
const key='gc.accountRoles.v2',marker='a'.repeat(32);
const roles=[{name:'Observer',color:123,access:[]}];
const tick=()=>new Promise(resolve=>setImmediate(resolve));

function boot(t,{scope=marker,age=0,respond}={}){
  const {window:w}=new JSDOM(html,{runScripts:'outside-only',pretendToBeVisual:true,url:'https://example.org/account.html#roles'});
  t.after(()=>w.close());
  if(scope)w.document.cookie='__Host-GC.Menu='+scope+'; Secure; Path=/';
  w.localStorage.setItem(key,JSON.stringify({marker,time:Date.now()-age,snapshot:{status:'ok',roles}}));
  const calls=[];
  w.fetch=async path=>{
    calls.push(path);
    if(path==='/api/account/settings/profile')return respond?.()??new Response('',{status:503});
    if(path==='/api/auth/status')return Response.json({discordEnabled:true,https:true});
    if(path==='/api/account/steam')return Response.json({connection:{}});
    return new Response('',{status:503});
  };
  w.eval(source);
  return {w,calls,get:id=>w.document.getElementById(id)};
}

test('only this login can restore a recent label while the database recovers',async t=>{
  for(const [scope,age,show] of [[marker,0,true],['b'.repeat(32),0,false],['',0,false],[marker,86400001,false]]){
    const {get}=boot(t,{scope,age});
    assert.equal(get('savedRoles').hidden,!show);
    if(show){
      for(const id of ['savedRoles','accountRole','roleList'])
        assert.equal(get(id).querySelector('.discord-role').style.getPropertyValue('--role-color'),'#00007b');
    }
    assert.equal(get('profile').hidden,true);
    await tick();
    assert.equal(get('savedRoles').hidden,!show);
    assert.equal(get('retryAccount').hidden,false);
  }
});

test('a recovery refresh replaces the previous role without a second network call or a stored account identifier',async t=>{
  let online=false;
  const {get,w,calls}=boot(t,{respond:()=>online?Response.json({id:'private-id',discordId:'private-discord',name:'Private Name',
    settings:{timeZone:'local',clockFormat:'auto'},membership:{status:'ok',roles:[{name:'Squad leader',color:0,access:[]}]}}):new Response('',{status:503})});
  await tick();
  online=true;get('retryAccount').click();await tick();
  assert.equal(get('profile').hidden,false);
  assert.equal(get('accountRole').textContent,'Squad leader');
  assert.equal(get('savedRoles').hidden,true);
  assert.equal(calls.filter(x=>x==='/api/account/roles').length,0);
  assert.doesNotMatch(w.localStorage.getItem(key),/private|observer/i);
});

test('a confirmed signed out response drops all displayed and persisted role data',async t=>{
  const {get,w}=boot(t,{respond:()=>new Response('',{status:401})});
  await tick();
  assert.equal(w.localStorage.getItem(key),null);
  assert.equal(get('savedRoles').hidden,true);
  assert.equal(get('roleList').children.length,0);
  assert.equal(get('signIn').hidden,false);
});
