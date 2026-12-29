// Isolated DOM checks. No running browser, user data, network, or UI automation.
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {createRequire} from 'node:module';
import {test} from 'node:test';
import {setTimeout as delay} from 'node:timers/promises';
import {preview,sources} from '../../dist/media-gallery.mjs';
import {mount} from '../../dist/media-account.mjs';

const {JSDOM}=createRequire(import.meta.url)('jsdom');
const id='11111111-1111-1111-1111-111111111111',other='22222222-2222-2222-2222-222222222222';
const author='33333333-3333-3333-3333-333333333333',mission='44444444-4444-4444-4444-444444444444';
const photo={id,provider:'discord',title:'<script>bad()</script>',creator:'Test <img>',creatorId:author,
  kind:'photo',publishedAt:'2026-12-28T12:00:00Z',files:2,groupId:id};
const clip={...photo,id:other,kind:'video',title:'Crossing'};
const normal={publish:false,moderate:false,channels:[]};
const creator={...normal,publish:true,creatorId:author,uploadUrl:'https://discord.com/channels/1/33'};
const $=selector=>document.querySelector(selector),all=selector=>[...document.querySelectorAll(selector)];
const command=label=>$('dialog[open] [aria-label="'+label+'"]');
const click=async target=>{assert.ok(target,'control missing');target.click();await delay(2);};

function setup(path='/media',rights=normal,items=[photo,clip]){
  const account=path.startsWith('/account');
  const html=readFileSync(new URL(account?'../../dist/account.html':'../../src/GC.Web/Pages/media.html',import.meta.url),'utf8');
  const dom=new JSDOM(html,{url:'https://new.globalconflicts.net'+path});
  const {window}=dom;
  window.HTMLDialogElement.prototype.showModal=function(){this.open=true;};
  window.HTMLDialogElement.prototype.close=function(){this.open=false;this.dispatchEvent(new window.Event('close'));};
  Object.assign(globalThis,{window,document:window.document,history:window.history,location:window.location});
  const calls=[];
  globalThis.fetch=async (resource,options={})=>{
    const url=new URL(resource,location.origin);calls.push({url,options});
    if(url.pathname==='/api/media/me')return Response.json(await rights);
    if(url.pathname==='/api/auth/csrf')return Response.json({token:'csrf'});
    if(url.pathname==='/api/media/missions')return Response.json([{id:mission,name:'Operation Birch',map:'Everon'}]);
    if(url.pathname==='/api/media/creators')return Response.json([{id:author,name:'Reporter',posts:items.length,
      youTube:'UC1',twitch:'reporter'}]);
    if(options.method){
      assert.equal(options.headers['X-CSRF-TOKEN'],'csrf');
      return new Response(null,{status:204});
    }
    if(url.pathname==='/api/media'){
      const param=name=>url.searchParams.get(name);
      return Response.json({items:items.filter(x=>(!param('kind')||param('kind')===x.kind)&&(!param('post')||param('post')===x.id)),next:null});
    }
    throw Error('Unmatched fixture '+url.pathname);
  };
  return calls;
}
let serial=0;
function load(){return import('../../dist/media.js?test='+(++serial));}

test('visitors can filter, play native video, and follow creator links without management controls',async()=>{
  const calls=setup();
  await load();
  assert.equal(all('.media-thumb').length,2);
  assert.equal($('.media-credits').textContent.includes('Test <img>'),true);
  assert.equal($('.media-title script'),null);
  assert.equal($('.media-manage'),null);
  assert.equal($('[data-kind=live]').hidden,true);
  assert.ok($('#mediaTools').hidden);
  await click($('[data-kind=video]'));
  assert.equal(all('.media-thumb').length,1);
  assert.equal(calls.at(-1).url.searchParams.get('kind'),'video');
  await click($('.media-thumb'));
  assert.equal($('.media-stage video').controls,true);
  assert.equal(command('Remove post'),null);
  assert.equal($('.media-author').getAttribute('href'),'/media?creator='+author);
  await click(command('Close'));
  setup('/media',{...normal,twitch:true});
  await load();assert.equal($('[data-kind=live]').hidden,false);
  await click($('[data-kind=live]'));
  assert.equal($('.media-feedback').textContent,'No live streams');
});

test('shared links open the intended item and stale links have a recovery path',async()=>{
  setup('/media?post='+id);
  await load();
  assert.ok($('dialog[open]'));
  assert.equal($('.media-stage img').getAttribute('src'),'/api/media/'+id+'/file');
  await click(command('Close'));
  await click($('[data-kind=""]'));
  assert.equal(all('.media-tile').length,2);
  assert.equal(location.search,'');
  setup('/media?post='+mission);
  await load();
  assert.equal($('.media-feedback').textContent,'Post unavailable');
  await click($('.media-chip button'));assert.equal(all('.media-tile').length,2);
});

test('directory links remain accessible after the last post and staff can revoke independently',async()=>{
  const calls=setup('/media?kind=creators',{...normal,moderate:true},[]);
  await load();
  assert.equal($('#mediaFeed').hidden,true);
  assert.equal($('.media-profile a').getAttribute('href'),'/media?creator='+author);
  assert.equal($('.media-profile small').textContent,'0 posts');
  assert.deepEqual(all('.media-socials a').map(a=>a.href),['https://www.youtube.com/channel/UC1','https://www.twitch.tv/reporter']);
  assert.equal(calls.at(-1).url.searchParams.get('manage'),'true');
  await click($('.media-profile button'));
  assert.match($('.media-confirm').textContent,/Reporter/);
  await click($('.media-confirm .media-danger'));
  assert.equal(calls.at(-1).url.pathname,'/api/media/creators/'+author+'/role');
  assert.match($('.media-profile').textContent,/Media role revoked/);
});

test('moderation is available even when authorization is slower than the feed',async()=>{
  let deliver;
  const rights=new Promise(done=>{deliver=done;});
  const calls=setup('/media',rights);
  const mounted=load();await delay(10);
  deliver({...normal,moderate:true});await mounted;
  await click($('.media-manage'));
  await click(command('Edit caption'));
  $('.media-caption').value='Crossing the <bridge>';
  await click($('.media-confirm .media-primary'));
  assert.equal(calls.at(-1).url.pathname,'/api/media/'+id+'/caption');
  assert.deepEqual(JSON.parse(calls.at(-1).options.body),{caption:'Crossing the <bridge>'});
  assert.equal($('.media-description strong').textContent,'Crossing the <bridge>');
  await click(command('Revoke Media role'));
  assert.match($('.media-confirm').textContent,/Test <img>/);
  await click($('.media-confirm .media-danger'));
  assert.equal(calls.at(-1).url.pathname,'/api/media/creators/'+author+'/role');
  await click(command('Remove post'));
  assert.match($('.media-confirm').textContent,/entire Discord message.*2 files/);
  await click($('.media-confirm .media-link'));
  assert.ok(!calls.some(c=>c.url.pathname==='/api/media/'+id));
});

test('creator selection updates all attachments, never another creator or a different message',async()=>{
  const calls=setup('/media',creator,[{...photo},{...clip},{...photo,id:mission,groupId:mission,creatorId:other}]);
  await load();
  assert.equal($('#mediaUpload').href,creator.uploadUrl);
  assert.equal($('#mediaTools').hidden,false);
  await click($('.media-thumb'));
  await click(command('Tag mission'));
  assert.match($('.media-picker h2').textContent,/all 2 files/);
  await click($('.media-options button'));
  assert.equal(calls.at(-1).options.method,'PUT');
  assert.equal(calls.at(-1).url.pathname,'/api/media/'+id+'/mission/'+mission);
  await click(command('Next'));
  assert.equal($('.media-description .media-mission').getAttribute('href'),'/missions?id='+mission);
  await click(command('Next'));
  assert.equal($('.media-description .media-mission'),null);
  assert.equal(command('Remove post'),null);
  assert.equal(command('Tag mission'),null);
});

test('account requires explicit channel selection, with unavailable services clearly distinguished',async()=>{
  const calls=setup('/account.html?mediaChoice='+id+'#media',{...creator,twitch:false,
    selection:{provider:'youtube',channels:[{name:'Primary',key:'UC1'},{name:'Primary',key:'UC2'}]}});
  await mount();
  assert.equal($('#accountMediaLink').hidden,false);
  assert.equal($('.media-channel button').textContent,'Connect via Discord');
  assert.match($('.media-channel:last-child').textContent,/Profile link only/);
  assert.equal($('.media-channel:last-child button').textContent,'Link profile via Discord');
  assert.ok($('.media-confirm').textContent.includes('Reforger'));
  assert.equal(calls.filter(c=>c.options.method).length,0);
  assert.match($('.media-confirm select option').textContent,/UC1/);
  $('.media-confirm select').value='1';
  $('.media-confirm select').onchange();
  assert.equal($('.media-confirm a').href,'https://www.youtube.com/channel/UC2');
  await click($('.media-confirm .media-primary'));
  const activation=calls.find(c=>c.options.method==='POST');
  assert.equal(activation.url.pathname,'/api/media/activate/'+id+'/1');
  assert.equal(location.search,'');
});

test('mission previews collapse when empty and expose a retry on failure',async()=>{
  setup('/media',normal,[]);
  const container=$('#mediaFeed');
  await preview(container,{mission});
  assert.ok(container.hidden);
  globalThis.fetch=async()=>new Response(null,{status:503});
  await preview(container,{mission});
  assert.equal(container.hidden,false);assert.ok($('[aria-label=Retry]'));
});

test('Twitch profile link requires consent and sends the explicit profile-only flag',async()=>{
  const pending={...creator,twitch:false,selection:{provider:'twitch',channels:[{name:'Reporter',key:'2'}]}};
  const calls=setup('/account.html?mediaChoice='+id+'#media',pending);
  await mount();
  assert.match($('.media-confirm').textContent,/Public profile link · no alerts/);
  assert.equal($('.media-confirm .media-primary').textContent,'Add to profile');
  await click($('.media-confirm .media-primary'));
  assert.equal(calls.find(c=>c.options.method==='POST').url.searchParams.get('profileOnly'),'true');
});

test('a taken channel does not lock a different verified choice',async()=>{
  setup('/account.html?mediaChoice='+id+'#media',{...creator,
    selection:{provider:'youtube',channels:[{name:'Taken',key:'UC1'},{name:'New',key:'UC2'}]}});
  await mount();
  const request=globalThis.fetch;
  globalThis.fetch=(url,options)=>url.endsWith('/0')?new Response(null,{status:409}):request(url,options);
  const submit=$('.media-confirm .media-primary'),select=$('.media-confirm select');
  await click(submit);
  assert.equal(submit.disabled,true);
  select.value='1';select.onchange();
  assert.equal(submit.disabled,false);
  assert.equal($('.media-confirm .media-feedback').textContent,'');
  await click(submit);
  assert.equal($('.media-confirm'),null);
});

test('provider players are opt-in and scoped to the page host',()=>{
  setup();
  const live=sources({provider:'twitch',channel:'player11',key:'live-2',kind:'live'});
  assert.equal(new URL(live.embed).searchParams.get('parent'),'new.globalconflicts.net');
  assert.equal(new URL(live.embed).searchParams.get('autoplay'),'false');
  assert.equal(new URL(sources({provider:'youtube',key:'abc123'}).embed).host,'www.youtube-nocookie.com');
});
