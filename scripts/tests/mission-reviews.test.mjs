import {test} from 'node:test';
import assert from 'node:assert/strict';
import {createRequire} from 'node:module';
import {readFileSync} from 'node:fs';
import {mountReviews} from '../../dist/mission-reviews.mjs';

const {JSDOM}=createRequire(import.meta.url)('jsdom');
const html=readFileSync(new URL('../../dist/missions.html',import.meta.url),'utf8');
const id='11111111-1111-1111-1111-111111111111';
const ready={up:12,down:4,state:'ready',mine:null};
const tick=()=>new Promise(resolve=>setImmediate(resolve));
async function fixture(initial,write) {
  const dom=new JSDOM(html,{url:'https://test.invalid/missions?id='+id});
  const {window}=dom;
  const root=window.document.querySelector('#missionReviews');
  const calls=[];
  let current=initial;
  window.fetch=async(url,options)=>{
    calls.push({url,options});
    if (url==='/api/auth/csrf') return Response.json({token:'sample'});
    if (options.method==='POST') return write(options,value=>current=value);
    return Response.json(current);
  };
  await mountReviews(root,id);
  return {window,root,calls,find:s=>root.querySelector(s),change:value=>current=value};
}

test('a mission has one private confirmation, cancel, and no replay control',async t=>{
  const {window,root,calls,find}=await fixture(ready,options=>{
    assert.equal(options.headers['X-CSRF-TOKEN'],'sample');
    assert.deepEqual(JSON.parse(options.body),{vote:'down'});
    return Response.json({...ready,state:'reviewed',mine:'down',down:5},{status:201});
  });
  t.after(()=>window.close());
  assert.equal(calls.length,1);
  assert.equal(calls[0].url,'/api/catalog/'+id+'/reviews');
  assert.equal(root.hidden,false);
  const up=find('[data-vote=up]'),down=find('[data-vote=down]'),confirm=find('.review-confirm');
  up.click();
  assert.equal(confirm.hidden,false);
  assert.match(find('.review-status').textContent,/permanent/);
  root.dispatchEvent(new window.KeyboardEvent('keydown',{key:'Escape'}));
  assert.equal(confirm.hidden,true);
  assert.equal(calls.length,1);
  down.click();confirm.click();confirm.click();
  await tick();
  assert.equal(calls.length,3);
  assert.equal(down.getAttribute('aria-pressed'),'true');
  assert.equal(down.textContent.trim(),'5');
  assert.ok(up.disabled && down.disabled && confirm.hidden);
  assert.equal(window.document.querySelectorAll('#missionReviews').length,1);
});

test('a competing Discord review and a lost response never resubmit',async t=>{
  for(const lost of [false,true]) {
    const {window,find,calls}=await fixture(ready,(_,set)=>{
      const winner={...ready,state:'reviewed',mine:'down',down:5};
      if (lost) { set(winner); throw Error('offline'); }
      return Response.json(winner,{status:409});
    });
    t.after(()=>window.close());
    find('[data-vote=up]').click();
    find('.review-confirm').click();
    await tick();
    assert.equal(find('[data-vote=down]').getAttribute('aria-pressed'),'true');
    assert.equal(calls.filter(c=>c.options.method==='POST').length,1);
    assert.equal(find('.review-confirm').hidden,true);
  }
});

test('sign-in and Steam links appear for the right accounts, then refresh from another tab',async t=>{
  for (const [state,href] of [['sign_in','/auth/discord?returnUrl='],['link','/account.html#connections']]) {
    const {window,find,change}=await fixture({...ready,state});
    t.after(()=>window.close());
    assert.equal(find('.review-link').hidden,false);
    assert.ok(find('.review-link').getAttribute('href').startsWith(href));
    assert.equal(find('[data-vote=up]').disabled,true);
    change(ready);
    window.dispatchEvent(new window.PageTransitionEvent('pageshow',{persisted:true}));
    await tick();
    assert.equal(find('[data-vote=up]').disabled,false);
    assert.equal(find('.review-link').hidden,true);
  }
});
