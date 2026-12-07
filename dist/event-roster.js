import {factionColor} from './playback-model.mjs';
import {actorIcon} from './playback-icons.mjs';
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
let selectedFaction, managingAccess=false, organizing=false, groupName='';
let drag=null;
function editableGroups() {
  return organizing && (state.canManage || state.editBriefingFaction===selectedFaction);
}
function tree() { return state.formations[selectedFaction]; }
function editGroup(action,fields={}) {
  return change('groups','POST','','',{action,faction:selectedFaction,version:tree().version,...fields});
}
let picked=null;
function canDrop(id,parent,before) {
  if(!id || id===before) return false;
  for(let current=parent;current;current=tree().nodes.find(n=>n.id===current)?.parent) {
    if(current===id) return false;
  }
  return true;
}
function place(id,parent,before) {
  if(!editableGroups() || !canDrop(id,parent,before)) return;
  picked=null;drag=null;
  void editGroup('move',{source:id,parent,before});
  render();
}
function dropButton(label,parent,before=null) {
  const button=node('button',label);
  button.type='button';button.className='formation-drop';
  button.disabled=Boolean(picked && !canDrop(picked,parent,before));
  button.onclick=()=>place(picked,parent,before);
  button.ondragover=e=>{
    if(!canDrop(drag,parent,before)) return;
    e.preventDefault();button.classList.add('over');e.dataTransfer.dropEffect='move';
  };
  button.ondragleave=()=>button.classList.remove('over');
  button.ondrop=e=>{e.preventDefault();button.classList.remove('over');place(drag,parent,before);};
  return button;
}
function renderFormation(unit,children,mine) {
  const card=node('section','');
  card.className=unit.kind==='squad'?'roster-group':'roster-formation formation-section';
  const heading=node('div','');heading.className='event-heading';
  const title=node('h3',unit.name);
  heading.append(title);
  if(editableGroups()) {
    const handle=node('button',picked===unit.id?'Cancel move':'Move');
    handle.type='button';handle.className='formation-handle';
    handle.setAttribute('aria-label','Move '+unit.name);
    handle.setAttribute('aria-pressed',String(picked===unit.id));
    handle.onclick=()=>{picked=picked===unit.id?null:unit.id;render();};
    // Drag only the heading. Descendant formations and slot controls have their own interactions.
    heading.draggable=true;
    heading.ondragstart=e=>{
      drag=unit.id;picked=null;
      content.classList.add('moving-formation');
      content.querySelectorAll('.formation-drop:disabled').forEach(button=>button.disabled=false);
      e.dataTransfer.setData('text/plain',unit.id);e.dataTransfer.effectAllowed='move';
    };
    heading.ondragend=()=>{drag=null;content.classList.remove('moving-formation');render();};
    heading.append(handle);
    card.append(dropButton('Place before '+unit.name,unit.parent,unit.id));
    if(unit.kind==='group' && !unit.slots.length && !children.has(unit.id)) {
      const remove=node('button','Remove group');remove.type='button';
      remove.onclick=()=>editGroup('remove',{source:unit.id});heading.append(remove);
    }
  }
  card.append(heading);
  const first=state.slots[unit.slots[0]];
  if(first && unit.kind==='squad') {
    if(state.canManage) heading.append(lockButton('squad',unit.slots[0],first.squadLocked,unit.name));
    else if(first.squadLocked) heading.append(node('small','Squad locked'));
    if(first.groupDescription) card.append(node('p',first.groupDescription));
  }
  if(unit.slots.length) {
    const list=node('ul','');list.className='mission-roster';
    for(const index of unit.slots) list.append(slotRow(state.slots[index],index,mine));
    card.append(list);
  }
  if(children.has(unit.id)) {
    const grid=node('div','');grid.className='roster-groups';
    for(const child of children.get(unit.id)) grid.append(renderFormation(child,children,mine));
    card.append(grid);
  }
  if(editableGroups() && unit.kind!=='squad') card.append(dropButton('Place inside '+unit.name,unit.id));
  return card;
}
function groupControls() {
  const controls=node('div','');
  controls.className='group-controls';
  const toggle=node('button',organizing?'Done organizing':'Organize groups');
  toggle.type='button';
  toggle.setAttribute('aria-pressed',String(organizing));
  toggle.onclick=()=>{ organizing=!organizing;picked=null;drag=null;render(); content.querySelector('.group-controls button').focus(); };
  controls.append(toggle);
  if(!organizing) return controls;
  const form=document.createElement('form');
  const input=document.createElement('input');
  input.placeholder='Group name';input.setAttribute('aria-label','Group name');
  input.required=true;input.maxLength=80;input.value=groupName;
  input.oninput=()=>{groupName=input.value;};
  form.append(input,node('button','Create group'));
  form.onsubmit=async e=>{
    e.preventDefault();
    if(await editGroup('create',{name:input.value})) {
      groupName=''; const field=content.querySelector('.group-controls input');
      if(field) field.value='';
    }
  };
  controls.append(form,node('small',picked?'Choose where to place the selected formation.':'Drag a heading or choose Move to place a formation.'));
  return controls;
}
function briefingLink(faction) {
  const link=node('a','Open faction briefing');
  link.className='briefing-action';
  link.href='/events/'+section.dataset.event+'/briefing?faction='+encodeURIComponent(faction);
  return link;
}
const loadoutSet = 'UI/Textures/DeployMenu/LoadoutIcons/LoadoutIcons.imageset';
const roleSymbols = {
  'Squad Leader':'Leader_Squad', 'Section Commander':'Leader_Squad', 'Section 2IC':'Leader_Team',
  'Team Leader':'Leader_Team', 'Platoon Leader':'Officer', 'Platoon Commander':'Officer',
  'Company Commander':'Officer', 'Company 2IC':'Officer', 'Medic':'Medic', 'Combat Medic':'Medic',
  'Automatic Rifleman':'Machinegunner', 'Machine Gunner':'Machinegunner', 'Machine-Gunner':'Machinegunner',
  'Light Machine Gunner':'Machinegunner', 'Machine Gunner Assistant':'Ammo_Bearer',
  'Anti-Tank Specialist':'Anti_Tank', 'Anti-Tank Specialist Assistant':'Ammo_Bearer',
  'Light AT Rifleman':'Anti_Tank', 'Radio Operator':'Radio_Operator', 'Sharpshooter':'Sharpshooter',
  'Rifleman':'Rifleman', 'Senior Rifleman':'Rifleman', 'Grenadier':'Grenadier',
  'Rifleman, SRAAW(L)':'Anti_Tank', 'Rifleman, SRAAW(M)':'Anti_Tank', 'Rifleman, SRAAW(M) Asst.':'Ammo_Bearer',
  'Crewman (Commander)':'Crew', 'Crewman (Gunner)':'Crew', 'Crewman (Driver)':'Driver'
};

function lockButton(scope,index,locked,label) {
  const button = node('button',(locked ? 'Unlock ' : 'Lock ') + scope);
  button.type = 'button';
  button.setAttribute('aria-label',button.textContent + ' · ' + label);
  button.onclick = () => change(index,'PUT','/lock','&scope='+scope+'&locked='+!locked);
  return button;
}

function slotRow(slot, index, mine) {
  const row = document.createElement('li');
  const symbol = roleSymbols[slot.name];
  const icon = actorIcon(slot) || (symbol && actorIcon({
    iconResource:loadoutSet, iconName:'EditableEntity_Character_' + symbol
  }));
  if (icon) {
    const img = document.createElement('img');
    img.src = icon.url;
    img.alt = '';
    row.append(img);
  }
  const detail = document.createElement('div');
  detail.append(node('strong',slot.name));
  if (slot.roleDescription) detail.append(node('small',slot.roleDescription));
  row.append(detail);
  const claim = state.claims[index];
  if (claim) row.append(node('span',claim.name));
  if (!state.open || slot.slotLocked || slot.squadLocked) {
    const lock = document.createElement('span');
    lock.className = 'roster-lock';
    lock.title = slot.squadLocked ? 'Squad locked' : slot.slotLocked ? 'Slot locked' : 'Reservations locked';
    lock.setAttribute('aria-label',lock.title);
    lock.setAttribute('role','img');
    row.append(lock);
  }
  if (claim?.mine || (state.open && !slot.slotLocked && !slot.squadLocked && !claim && !mine && state.mayJoin)) {
    const button = node('button',claim?.mine ? 'Release slot' : 'Join slot');
    button.type = 'button';
    button.setAttribute('aria-label',button.textContent + ' · ' + slot.name);
    button.onclick = () => change(index, claim?.mine ? 'DELETE' : 'POST');
    row.append(button);
  }
  if (managingAccess && !claim?.mine && selectedFaction===state.editBriefingFaction) {
    const granted=state.briefingGrants.includes(index);
    const button=node('button',granted?'Revoke briefing access':'Grant briefing access');
    button.type='button';
    button.dataset.accessSlot=index;
    button.setAttribute('aria-label',[button.textContent,slot.name,slot.callsign].filter(Boolean).join(' · '));
    button.onclick=async()=>{
      await change(index,'PUT','/briefing-access','&granted='+!granted);
      content.querySelector('[data-access-slot="'+index+'"]')?.focus({preventScroll:true});
    };
    detail.append(button);
  }
  if (state.canManage) row.append(lockButton('slot',index,slot.slotLocked,slot.name));
  return row;
}

function render() {
  if (!state.editBriefingFaction) managingAccess=false;
  const factions = new Map();
  state.slots.forEach(slot => {
    const key = slot.faction || slot.loadoutFaction || '';
    if (!factions.has(key)) factions.set(key, {name:slot.factionName, color:factionColor(key,{[key]:slot.factionColor})});
  });
  if (!factions.has(selectedFaction)) {
    const ownIndex=Object.keys(state.claims).find(index=>state.claims[index].mine);
    const ownSlot=state.slots[ownIndex];
    selectedFaction=ownSlot?.faction || ownSlot?.loadoutFaction || factions.keys().next().value;
  }
  const mayOrganize=state.canManage || selectedFaction===state.editBriefingFaction;
  if(!mayOrganize) organizing=false;
  const choices = document.createElement('div');
  choices.className = 'roster-factions';
  choices.setAttribute('role','group');
  choices.setAttribute('aria-label','Select faction');
  for (const [key,faction] of factions) {
    const button = node('button', faction.name);
    button.type = 'button';
    button.setAttribute('aria-pressed', String(selectedFaction === key));
    button.onclick = () => {
      if(key!==state.editBriefingFaction) managingAccess=false;
      if(key!==selectedFaction){organizing=false;groupName='';drag=null;picked=null;}
      selectedFaction = key;
      render();
      content.querySelector('.roster-factions [aria-pressed="true"]')?.focus();
    };
    if (faction.color) {
      button.style.setProperty('--faction-accent',faction.color);
      const channels = faction.color.slice(1).match(/../g).map(hex => parseInt(hex,16)/255)
        .map(c => c <= .04045 ? c/12.92 : ((c+.055)/1.055)**2.4);
      const luminance = .2126*channels[0] + .7152*channels[1] + .0722*channels[2];
      button.style.setProperty('--faction-ink', luminance > .179 ? '#000' : '#fff');
    }
    button.dataset.faction = key;
    choices.append(button);
  }
  const cards = document.createElement('div');
  cards.className = 'roster-platoons';
  const selectedColor = factions.get(selectedFaction)?.color;
  if (selectedColor) cards.style.setProperty('--faction-accent',selectedColor);
  const mine = Object.values(state.claims).some(claim => claim.mine);
  const children=new Map();
  for(const unit of tree()?.nodes || []) {
    if(!children.has(unit.parent)) children.set(unit.parent,[]);
    children.get(unit.parent).push(unit);
  }
  const roots=node('div','');roots.className='roster-groups';
  for(const unit of children.get(null) || []) roots.append(renderFormation(unit,children,mine));
  cards.append(roots);
  if(editableGroups()) cards.append(dropButton('Place last at faction level',null));
  content.classList.toggle('moving-formation',Boolean(editableGroups() && (picked || drag)));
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
  const visible=state.briefingFactions || [];
  const target=state.editBriefingFaction || (visible.includes(selectedFaction)?selectedFaction:visible[0]);
  const action=document.getElementById('briefing-action');
  action.replaceChildren();
  if(target) {
    action.append(node('strong',factions.get(target)?.name || target),briefingLink(target));
    if(state.editBriefingFaction) {
      const manage=node('button',managingAccess?'Done managing access':'Manage briefing access');
      manage.type='button';
      manage.setAttribute('aria-pressed',String(managingAccess));
      manage.onclick=()=>{
        managingAccess=!managingAccess;
        selectedFaction=state.editBriefingFaction;
        render();
        if(managingAccess) {
          section.scrollIntoView({block:'start'});
          content.querySelector('[data-access-slot]')?.focus({preventScroll:true});
        }
        else action.querySelector('button')?.focus();
      };
      action.append(manage);
    }
  }
  content.replaceChildren(header,choices,...(mayOrganize?[groupControls()]:[]),cards);
}
let loading=false,queued=false,live;
async function refresh() {
  if (loading) {queued=true;return;}
  loading=true;
  clearTimeout(refreshTimer);
  try {
    const response = await fetch(endpoint,{cache:'no-store'});
    if (response.status === 204) { if (state) location.reload(); return; }
    if (!response.ok) throw Error();
    const latest = await response.json();
    const json = JSON.stringify(latest);
    state = latest;
    if (json !== signature) { picked=null;drag=null;render(); signature=json; }
    if (message.dataset.retry) { message.textContent=''; delete message.dataset.retry; }
  } catch {
    message.textContent='Roster unavailable. Retrying…';
    message.dataset.retry='1';
  } finally {
    loading=false;
    const followup=queued;
    queued=false;
    let delay=live?.readyState===1 ? 30000 : 4000;
    if (state?.gate === 'scheduled' && !state.ended && !state.open && Date.parse(state.unlockAt)>Date.now())
      delay=Math.min(delay,Date.parse(state.unlockAt)-Date.now()+100);
    refreshTimer=setTimeout(refresh,followup?0:delay);
  }
}
async function change(slot, method, suffix='', params='', body=null) {
  if (pending) return;
  pending=true;
  clearTimeout(refreshTimer);
  const revision=state.revision;
  message.textContent='';
  try {
    const token=await fetch('/api/auth/csrf');
    if (!token.ok) throw Error('Sign in again to manage your slot.');
    const response=await fetch(endpoint+'/'+slot+suffix+'?revision='+revision+params,{
      method,headers:{'X-CSRF-TOKEN':(await token.json()).token,...(body && {'Content-Type':'application/json'})},
      body:body?JSON.stringify({...body,revision}):undefined});
    if (!response.ok) throw Error((await response.json().catch(()=>({}))).error || 'The roster change could not be saved.');
    return true;
  } catch (error) {message.textContent=error.message;return false;}
  finally {await refresh(); pending=false;}
}
if (typeof EventSource==='function') {
  live=new EventSource(endpoint+'/changes');
  live.onmessage=refresh;
}
document.addEventListener('visibilitychange',()=>{if(!document.hidden) refresh();});
refresh();
