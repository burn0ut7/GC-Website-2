import {action,icon as glyph} from './event-controls.mjs';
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
let selectedFaction;
const drafts=new Map();
let editing=null,saving=false,organizing=false;
let drag=null;
function editableGroups() {
  return organizing && !saving && (state.canManage || state.editBriefingFaction===selectedFaction);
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
    case 'descriptor': nodes[index].descriptor=op.name;break;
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
function descriptor(unit) {
  return unit.descriptor ?? state.slots[unit.slots[0]]?.groupDescription ?? '';
}
function finishName() {
  if(!editing) return true;
  const name=editing.value.trim();
  const unit=tree().nodes.find(n=>n.id===editing.id);
  if(!unit){editing=null;return true;}
  if(editing.field==='descriptor') {
    if(name!==descriptor(unit)) stage({action:'descriptor',source:unit.id,name});
  } else if(!name || (unit.kind==='group' && tree().nodes.some(n=>n.id!==unit.id && n.kind==='group' && n.name.toLowerCase()===name.toLowerCase()))) {
    message.textContent=name?'This faction already has a group with that name.':'Enter a group name.';
    content.querySelector('.formation-name')?.focus();return false;
  } else if(name!==unit.name) stage({action:'rename',source:unit.id,name});
  editing=null;
  if(!drafts.get(selectedFaction)?.operations.length) drafts.delete(selectedFaction);
  return true;
}
function editName(unit,field='name') {
  if(!finishName()) return;
  currentDraft();
  editing={id:unit.id,field,value:field==='descriptor'?descriptor(unit):unit.name};
  render();
  const input=content.querySelector('.formation-name');
  input?.focus();input?.select();
}
window.addEventListener('beforeunload',e=>{
  if(drafts.size || editing) {e.preventDefault();e.returnValue='';}
});
let indicator=null;
function indicate(element,edge) {
  if(indicator && indicator!==element) delete indicator.dataset.drop;
  indicator=element;
  if(element) element.dataset.drop=edge;
}
function endDrag() {
  indicate(null);
  drag=null;
  content.classList.remove('moving-formation');
  content.querySelector('.drag-source')?.classList.remove('drag-source');
}
function canDrop(id,parent,before) {
  if(!id || id===before) return false;
  for(let current=parent;current;current=tree().nodes.find(n=>n.id===current)?.parent) {
    if(current===id) return false;
  }
  return true;
}
function place(id,parent,before) {
  if(!editableGroups() || !canDrop(id,parent,before)) return;
  endDrag();
  if(!finishName()) return;
  const siblings=tree().nodes.filter(n=>n.parent===parent);
  const index=siblings.findIndex(n=>n.id===id);
  if(index>=0 && (siblings[index+1]?.id ?? null)===before) return;
  stage({action:'move',source:id,parent,before});
  render();
}
// The edge cue is painted over the existing card so dragging never changes its hit box.
function destination(card,unit,e) {
  const box=card.getBoundingClientRect();
  const y=e.clientY-box.top;
  const band=Math.min(14,box.height/4);
  const siblings=tree().nodes.filter(n=>n.parent===unit.parent);
  const after=siblings[siblings.findIndex(n=>n.id===unit.id)+1]?.id ?? null;
  if(unit.kind==='squad') {
    const grid=card.parentElement;
    const columns=getComputedStyle(grid).gridTemplateColumns.trim().split(/\s+/);
    const horizontal=columns.length>1;
    const first=horizontal ? e.clientX-box.left < box.width/2 : y < box.height/2;
    return {parent:unit.parent,before:first?unit.id:after,edge:horizontal?(first?'left':'right'):(first?'top':'bottom')};
  }
  const header=card.firstElementChild.getBoundingClientRect();
  if(e.clientY>=header.top && e.clientY<=header.bottom && header.height>0) {
    const fraction=(e.clientY-header.top)/header.height;
    if(fraction<.25) return {parent:unit.parent,before:unit.id,edge:'top'};
    if(fraction>.75) return {parent:unit.parent,before:after,edge:'bottom'};
    return {parent:unit.id,before:null,edge:'inside'};
  }
  if(y<band) return {parent:unit.parent,before:unit.id,edge:'top'};
  if(box.height-y<band) return {parent:unit.parent,before:after,edge:'bottom'};
  return {parent:unit.id,before:null,edge:'inside'};
}
function dropSurface(element,getDestination) {
  function target(e) {
    if(!drag) return null;
    e.stopPropagation();
    const dest=getDestination(e);
    if(!canDrop(drag,dest.parent,dest.before)) {indicate(null);return null;}
    e.preventDefault();return dest;
  }
  element.ondragover=e=>{
    const dest=target(e);
    if(dest){e.dataTransfer.dropEffect='move';indicate(element,dest.edge);}
  };
  element.ondragleave=e=>{if(indicator===element && !element.contains(e.relatedTarget)) indicate(null);};
  element.ondrop=e=>{
    const dest=target(e);
    if(dest) place(drag,dest.parent,dest.before);
    endDrag();
  };
}
// The Move action offers a keyboard and touch alternative in an overlay.
function choosePosition(unit,trigger) {
  const dialog=node('dialog','');dialog.className='formation-placement';
  dialog.setAttribute('aria-label','Position '+unit.name);
  dialog.append(node('strong',unit.name));
  const select=node('select','');select.setAttribute('aria-label','Destination');
  const options=[];
  function option(label,parent,before=null) {
    if(canDrop(unit.id,parent,before)) {
      select.add(new Option(label,String(options.length)));
      options.push({parent,before});
    }
  }
  for(const n of tree().nodes) {
    option('Before '+n.name,n.parent,n.id);
    if(n.kind!=='squad') option('Inside '+n.name,n.id);
  }
  option('End of faction',null);
  const apply=action('save','Place here'),cancel=action('close','Cancel');
  const faction=selectedFaction,version=tree().version;
  apply.onclick=()=>{
    const dest=options[select.selectedIndex];
    dialog.close();
    if(dest && selectedFaction===faction && tree().version===version && tree().nodes.some(n=>n.id===unit.id))
      place(unit.id,dest.parent,dest.before);
  };
  cancel.onclick=()=>dialog.close();
  dialog.onclose=()=>{dialog.remove();if(trigger.isConnected) trigger.focus();};
  dialog.append(select,apply,cancel);document.body.append(dialog);dialog.showModal();select.focus();
}
function renderFormation(unit,children,mine) {
  const card=node('section','');
  card.className=unit.kind==='squad'?'roster-group':'roster-formation formation-section';
  const heading=node('div','');heading.className='event-heading';
  const title=node('h3',unit.name);
  heading.append(title);
  if(editableGroups()) {
    card.dataset.unit=unit.id;
    const actions=document.createElement('details');
    actions.className='formation-actions';
    actions.name='formation-actions';
    const trigger=node('summary','…');
    trigger.setAttribute('aria-label','Actions for '+unit.name);
    trigger.title='Actions for '+unit.name;
    const items=node('div','');
    actions.append(trigger,items);
    actions.onkeydown=e=>{if(e.key==='Escape'){actions.open=false;trigger.focus();}};
    actions.onfocusout=e=>{if(!actions.contains(e.relatedTarget)) actions.open=false;};
    const move=action('move','Move '+unit.name);
    move.type='button';
    move.onclick=()=>{actions.open=false;choosePosition(unit,trigger);};
    heading.draggable=true;
    heading.onpointerdown=e=>{heading.draggable=!e.target.closest('input,form,details,button');};
    heading.ondragstart=e=>{
      if(!heading.draggable){e.preventDefault();return;}
      drag=unit.id;
      e.dataTransfer.setData('text/plain',unit.id);e.dataTransfer.effectAllowed='move';
      e.dataTransfer.setDragImage(heading,Math.min(24,heading.offsetWidth/2),heading.offsetHeight/2);
      content.classList.add('moving-formation');card.classList.add('drag-source');
    };
    heading.ondragend=()=>{endDrag();if(JSON.stringify(state)!==signature){render();signature=JSON.stringify(state);}};
    dropSurface(card,e=>destination(card,unit,e));
    if(editing?.id===unit.id) {
      const form=document.createElement('form');
      const input=document.createElement('input');
      const isDescriptor=editing.field==='descriptor';
      input.className='formation-name';input.value=editing.value;input.maxLength=isDescriptor?160:80;input.required=!isDescriptor;
      input.setAttribute('aria-label',isDescriptor?'Squad descriptor':unit.kind==='squad'?'Squad callsign':'Formation name');
      input.oninput=()=>{editing.value=input.value;};
      input.onkeydown=e=>{if(e.key==='Escape'){editing=null;if(!drafts.get(selectedFaction)?.operations.length) drafts.delete(selectedFaction);render();}};
      form.onsubmit=e=>{e.preventDefault();if(finishName()) render();};
      form.append(input,glyph(node('button','Done'),'save'));
      if(isDescriptor) {
        form.className='descriptor-editor';
        heading.append(form);
      } else title.replaceWith(form);
      heading.draggable=false;
    } else {
      const rename=action('edit',unit.kind==='squad'?'Edit callsign':'Rename');rename.type='button';
      rename.onclick=()=>editName(unit);items.append(rename);
      if(unit.kind==='squad') {
        const edit=action('text','Edit descriptor');edit.type='button';
        edit.onclick=()=>editName(unit,'descriptor');items.append(edit);
      }
    }
    if(unit.kind!=='squad' && !unit.slots.length && !children.has(unit.id)) {
      const remove=action('trash','Delete group');remove.type='button';
      remove.onclick=()=>{
        if(editing?.id===unit.id) editing=null;
        if(finishName()){stage({action:'remove',source:unit.id});render();}
      };
      items.append(remove);
    }
    items.append(move);
    if(unit.kind==='squad' && state.canManage && unit.slots.length)
      items.append(lockButton('squad',unit.slots[0],state.slots[unit.slots[0]].squadLocked,unit.name));
    if(editing?.id!==unit.id) heading.append(actions);
  }
  card.append(heading);
  const first=state.slots[unit.slots[0]];
  if(first && unit.kind==='squad') {
    if(first.squadLocked) heading.append(node('small','Squad locked'));
    const description=descriptor(unit);
    if(description && !(editing?.id===unit.id && editing.field==='descriptor')) card.append(node('p',description));
  }
  if(unit.slots.length) {
    const total=node('small',unit.slots.filter(i=>state.claims[i]).length+' / '+unit.slots.length);
    total.className='squad-count';
    heading.append(total);
    const list=node('ul','');list.className='mission-roster';
    for(const index of unit.slots) list.append(slotRow(state.slots[index],index,mine));
    card.append(list);
  }
  if(children.has(unit.id)) {
    const grid=node('div','');grid.className='roster-groups';
    for(const child of children.get(unit.id)) grid.append(renderFormation(child,children,mine));
    card.append(grid);
  }
  return card;
}
function groupControls() {
  const controls=node('div','');
  controls.className='group-controls';
  const create=action('add','Create group');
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
  controls.append(create,node('small',''));
  const draft=drafts.get(selectedFaction);
  const stale=draft && (draft.tree.version!==state.formations[selectedFaction].version || draft.revision!==state.revision);
  const save=action('save',saving?'Saving…':'Save changes');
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

  if(draft || editing) {
    const discard=action('undo','Discard changes');discard.type='button';discard.disabled=saving;
    discard.onclick=()=>{drafts.delete(selectedFaction);editing=null;endDrag();render();};
    controls.lastElementChild.remove();
    controls.append(node('small',stale?'Someone changed the roster. Discard this draft to load the current version.':'Unsaved group changes'),discard,save);
  }
  return controls;
}
function briefingLink(faction,name) {
  const link=node('a',name+' briefing');
  link.className='briefing-action';
  link.href='/events/'+section.dataset.event+'/briefing?faction='+encodeURIComponent(faction);
  return glyph(link,'map','Open '+name+' briefing');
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
  'Crewman':'Crew', 'Naval Infantry Crewman':'Crew',
  'Crewman (Commander)':'Leader_Team', 'Crewman (Gunner)':'Sharpshooter', 'Crewman (Driver)':'Driver'
};

function lockButton(scope,index,locked,label) {
  const button = node('button',(locked ? 'Unlock ' : 'Lock ') + scope);
  button.type = 'button';
  button.setAttribute('aria-label',button.textContent + ' · ' + label);
  button.onclick = () => change(index,'PUT','/lock','&scope='+scope+'&locked='+!locked);
  return glyph(button,locked?'unlock':'lock');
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
  if (claim) {
    const member=node('small',claim.name);
    member.className='reservation-name';
    detail.append(member);
    if(claim.mine)row.classList.add('my-slot');
    if(claim.linked===false) {
      const hint=node(claim.mine?'a':'small',claim.mine?'Link Steam for auto-slot':'Steam unlinked');
      if(claim.mine) hint.href='/account.html';
      hint.className='unlinked';detail.append(hint);
    }
  }
  if (!state.open || slot.slotLocked || slot.squadLocked) {
    const lock = document.createElement('span');
    lock.className = 'roster-lock';
    lock.title = slot.squadLocked ? 'Squad locked' : slot.slotLocked ? 'Slot locked' : 'Reservations locked';
    lock.setAttribute('aria-label',lock.title);
    lock.setAttribute('role','img');
    identity.append(lock);
  }
  if (!organizing && !state.ended && (claim?.mine || (state.open && !slot.slotLocked && !slot.squadLocked && !claim && state.mayJoin))) {
    const verb=claim?.mine?'Release':mine?'Switch to':'Join';
    const button=action(claim?.mine?'leave':mine?'move':'join',verb+' '+slot.name+' · '+(slot.callsign||slot.factionName));
    button.classList.add(claim?.mine?'danger':'join-slot');
    button.onclick=async()=>{
      if(pending) return;
      if(!claim && mine && !confirm('Move your reservation to '+slot.name+'?')) return;
      const replace=!claim && mine?'&replace='+encodeURIComponent(mine.claimId):'';
      if(await change(index,claim?.mine?'DELETE':'POST','',replace))
        message.textContent=claim?.mine?'Slot released.':'Reserved · '+slot.name;
    };
    actions.append(button);
  }
  if (editableGroups() && state.canManage && claim) {
    const remove=action('leave','Remove '+claim.name+' from '+slot.name,async()=>{
      if(!pending && confirm('Release '+claim.name+'’s slot?'))
        await change(index,'DELETE','','&remove='+encodeURIComponent(claim.claimId));
    });
    remove.classList.add('danger');actions.append(remove);
  }
  if (editableGroups() && state.canManage) actions.append(lockButton('slot',index,slot.slotLocked,slot.name));
  if (actions.childElementCount) row.append(actions);
  return row;
}

function render() {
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
  if(!mayOrganize){organizing=false;drafts.delete(selectedFaction);editing=null;}
  const choices = document.createElement('div');
  choices.className = 'roster-factions';
  choices.setAttribute('role','group');
  choices.setAttribute('aria-label','Select faction');
  for (const [key,faction] of factions) {
    const indices=state.slots.flatMap((s,i)=>(s.faction||s.loadoutFaction||'')===key?[i]:[]);
    const button = node('button', faction.name);
    const count=node('small',indices.filter(i=>state.claims[i]).length+' / '+indices.length);
    button.append(count);
    button.type = 'button';
    button.setAttribute('aria-pressed', String(selectedFaction === key));
    button.onclick = () => {
      if(saving) return;
      if(key!==selectedFaction){if(!finishName()) return;endDrag();organizing=drafts.has(key);}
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
  const mine = Object.values(state.claims).find(claim => claim.mine);
  const children=new Map();
  for(const unit of tree()?.nodes || []) {
    if(!children.has(unit.parent)) children.set(unit.parent,[]);
    children.get(unit.parent).push(unit);
  }
  const roots=node('div','');roots.className='roster-groups';
  for(const unit of children.get(null) || []) roots.append(renderFormation(unit,children,mine));
  cards.append(roots);
  if(editableGroups()) dropSurface(cards,()=>({parent:null,before:null,edge:'bottom'}));
  const header = document.createElement('div');
  header.className = 'event-heading roster-heading';
  const mission = node('a',state.mission);
  mission.href = '/missions?id=' + encodeURIComponent(state.missionId)+'&event='+encodeURIComponent(section.dataset.event);
  let label = state.ended ? 'Event ended' : state.open ? 'Reservations open' : 'Reservations locked';
  if (!state.ended && !state.open && state.gate === 'scheduled')
    label = 'Opens ' + new Intl.DateTimeFormat(undefined,{dateStyle:'medium',timeStyle:'long'}).format(new Date(state.unlockAt));
  const summary=node('span',Object.keys(state.claims).length+' / '+state.slots.length+' · '+label);
  header.append(mission,summary);
  if (state.open && !state.signedIn) {
    const login=node('a','Sign in to reserve');
    login.href='/login?returnUrl='+encodeURIComponent(location.pathname);
    header.append(login);
  }
  const visible=state.briefingFactions || [];
  const target=visible.includes(selectedFaction)?selectedFaction:null;
  const toolbar=node('div','');toolbar.className='roster-toolbar';
  toolbar.append(choices);
  if(target) {
    const link=briefingLink(target,factions.get(target)?.name || target);
    toolbar.append(link);
    if(state.canManage || target===state.editBriefingFaction) {
      const access=target && node('a','');
      access.href=link.href+'#access';
      toolbar.append(glyph(access,'users','Briefing access'));
    }
  }
  if(mayOrganize) {
    const edit=node('button',organizing?'Done editing':'Edit roster');
    edit.type='button';edit.className='roster-edit';
    glyph(edit,organizing?'save':'edit');
    edit.setAttribute('aria-expanded',String(organizing));
    edit.disabled=saving || !!editing || drafts.has(selectedFaction);
    edit.onclick=()=>{
      organizing=!organizing;
      render();
      content.querySelector('.roster-edit').focus();
    };
    toolbar.append(edit);
  }
  const panels=[header,toolbar];
  if(organizing && mayOrganize) {
    const controls=groupControls();
    panels.push(controls);
  }
  content.replaceChildren(...panels,cards);
}
let loading=false,queued=false,live;
async function refresh() {
  if (loading) {queued=true;return;}
  loading=true;
  clearTimeout(refreshTimer);
  try {
    const response = await fetch(endpoint,{cache:'no-store'});
    if (response.status === 204) { if (state) location.reload(); else { live?.close();live=null; } return; }
    if (!response.ok) throw Error();
    const latest = await response.json();
    const json = JSON.stringify(latest);
    if(state && state.missionId!==latest.missionId){drafts.clear();editing=null;}
    for(const faction of drafts.keys()) if(!latest.canManage && latest.editBriefingFaction!==faction) drafts.delete(faction);
    const previousVersion=state?.formations[selectedFaction]?.version,previousRevision=state?.revision;
    state = latest;
    if (json !== signature && (!drag || !editableGroups() || previousVersion!==latest.formations[selectedFaction]?.version || previousRevision!==latest.revision)) { endDrag();render();signature=json; }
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
    if(state || message.dataset.retry) refreshTimer=setTimeout(refresh,followup?0:delay);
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
if (typeof EventSource==='function' && section.dataset.mission) {
  live=new EventSource(endpoint+'/changes');
  live.onmessage=refresh;
}
if(section.dataset.mission) {
  document.addEventListener('visibilitychange',()=>{if(!document.hidden) refresh();});
  refresh();
}
