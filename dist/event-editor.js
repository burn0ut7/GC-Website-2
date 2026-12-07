export function eventEditor(afterSave) {
  const byId = id => document.getElementById(id);
  const form = byId('event-form');
  const editor = byId('editor');
  const slotOption = byId('use-slots');
  const slotNames = form.elements.reservedSlots;
  function showSlotNames() {
    byId('slot-names').hidden = !slotOption.checked;
    slotNames.disabled = !slotOption.checked;
    slotNames.required = slotOption.checked;
  }
  slotOption.onchange = showSlotNames;
  let edited = null;
  let busy = false;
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
      for (const key of ['title','kind','description']) form.elements[key].value = event[key] ?? '';
      for (const key of ['startsAt','endsAt']) form.elements[key].value = localInput(event[key]);
    }
    slotOption.checked = Boolean(event?.reservedSlots?.length);
    slotNames.value = (event?.reservedSlots ?? []).join('\n');
    showSlotNames();
    editor.showModal();
  }
  async function submit(method) {
    if (busy) return;
    const payload = Object.fromEntries(new FormData(form));
    if (method !== 'DELETE') {
      payload.reservedSlots = slotOption.checked ? slotNames.value.split(/\r?\n/).map(name => name.trim()).filter(Boolean) : [];
      if (slotOption.checked && !payload.reservedSlots.length) {
        byId('error').textContent = 'Enter at least one slot name.';
        return;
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
  editor.addEventListener('cancel', event => { if (busy) event.preventDefault(); });
  byId('cancel').onclick = () => editor.close();
  function deleteEvent(event) {
    if (busy || !confirm('Delete ' + event.title + '?')) return;
    edited = event;
    submit('DELETE');
  }
  byId('remove').onclick = () => deleteEvent(edited);
  form.onsubmit = event => { event.preventDefault(); submit(edited ? 'PUT' : 'POST'); };
  return {openEditor, deleteEvent};
}
