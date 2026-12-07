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
let selectedFaction, managingAccess=false;
const drafts=new Map();
let editing=null,saving=false;
let drag=null;
function editableGroups() {
  return !saving && (state.canManage || state.editBriefingFaction===selectedFaction);
}
function tree() { return drafts.get(selectedFaction)?.tree || state.formations[selectedFaction]; }
function currentDraft() {
  let draft=drafts.get(selectedFaction);
  if(!draft) {
    draft={tree:structuredClone(state.formations[selectedFaction]),operations:[],revision:state.revision};
    drafts.set(selectedFaction,draft);
  }
  return draft;
}
function stage(op) {
  const draft=currentDraft();
  const nodes=draft.tree.nodes;
  const index=nodes.findIndex(n=>n.id===op.source);
  switch(op.action) {
    case 'create': nodes.push({id:op.source,name:op.name,kind:'group',parent:null,slots:[]});break;
    case 'rename': nodes[index].name=op.name;break;
    case 'remove': nodes.splice(index,1);break;
    case 'move': {
      const [unit]=nodes.splice(index,1);
      unit.parent=op.parent;
      nodes.splice(op.before?nodes.findIndex(n=>n.id===op.before):nodes.length,0,unit);
      break;
    }
  }
  draft.operations.push(op);
}
function finishName() {
  if(!editing) return true;
  const name=editing.value.trim();
  const unit=tree().nodes.find(n=>n.id===editing.id);
  if(!unit){editing=null;return true;}
  if(!name || (unit.kind==='group' && tree().nodes.some(n=>n.id!==unit.id && n.kind==='group' && n.name.toLowerCase()===name.toLowerCase()))) {
    message.textContent=name?'This faction already has a group with that name.':'Enter a group name.';
    content.querySelector('.formation-name')?.focus();return false;
  }
  if(name!==unit.name) stage({action:'rename',source:unit.id,name});
  editing=null;
  if(!drafts.get(selectedFaction)?.operations.length) drafts.delete(selectedFaction);
  return true;
}
function editName(unit) {
  if(!finishName()) return;
  currentDraft();
  editing={id:unit.id,value:unit.name};
  render();
  const input=content.querySelector('.formation-name');
  input?.focus();input?.select();
}
window.addEventListener('beforeunload',e=>{
  if(drafts.size || editing) {e.preventDefault();e.returnValue='';}
});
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
  if(!finishName()) return;
  stage({action:'move',source:id,parent,before});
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
    if(editing?.id===unit.id) {
      const form=document.createElement('form');
      const input=document.createElement('input');
      input.className='formation-name';input.value=editing.value;input.maxLength=80;input.required=true;
      input.setAttribute('aria-label','Formation name');
      input.oninput=()=>{editing.value=input.value;};
      input.onkeydown=e=>{if(e.key==='Escape'){editing=null;if(!drafts.get(selectedFaction)?.operations.length) drafts.delete(selectedFaction);render();}};
      form.onsubmit=e=>{e.preventDefault();if(finishName()) render();};
      form.append(input,node('button','Done'));
      title.replaceWith(form);heading.draggable=false;
    } else {
      const rename=node('button','Edit name');rename.type='button';
      rename.onclick=()=>editName(unit);heading.append(rename);
    }
    if(unit.kind!=='squad' && !unit.slots.length && !children.has(unit.id)) {
      const remove=node('button','Delete group');remove.type='button';
      remove.onclick=()=>{
        if(editing?.id===unit.id) editing=null;
        if(finishName()){stage({action:'remove',source:unit.id});render();}
      };
      heading.append(remove);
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
  const create=node('button','Create group');
  create.type='button';create.disabled=saving;
  create.onclick=()=>{
    if(!finishName()) return;
    const used=new Set(tree().nodes.map(n=>n.name.toLowerCase()));
    let name='New group';
    for(let i=2;used.has(name.toLowerCase());i++) name='New group '+i;
    const id=crypto.randomUUID();
    stage({action:'create',source:id,name});
    editName(tree().nodes.find(n=>n.id===id));
  };
  controls.append(create);
  const draft=drafts.get(selectedFaction);
  const stale=draft && (draft.tree.version!==state.formations[selectedFaction].version || draft.revision!==state.revision);
  const save=node('button',saving?'Saving…':'Save changes');
  save.type='button';save.disabled=saving || stale || (!draft && !editing);
  save.onclick=async()=>{
    if(pending || saving || !finishName()) return;
    const faction=selectedFaction;
    const current=drafts.get(faction);
    if(!current?.operations.length){drafts.delete(faction);render();return;}
    saving=true;render();
    try {
      if(await change('groups','POST','','',{action:'save',faction,version:current.tree.version,operations:current.operations})) {
        drafts.delete(faction);message.textContent='Roster groups saved.';
      }
    } finally {saving=false;render();}
  };
  controls.append(save);
  if(draft || editing) {
    const discard=node('button','Discard changes');discard.type='button';discard.disabled=saving;
    discard.onclick=()=>{drafts.delete(selectedFaction);editing=null;picked=null;drag=null;render();};
    controls.append(discard,node('small',stale?'Someone changed the roster. Discard this draft to load the current version.':'Unsaved changes'));
  }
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
  const identity = node('div','');
  identity.className = 'slot-identity';
  const actions = node('div','');
  actions.className = 'slot-actions';
  const symbol = roleSymbols[slot.name];
  const icon = actorIcon(slot) || (symbol && actorIcon({
    iconResource:loadoutSet, iconName:'EditableEntity_Character_' + symbol
  }));
  if (icon) {
    const img = document.createElement('img');
    img.src = icon.url;
    img.alt = '';
    identity.append(img);
  }
  const detail = document.createElement('div');
  detail.append(node('strong',slot.name));
  if (slot.roleDescription) detail.append(node('small',slot.roleDescription));
  identity.append(detail);
  row.append(identity);
  const claim = state.claims[index];
  if (claim) detail.append(node('small',claim.name));
  if (!state.open || slot.slotLocked || slot.squadLocked) {
    const lock = document.createElement('span');
    lock.className = 'roster-lock';
    lock.title = slot.squadLocked ? 'Squad locked' : slot.slotLocked ? 'Slot locked' : 'Reservations locked';
    lock.setAttribute('aria-label',lock.title);
    lock.setAttribute('role','img');
    identity.append(lock);
  }
  if (claim?.mine || (state.open && !slot.slotLocked && !slot.squadLocked && !claim && !mine && state.mayJoin)) {
    const button = node('button',claim?.mine ? 'Release slot' : 'Join slot');
    button.type = 'button';
    button.setAttribute('aria-label',button.textContent + ' · ' + slot.name);
    button.onclick = () => change(index, claim?.mine ? 'DELETE' : 'POST');
    actions.append(button);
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
    actions.append(button);
  }
  if (state.canManage) actions.append(lockButton('slot',index,slot.slotLocked,slot.name));
  if (actions.childElementCount) row.append(actions);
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
  if(!mayOrganize){drafts.delete(selectedFaction);editing=null;}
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
      if(key!==selectedFaction){if(!finishName()) return;drag=null;picked=null;}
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
        if(!finishName()) return;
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
    if(state && state.missionId!==latest.missionId){drafts.clear();editing=null;}
    for(const faction of drafts.keys()) if(!latest.canManage && latest.editBriefingFaction!==faction) drafts.delete(faction);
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
