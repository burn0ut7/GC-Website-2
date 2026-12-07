const byId = id => document.getElementById(id);
const form = byId('event-form');
const editor = byId('editor');
const format = new Intl.DateTimeFormat(undefined, {
  month:'short', day:'numeric', year:'numeric', hour:'numeric', minute:'2-digit', timeZoneName:'short'
});
let events = [];
let canManage = false;
let edited = null;
let next = null;
let boundary = Infinity;
let busy = false;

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

function localInput(value) {
  const date = new Date(value);
  return new Date(date.getTime() - date.getTimezoneOffset() * 60000).toISOString().slice(0,16);
}
function openEditor(event = null) {
  edited = event;
  form.reset();
  byId('error').textContent = '';
  byId('editor-title').textContent = event ? 'Edit event' : 'Create event';
  byId('remove').hidden = !event;
  byId('zone').textContent = Intl.DateTimeFormat().resolvedOptions().timeZone;
  if (event) {
    for (const key of ['title','kind']) form.elements[key].value = event[key];
    for (const key of ['startsAt','endsAt']) form.elements[key].value = localInput(event[key]);
  }
  editor.showModal();
}
async function submit(method) {
  if (busy) return;
  const payload = Object.fromEntries(new FormData(form));
  if (method !== 'DELETE') {
    for (const key of ['startsAt','endsAt']) {
      const input = payload[key];
      payload[key] = new Date(input).toISOString();
      if (localInput(payload[key]) !== input) {
        byId('error').textContent = 'Choose a time that exists in your time zone.';
        return;
      }
    }
    if (payload.endsAt <= payload.startsAt) {
      byId('error').textContent = 'End time must be after the start.';
      return;
    }
  }
  busy = true;
  for (const button of form.querySelectorAll('button')) button.disabled = true;
  try {
    const csrf = await fetch('/api/auth/csrf');
    if (!csrf.ok) throw Error('Sign in again to manage events.');
    let url = '/api/events' + (edited ? '/' + edited.id : '');
    if (method === 'DELETE') url += '?revision=' + edited.revision;
    const response = await fetch(url, {method, headers:{
      'Content-Type':'application/json','X-CSRF-TOKEN':(await csrf.json()).token
    }, body:method === 'DELETE' ? undefined : JSON.stringify({...payload, revision:edited?.revision ?? 0})});
    if (!response.ok) {
      if ([401,403].includes(response.status)) throw Error('Your account cannot manage events.');
      throw Error((await response.json().catch(() => ({}))).error || 'Could not save the change.');
    }
    editor.close();
    await load();
  } catch (error) {
    const target = byId(editor.open ? 'error' : 'status');
    target.hidden = false;
    target.textContent = error.message;
  } finally {
    busy = false;
    for (const button of form.querySelectorAll('button')) button.disabled = false;
  }
}
editor.addEventListener('cancel', event => { if (busy) event.preventDefault(); });
byId('create').onclick = () => openEditor();
byId('edit-next').onclick = () => { if (canManage && next) openEditor(next); };
byId('cancel').onclick = () => editor.close();
byId('remove').onclick = () => { if (confirm('Delete ' + edited.title + '?')) submit('DELETE'); };
form.onsubmit = event => { event.preventDefault(); submit(edited ? 'PUT' : 'POST'); };
load().then(() => {
  if (!canManage) return;
  const id = new URLSearchParams(location.search).get('edit');
  const selected = events.find(event => event.id === id);
  if (selected) openEditor(selected);
}).catch(() => { byId('status').textContent = 'Schedule unavailable. Refresh to try again.'; });
setInterval(tick, 1000);
