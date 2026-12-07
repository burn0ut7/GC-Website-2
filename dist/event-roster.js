const section = document.getElementById('event-roster');
const content = document.getElementById('roster-content');
const message = document.getElementById('roster-message');
const endpoint = '/api/events/' + section.dataset.event + '/roster';
let state, signature, refreshTimer, pending = false;
function node(tag, text) {
  const el = document.createElement(tag);
  el.textContent = text;
  return el;
}
function render() {
  const list = document.createElement('ol');
  list.className = 'mission-roster';
  const mine = Object.values(state.claims).some(claim => claim.mine);
  state.slots.forEach((slot, i) => {
    const li = document.createElement('li');
    const details = document.createElement('div');
    const team = [slot.faction || slot.loadoutFaction, slot.group, slot.callsign].filter(Boolean);
    details.append(node('small',team.join(' · ')), node('strong',slot.name || 'Slot ' + (i+1)));
    if (slot.roleDescription) details.append(node('span',slot.roleDescription));
    li.append(details);
    const claim = state.claims[i];
    if (claim) li.append(node('span',claim.name));
    if (claim?.mine || (state.open && !claim && !mine && state.mayJoin)) {
      const button = node('button',claim?.mine ? 'Release slot' : 'Join slot');
      button.type = 'button';
      button.setAttribute('aria-label',button.textContent + ' · ' + (slot.name || (i+1)));
      button.onclick = () => change(i, claim?.mine ? 'DELETE' : 'POST');
      li.append(button);
    }
    list.append(li);
  });
  const header = document.createElement('div');
  header.className = 'event-heading';
  const mission = node('a',state.mission);
  mission.href = '/missions?id=' + encodeURIComponent(state.missionId);
  let label = state.ended ? 'Event ended' : state.open ? 'Reservations open' : 'Reservations locked';
  if (!state.ended && !state.open && state.gate === 'scheduled')
    label = 'Opens ' + new Intl.DateTimeFormat(undefined,{dateStyle:'medium',timeStyle:'long'}).format(new Date(state.unlockAt));
  header.append(mission, node('span',label));
  if (state.open && !state.signedIn) {
    const login=node('a','Sign in to reserve');
    login.href='/login?returnUrl='+encodeURIComponent(location.pathname);
    header.append(login);
  }
  content.replaceChildren(header,list);
}
async function refresh() {
  clearTimeout(refreshTimer);
  try {
    const response = await fetch(endpoint,{cache:'no-store'});
    if (response.status === 204) { if (state) location.reload(); return; }
    if (!response.ok) throw Error();
    const latest = await response.json();
    const json = JSON.stringify(latest);
    state = latest;
    if (json !== signature) { render(); signature=json; }
    if (message.dataset.retry) { message.textContent=''; delete message.dataset.retry; }
  } catch {
    message.textContent='Roster unavailable. Retrying…';
    message.dataset.retry='1';
  } finally {
    let delay=30000;
    if (state?.gate === 'scheduled' && !state.ended && !state.open && Date.parse(state.unlockAt)>Date.now())
      delay=Math.min(delay,Date.parse(state.unlockAt)-Date.now()+100);
    refreshTimer=setTimeout(refresh,delay);
  }
}
async function change(slot, method) {
  if (pending) return;
  pending=true;
  clearTimeout(refreshTimer);
  const revision=state.revision;
  message.textContent='';
  try {
    const token=await fetch('/api/auth/csrf');
    if (!token.ok) throw Error('Sign in again to manage your slot.');
    const response=await fetch(endpoint+'/'+slot+'?revision='+revision,{
      method,headers:{'X-CSRF-TOKEN':(await token.json()).token}});
    if (!response.ok) throw Error((await response.json().catch(()=>({}))).error || 'Your account could not change this reservation.');
  } catch (error) {message.textContent=error.message;}
  finally {await refresh(); pending=false;}
}
refresh();
