import {eventEditor} from './event-editor.js';
const byId = id => document.getElementById(id);
const {openEditor} = eventEditor(load);
const format = new Intl.DateTimeFormat(undefined, {
  month:'short', day:'numeric', year:'numeric', hour:'numeric', minute:'2-digit', timeZoneName:'short'
});
let events = [];
let canManage = false;
let next = null;
let boundary = Infinity;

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
  link.append(name, time);
  wrapper.append(link);
  if (canManage) {
    const edit = document.createElement('button');
    edit.textContent = 'Edit';
    edit.setAttribute('aria-label', 'Edit ' + event.title);
    edit.onclick = () => openEditor(event);
    wrapper.append(edit);
  }
  return wrapper;
}

function render(now) {
  const groups = {live:[], upcoming:[], past:[]};
  boundary = Infinity;
  for (const event of events) {
    const start = Date.parse(event.startsAt), end = Date.parse(event.endsAt);
    if (start > now) { groups.upcoming.push(event); boundary = Math.min(boundary, start); }
    else if (end > now) { groups.live.push(event); boundary = Math.min(boundary, end); }
    else groups.past.push(event);
  }
  groups.past.reverse();
  for (const [id, items] of Object.entries(groups)) {
    const section = byId(id);
    section.hidden = !items.length;
    section.querySelector('div').replaceChildren(...items.map(row));
  }
  next = groups.upcoming[0];
  byId('next').hidden = !next;
  byId('edit-next').hidden = !next || !canManage;
  if (next) {
    byId('next-start').dateTime = next.startsAt;
    byId('next-start').textContent = format.format(new Date(next.startsAt));
    byId('next-link').textContent = next.title;
    byId('next-link').href = '/events/' + next.id;
  }
  byId('status').textContent = groups.upcoming.length || groups.live.length ? '' : 'No upcoming events.';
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
byId('edit-next').onclick = () => { if (canManage && next) openEditor(next); };
load().then(() => {
  if (!canManage) return;
  const id = new URLSearchParams(location.search).get('edit');
  const selected = events.find(event => event.id === id);
  if (selected) openEditor(selected);
}).catch(() => { byId('status').textContent = 'Schedule unavailable. Refresh to try again.'; });
setInterval(tick, 1000);
