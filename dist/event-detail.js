import {eventEditor} from './event-editor.js';

const event = JSON.parse(document.getElementById('event-data').textContent);
const {openEditor, deleteEvent} = eventEditor(method => {
  if (method === 'DELETE') location.assign('/events');
  else location.reload();
});
document.getElementById('edit-event').onclick = () => openEditor(event);
document.getElementById('delete-event').onclick = () => deleteEvent(event);
