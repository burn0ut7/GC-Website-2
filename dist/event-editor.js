import {photoEditor} from './event-photo-editor.mjs';
import {hydrate} from './event-controls.mjs';
export function eventEditor(afterSave) {
  const byId = id => document.getElementById(id);
  const form = byId('event-form');
  const editor = byId('editor');
  hydrate(editor);
  const gallery=photoEditor(form);
  const mission = byId('roster-mission');
  const gate = byId('slot-gate');
  const unlock = byId('unlock-at');
  let generation = 0;
  let initialRoster;
  function rosterSelection() {
    return [mission.value, gate.value, unlock.value];
  }
  function showGate() {
    const selected = mission.value && mission.value !== 'none' && mission.value !== 'legacy';
    byId('roster-access').hidden = !selected;
    const scheduled = selected && gate.value === 'scheduled';
    byId('unlock-field').hidden = !scheduled;
    unlock.required = Boolean(scheduled);
  }
  mission.onchange = gate.onchange = showGate;
  async function loadMissions(event) {
    const request = ++generation;
    const current = event?.slotSettings;
    mission.replaceChildren(new Option('No mission', 'none'));
    if (current?.missionId) mission.add(new Option(current.missionName, current.missionId));
    else if (event?.reservedSlots?.length) mission.add(new Option('Keep existing slots', 'legacy'));
    mission.value = current?.missionId || (event?.reservedSlots?.length ? 'legacy' : 'none');
    gate.value = current?.gate || 'locked';
    unlock.value = current?.unlockAt ? localInput(current.unlockAt) : '';
    showGate();
    initialRoster = rosterSelection();
    try {
      const response = await fetch('/api/events/roster-missions', {cache:'no-store'});
      if (!response.ok) throw Error();
      const rows = await response.json();
      if (request !== generation) return;
      for (const row of rows) {
        if (row.id !== current?.missionId) mission.add(new Option([row.name,row.terrain,row.slots+' slots'].filter(Boolean).join(' · '), row.id));
      }
      if (!rows.length) byId('error').textContent = 'No published missions with slot metadata are available.';
    } catch {
      if (request === generation) byId('error').textContent = 'Mission list unavailable. Reopen the editor to retry.';
    }
  }
  let edited = null;
  let busy = false;
  function localInput(value) {
    const date = new Date(value);
    return new Date(date.getTime() - date.getTimezoneOffset() * 60000).toISOString().slice(0,16);
  }
  function openEditor(event = null) {
    edited = event;
    form.reset();
    gallery.reset(event?.photos);
    byId('error').textContent = '';
    byId('editor-title').textContent = event ? 'Edit event' : 'Create event';
    byId('remove').hidden = !event;
    byId('zone').textContent = 'Time · '+Intl.DateTimeFormat().resolvedOptions().timeZone.replaceAll('_',' ');
    if (event) {
      for (const key of ['title','kind','description']) form.elements[key].value = event[key] ?? '';
      for (const key of ['startsAt','endsAt']) form.elements[key].value = localInput(event[key]);
    }
    else {
      const start=Math.ceil((Date.now()+3600000)/1800000)*1800000;
      form.elements.kind.value='Operation';
      form.elements.startsAt.value=localInput(start);form.elements.endsAt.value=localInput(start+7200000);
    }
    loadMissions(event);
    editor.showModal();
  }
  async function submit(method) {
    if (busy || gallery.processing) return;
    const payload = Object.fromEntries(new FormData(form));
    if (method !== 'DELETE') {
      payload.photos=gallery.photos;
      const rosterChanged = rosterSelection().some((value, i) => value !== initialRoster[i]);
      if (mission.value !== 'legacy' && (!edited || rosterChanged)) {
        const missionId = mission.value === 'none' ? null : mission.value;
        if(edited?.slotSettings?.missionId && edited.slotSettings.missionId!==missionId &&
            !confirm('Changing the mission removes its briefing and roster edits. Continue?')) return;
        const scheduled = missionId && gate.value === 'scheduled';
        if (scheduled && (!unlock.value || localInput(new Date(unlock.value)) !== unlock.value)) {
          byId('error').textContent = 'Choose a valid local unlock time.';
          return;
        }
        payload.slotSettings = {missionId, gate:missionId ? gate.value : 'locked',
          unlockAt:scheduled ? new Date(unlock.value).toISOString() : null};
        payload.reservedSlots = [];
      }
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
      await afterSave(method);
    } catch (error) {
      const target = byId(editor.open ? 'error' : 'status');
      target.hidden = false;
      target.textContent = error.message;
    } finally {
      busy = false;
      for (const button of form.querySelectorAll('button')) button.disabled = false;
    }
  }
  editor.addEventListener('close',()=>{generation++;gallery.reset([]);});
  editor.addEventListener('cancel', event => { if (busy) event.preventDefault(); });
  byId('cancel').onclick = () => editor.close();
  function deleteEvent(event) {
    if (busy || !confirm('Delete ' + event.title + '?')) return;
    edited = event;
    submit('DELETE');
  }
  byId('remove').onclick = () => deleteEvent(edited);
  form.onsubmit = event => { event.preventDefault(); submit(edited ? 'PUT' : 'POST'); };
  return {openEditor};
}
