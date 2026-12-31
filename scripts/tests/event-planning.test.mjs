import {test} from 'node:test';
import assert from 'node:assert/strict';
import {createRequire} from 'node:module';
import {readFileSync} from 'node:fs';
import {orderBook} from '../../dist/event-planning.mjs';
import {openBriefing} from '../../dist/event-briefing.mjs';
const {JSDOM}=createRequire(import.meta.url)('jsdom');
const page=name=>readFileSync(new URL('../../src/GC.Web/Pages/'+name+'.html',import.meta.url),'utf8');
const tick=()=>new Promise(resolve=>setImmediate(resolve));
const event='aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa';
const mission='11111111-1111-1111-1111-111111111111';
const initialPages=[{order:1,title:'Situation',content:'Cross the river.'}];
const slots=[{index:0,callsign:'A',name:'CO',holder:'River',claimId:'co'},
  {index:1,callsign:'A',name:'Rifleman',holder:'Spotter',claimId:'spotter',granted:false},
  {index:2,callsign:'A',name:'Medic',holder:null}];
function fixture(t,html,path){
  const w=new JSDOM(html,{url:'https://test.invalid'+path,pretendToBeVisual:true}).window;
  w.HTMLDialogElement.prototype.showModal=function(){this.open=true;};
  w.HTMLDialogElement.prototype.close=function(){this.open=false;this.dispatchEvent(new w.Event('close'));};
  const original={},timer=globalThis.setTimeout;
  for(const [name,value] of Object.entries({window:w,document:w.document,location:w.location,Option:w.Option,
    FormData:w.FormData,confirm:()=>true,fetch:null,EventSource:undefined,setTimeout:(fn,ms,...args)=>timer(fn,ms,...args).unref()})){
    original[name]=globalThis[name];globalThis[name]=value;
  }
  t.after(()=>{w.close();Object.assign(globalThis,original);});
  return {w,$:s=>w.document.querySelector(s)};
}

test('briefing orders preserve originals, limit custom pages, handle multilingual sizes and restore',()=>{
  const data={initialPages};const book=orderBook(data);
  assert.deepEqual(book.list(),[1]);
  book.update(1,'Situation','Bridge');assert.equal(initialPages[0].content,'Cross the river.');
  book.reset(1);assert.equal(book.get(1).content,'Cross the river.');
  book.update(1,'Title','🧭'.repeat(4097));assert.match(book.error(),/Shorten/);
  book.update(1,'Title','<script>');assert.match(book.error(),/plain text/);
  book.update(1,'Situation','Cross the river.');assert.equal(book.changed(1),false);
  for(let n=100;n<108;n++){assert.equal(book.next(),n);book.update(n,'Orders','Bravo');}
  assert.equal(book.next(),null);book.reset(102);assert.equal(book.next(),102);
});

test('briefing UI grants by current holder, edits orders alongside private markers, and clears on revocation',async t=>{
  const {w,$}=fixture(t,page('briefing-tools')+'<div><canvas></canvas></div>','/events/'+event+'/briefing?faction=BLUE');
  const data={missionId:mission,eventRevision:2,faction:'BLUE',factionName:'Blue',title:'Example',revision:4,commander:0,
    initialPages,pages:[],slots,canEdit:true,canGrant:true,canAssign:false,initialAvailable:true,markers:[],initialMarkers:[],initialShapes:[],shapes:[]};
  const writes=[];let access=true,state,replaced,eventStream;
  globalThis.location={href:w.location.href,replace:url=>{replaced=url;}};
  globalThis.EventSource=class {constructor(){eventStream=this;}close(){this.closed=true;}};
  globalThis.fetch=async(url,options={})=>{
    if(url==='/api/auth/csrf')return Response.json({token:'test'});
    if(options.method==='PUT'){
      assert.equal(options.headers['X-CSRF-TOKEN'],'test');writes.push([url,options.body]);
      return Response.json({revision:5});
    }
    return access?Response.json(data):new Response(null,{status:403});
  };
  const click=await openBriefing({canvas:$('canvas'),world:(x,y)=>[x,0,y],screen:v=>({x:v[0],y:v[2]}),
    setState:s=>state=s,loadTerrain(){}});
  $('#openAccess').click();await tick();
  assert.equal($('#accessDialog').open,true);
  assert.equal($('#accessList').textContent.includes('Vacant'),false);
  $('#accessSearch').value='Spot';$('#accessSearch').dispatchEvent(new w.Event('input'));
  assert.equal($('#accessList').children.length,1);
  await $('[data-holder="1"]').onclick();
  assert.match(writes[0][0],/roster\/1\/briefing-access\?revision=2&granted=true&claimId=spotter/);
  assert.equal($('[data-holder="1"]').getAttribute('aria-pressed'),'true');
  $('#accessDialog [data-close]').click();
  $('#openOrders').click();
  assert.equal($('#orderTitle').value,'Situation');
  $('#orderContent').value='Wait for smoke.';$('#orderContent').dispatchEvent(new w.Event('input'));
  $('#orderDialog [data-close]').click();
  $('[data-tool=marker]').click();
  click({button:0,offsetX:32,offsetY:40});
  assert.equal(state.markers.length,1);
  await $('#saveBriefing').onclick();
  const payload=JSON.parse(writes[1][1]);
  assert.equal(payload.revision,4);assert.equal(payload.pages[0].content,'Wait for smoke.');
  assert.deepEqual(payload.markers[0].position,[32,0,40]);
  access=false;
  await eventStream.onmessage();
  assert.equal(eventStream.closed,true);assert.equal(replaced,'/events/'+event);assert.equal(state.markers.length,0);
  assert.equal($('#briefingTools').childElementCount,0);
});

test('editor keeps photo references, handles scheduled slots and sends a CSRF-protected edit',async t=>{
  const {w,$}=fixture(t,page('event-editor'),'/events');
  const {eventEditor}=await import('../../dist/event-editor.js');
  let body,method;
  globalThis.fetch=async(url,options={})=>{
    if(url==='/api/auth/csrf')return Response.json({token:'token'});
    if(url.includes('roster-missions'))return Response.json([{name:'Example',id:mission,slots:10,terrain:'Everon'}]);
    assert.equal(options.headers['X-CSRF-TOKEN'],'token');
    body=JSON.parse(options.body);return new Response(null,{status:204});
  };
  const editor=eventEditor(m=>{method=m;});
  editor.openEditor({title:'Operation',id:event,kind:'Training',description:'',revision:3,startsAt:'2027-03-04T16:00Z',
    endsAt:'2027-03-04T20:00Z',photos:[{id:'a',alt:'Ridge'},{id:'b',alt:'Hill'}]});
  await tick();
  $('#photo-strip [data-icon=star]').click();
  $('#roster-mission').value=mission;$('#roster-mission').dispatchEvent(new w.Event('change'));
  $('#slot-gate').value='scheduled';$('#slot-gate').dispatchEvent(new w.Event('change'));
  assert.equal($('#unlock-at').required,true);$('#unlock-at').value='2027-03-01T12:00';
  $('#event-form').dispatchEvent(new w.Event('submit',{cancelable:true}));await tick();
  assert.equal(method,'PUT');assert.equal(body.slotSettings.missionId,mission);
  assert.equal(body.slotSettings.gate,'scheduled');assert.equal(body.revision,3);assert.equal(body.photos[0].id,'b');
  assert.equal($('#editor').open,false);
});

test('slotting keeps claims, team links, safe switching and staff controls in context',async t=>{
  const {w,$}=fixture(t,'<section id="event-roster" data-event="'+event+'" data-mission="'+mission+'"><div id="roster-content"></div><p id="roster-message"></p></section>','/events/'+event);
  const state={missionId:mission,mission:'Exercise',claims:{0:{name:'River',mine:true,claimId:'original',linked:true}},
    slots:[...slots.map(s=>({...s,faction:'BLUE',factionName:'Blue'})),{index:3,name:'Observer',faction:'RED',factionName:'Red'}],
    formations:{BLUE:{nodes:[{id:'a',name:'A',kind:'squad',parent:null,slots:[0,1,2]}]},
      RED:{nodes:[{id:'b',name:'B',kind:'squad',parent:null,slots:[3]}]}},briefingFactions:['BLUE'],editBriefingFaction:'BLUE',
    canManage:true,open:true,signedIn:true,mayJoin:true,revision:1};
  let pending;
  globalThis.fetch=async(url,options={})=>{
    if(url==='/api/auth/csrf')return Response.json({token:'token'});
    if(options.method==='POST'){pending=url;return new Response(null,{status:204});}
    return Response.json(state);
  };
  await import('../../dist/event-roster.js');
  await tick();
  assert.equal($('.briefing-action').getAttribute('href'),'/events/'+event+'/briefing?faction=BLUE');
  assert.equal($('.roster-heading a').getAttribute('href'),'/missions?id='+mission+'&event='+event);
  assert.equal($('.my-slot .reservation-name').textContent,'River');
  await $('button[aria-label^="Switch to Rifleman"]').onclick();
  assert.match(pending,/roster\/1\?revision=1&replace=original/);
  $('.roster-factions button:nth-child(2)').click();
  assert.equal($('.briefing-action'),null);
  assert.equal($('.slot-identity strong').textContent,'Observer');
  $('.roster-factions button:first-child').click();
  $('.roster-edit').click();
  assert.ok($('button[aria-label^="Lock slot"]'));
  assert.ok($('button[aria-label^="Remove River"]'));
  for(const el of w.document.querySelectorAll('button.event-icon')){
    assert.ok(el.getAttribute('aria-label') && el.title);
    assert.match(el.querySelector('svg path').getAttribute('d'),/^m/i);
  }
});

test('next event appears once and remaining rows link to the correct event',async t=>{
  const {w,$}=fixture(t,page('events').replace('{{editor}}',page('event-editor')).replace('{{clock}}',page('event-clock')),'/events');
  const now=Date.now();
  const events=['One','Two','Three'].map((title,index)=>({title,kind:'Training',startsAt:now+500000*(index+1),endsAt:now+500000*(index+2),
    slots:50,reserved:10,id:event+index,slotSettings:{gate:'open'}})).map(e=>({...e,startsAt:new Date(e.startsAt).toISOString(),endsAt:new Date(e.endsAt).toISOString()}));
  const interval=globalThis.setInterval;
  globalThis.setInterval=(fn,ms)=>interval(fn,ms).unref();
  globalThis.sessionCountdownParts=()=>({seconds:1});
  t.after(()=>{globalThis.setInterval=interval;delete globalThis.sessionCountdownParts;});
  globalThis.fetch=async()=>Response.json({events,canManage:true});
  await import('../../dist/events.js');
  await tick();
  assert.equal($('#next-link').textContent,'One');
  assert.equal($('#next-slots').textContent,'10 / 50 reserved · Open');
  assert.equal(w.document.querySelectorAll('.event-row').length,2);
  assert.equal($('.event-row a').getAttribute('href'),'/events/'+event+'1');
  assert.equal($('#create').hidden,false);
});
