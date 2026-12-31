import {eventEditor} from './event-editor.js';
import {action,hydrate,photoUrl} from './event-controls.mjs';
hydrate();
const byId = id => document.getElementById(id);
const {openEditor} = eventEditor(load);
const format = new Intl.DateTimeFormat(undefined, {
  month:'short', day:'numeric', year:'numeric', hour:'numeric', minute:'2-digit', timeZoneName:'short'
});
let events = [];
let canManage = false;
let next = null;
let boundary = Infinity;

function capacity(event) {
  if(!event.slots || Date.parse(event.endsAt)<=Date.now()) return '';
  const gate=event.slotSettings;
  const open=gate?.gate==='open' || (gate?.gate==='scheduled' && Date.parse(gate.unlockAt)<=Date.now());
  const status=event.slots===event.reserved?'Full':open?'Open':gate?.gate==='scheduled'?'Scheduled':'Locked';
  return event.reserved+' / '+event.slots+' reserved · '+status;
}

function row(event) {
  const wrapper = document.createElement('div');
  wrapper.className = 'event-row';
  const link = document.createElement('a');
  link.href = '/events/' + event.id;
  const name = document.createElement('span');
  const type = document.createElement('small');
  type.textContent = event.kind;
  const title = document.createElement('strong');
  title.textContent = event.title;
  name.append(type, title);
  const time = document.createElement('time');
  time.dateTime = event.startsAt;
  time.textContent = format.formatRange(new Date(event.startsAt), new Date(event.endsAt));
  const cover=event.photos?.[0];
  if(cover) {
    const img=document.createElement('img');
    img.loading='lazy';img.width=104;img.height=64;
    img.src=photoUrl(cover,true);img.alt=cover.alt;
    link.append(img);
  }
  const slots=capacity(event);
  if(slots) type.textContent+=' · '+slots;
  link.append(name,time);
  wrapper.append(link);
  if(canManage) wrapper.append(action('edit','Edit '+event.title,()=>openEditor(event)));
  return wrapper;
}

function render(now) {
  const groups = {live:[], upcoming:[], past:[]};
  boundary = Infinity;
  for (const event of events) {
    const start = Date.parse(event.startsAt), end = Date.parse(event.endsAt);
    if(event.slotSettings?.gate==='scheduled' && Date.parse(event.slotSettings.unlockAt)>now)
      boundary=Math.min(boundary,Date.parse(event.slotSettings.unlockAt));
    if (start > now) { groups.upcoming.push(event); boundary = Math.min(boundary, start); }
    else if (end > now) { groups.live.push(event); boundary = Math.min(boundary, end); }
    else groups.past.push(event);
  }
  next=groups.upcoming.shift();
  groups.past.reverse();
  for (const [id, items] of Object.entries(groups)) {
    const section = byId(id);
    section.hidden = !items.length;
    section.querySelector('div').replaceChildren(...items.map(row));
  }
  byId('next').hidden = !next;
  if (next) {
    const cover=next.photos?.[0],image=byId('next-cover');
    image.hidden=!cover;
    if(cover){image.src=photoUrl(cover,true);image.alt=cover.alt;}
    else image.removeAttribute('src');
    byId('next-label').textContent='Next event · '+next.kind;
    byId('edit-next').hidden=!canManage;
    byId('edit-next').onclick=()=>openEditor(next);
    byId('next-slots').textContent=capacity(next);
    byId('next-slots').hidden=!byId('next-slots').textContent;
    byId('next-start').dateTime = next.startsAt;
    byId('next-start').textContent = format.format(new Date(next.startsAt));
    byId('next-link').textContent = next.title;
    byId('next-link').href = '/events/' + next.id;
  }
  byId('status').textContent = next || groups.live.length ? '' : 'No upcoming events.';
  byId('status').hidden = !byId('status').textContent;
  byId('create').hidden = !canManage;
}
function tick() {
  const now = new Date();
  if (now >= boundary) render(now);
  if (!next) return;
  for (const [unit, value] of Object.entries(sessionCountdownParts(next.startsAt, now))) {
    byId('clock-' + unit).textContent = String(value).padStart(2, '0');
  }
}
async function load() {
  const response = await fetch('/api/events', {cache:'no-store'});
  if (!response.ok) throw Error('Schedule unavailable. Refresh to try again.');
  ({ events, canManage } = await response.json());
  render(new Date());
  tick();
}

byId('create').onclick = () => openEditor();
async function start(){
  try{await load();}
  catch{
    const status=byId('status');
    status.hidden=false;
    status.replaceChildren('Schedule unavailable. ',action('refresh','Retry schedule',start));
  }
}
start();
setInterval(tick, 1000);
