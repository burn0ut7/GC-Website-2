import {eventEditor} from './event-editor.js';

const event = JSON.parse(document.getElementById('event-data').textContent);
const {openEditor} = eventEditor(method => {
  if (method === 'DELETE') location.assign('/events');
  else location.reload();
});
document.getElementById('edit-event').onclick = () => openEditor(event);
