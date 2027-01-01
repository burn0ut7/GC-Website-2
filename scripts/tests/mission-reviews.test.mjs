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
async function fixture(initial,write,items=[]) {
  const dom=new JSDOM(html,{url:'https://test.invalid/missions?id='+id});
  const {window}=dom;
  const root=window.document.querySelector('#missionReviews');
  const calls=[];
  let current=initial;
  window.fetch=async(url,options)=>{
    calls.push({url,options});
    if (url==='/api/auth/csrf') return Response.json({token:'sample'});
    if(url.includes('/comments?'))return Response.json({items,more:false});
    if (options.method==='POST' || options.method==='DELETE') return write(options,value=>current=value);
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
  assert.match(find('.review-status').textContent,/One review/);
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

test('publishes only the confirmed text and treats names and comments as untrusted text',async t=>{
  const items=[{name:'<b>GC</b>',at:'2026-12-30T11:58:00Z',body:'<img src=x onerror="bad()">',canRemove:false}];
  const {window,find}=await fixture({...ready,canComment:true},options=>{
    assert.deepEqual(JSON.parse(options.body),{vote:'up',comment:'Check the north route.'});
    return Response.json({...ready,state:'reviewed',mine:'up',comments:1,canComment:false},{status:201});
  },items);
  t.after(()=>window.close());
  find('[data-vote=up]').click();
  assert.equal(find('.review-note').hidden,false);
  find('textarea').value='  Check the north route. ';
  find('.review-confirm').click();await tick();
  const feedback=window.document.querySelector('#missionComments');
  assert.equal(find('.review-note').hidden,true);
  assert.equal(feedback.hidden,false);
  assert.equal(feedback.querySelector('strong').textContent,items[0].name);
  assert.equal(feedback.querySelector('article p').textContent,items[0].body);
  assert.equal(feedback.querySelector('img, article button'),null);
});

test('previously reviewed can attach one comment without repeating a thumb',async t=>{
  const {window,find,calls}=await fixture({...ready,state:'reviewed',mine:'down',canComment:true},options=>{
    assert.deepEqual(JSON.parse(options.body),{vote:'comment',comment:'Great pacing.'});
    return Response.json({...ready,state:'reviewed',mine:'down',canComment:false},{status:201});
  });
  t.after(()=>window.close());
  find('.review-add').click();
  assert.equal(find('.review-confirm').disabled,true);
  assert.equal(find('[data-vote=down]').getAttribute('aria-pressed'),'true');
  find('textarea').value='Great pacing.';
  find('textarea').dispatchEvent(new window.Event('input'));
  find('.review-confirm').click();await tick();
  assert.equal(calls.length,3);
  assert.equal(find('.review-add').hidden,true);
  assert.equal(find('[data-vote=up]').disabled,true);
});

test('anonymous create, edit and delete keep one owner-only review',async t=>{
  const saved={...ready,state:'reviewed',mine:'up',up:13,revision:'v1',anonymous:true,canEditComment:true,myComment:'Honest feedback'};
  const writes=[];
  const {window,find}=await fixture({...ready,canComment:true},options=>{
    writes.push(JSON.parse(options.body));
    if(writes.length===1)return Response.json(saved,{status:201});
    if(writes.length===2)return Response.json({...saved,revision:'v2',mine:'down',myComment:'Changed'});
    if(writes.length===3)return Response.json({...ready,canComment:true,deleted:true});
    return Response.json(saved,{status:201});
  });
  t.after(()=>window.close());
  find('[data-vote=up]').click();
  const privacy=find('.review-choices').nextElementSibling;
  assert.equal(privacy.hidden,false);
  assert.equal(find('.review-status').textContent,'');
  privacy.click();
  assert.equal(find('.review-status').textContent,'');
  find('textarea').value='Honest feedback';
  find('.review-confirm').click(); await tick();
  assert.equal(privacy.hidden,true);
  assert.deepEqual(writes[0],{vote:'up',comment:'Honest feedback',anonymous:true});
  assert.equal(find('.review-edit').hidden,false);
  find('.review-edit').click();
  assert.equal(find('textarea').value,'Honest feedback');
  assert.equal(find('.review-anonymous').checked,true);
  find('.review-anonymous').click();
  window.confirm=()=>false;
  find('.review-confirm').click();
  find('.review-cancel').click();
  find('.review-edit').click();
  assert.equal(find('.review-anonymous').checked,true);
  find('[data-vote=down]').click();
  find('textarea').value='Changed';
  find('.review-confirm').click(); await tick();
  assert.deepEqual(writes[1],{vote:'edit-down',revision:'v1',anonymous:true,comment:'Changed'});
  assert.equal(find('.review-delete').hidden,true);
  find('.review-edit').click();
  assert.equal(find('.review-delete').hidden,false);
  find('.review-delete').click();
  assert.equal(writes.length,2);
  window.confirm=()=>true;
  find('.review-delete').click();await tick();
  assert.deepEqual(writes[2],{vote:'delete',revision:'v2'});
  assert.equal(find('.review-edit').hidden,true);
  assert.equal(find('.review-delete').hidden,true);
  assert.equal(find('[data-vote=down]').disabled,false);
  find('[data-vote=up]').click();
  assert.equal(find('textarea').value,'');
  assert.equal(find('.review-anonymous').checked,false);
  find('.review-confirm').click();await tick();
  assert.deepEqual(writes[3],{vote:'up'});
});

test('admins can remove an anonymous review without an author link or edit control',async t=>{
  const items=[{name:'Anonymous',body:'A comment',at:'2026-12-30T00:00:00Z',canRemove:true,canModerate:true,id:'public-id'}];
  const {window,calls}=await fixture({...ready,comments:1},(options,set)=>{
    assert.equal(options.headers['X-CSRF-TOKEN'],'sample');
    set(ready);
    return new Response(null,{status:204});
  },items);
  t.after(()=>window.close());
  const row=window.document.querySelector('#missionComments article');
  assert.equal(row.querySelector('strong').textContent,'Anonymous');
  assert.equal(row.querySelectorAll('button,a').length,1);
  window.confirm=()=>true;
  row.querySelector('button').click();await tick();
  const removal=calls.find(c=>c.options.method==='DELETE');
  assert.equal(removal.url,'/api/catalog/'+id+'/reviews/moderation/public-id');
  assert.equal(window.document.querySelector('#missionComments').hidden,true);
});
