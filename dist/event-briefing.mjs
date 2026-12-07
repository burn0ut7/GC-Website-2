import {nativeMarkers, woodyMarkers, groupMarkers, markerIcon} from './playback-marker-icons.mjs';

const nativeSet='UI/Textures/Icons/icons_mapMarkersUI.imageset';
const woodySet='imagesets/Soviet_Tactical_Graphics.imageset';
const byId=id=>document.getElementById(id);

export async function openBriefing({canvas,world,setState,loadTerrain}) {
  const url=new URL(location.href);
  const eventPath=url.pathname.slice(0,-'/briefing'.length);
  const api='/api'+url.pathname;
  const status=byId('briefingStatus');
  const tools=byId('authorTools');
  const save=byId('saveBriefing');
  byId('eventBack').href=eventPath;
  canvas.setAttribute('aria-label','Faction briefing map. Drag to pan or draw. Scroll to zoom.');
  let data;
  try {
    const response=await fetch(api+url.search,{cache:'no-store'});
    if(!response.ok) throw Error(response.status===403?'Your slot no longer has access.':'Briefing unavailable.');
    data=await response.json();
  } catch(error) {status.textContent=error.message;return;}
  let dirty=false,busy=false,gesture=null,draft=null,hover=null;
  const picker=byId('briefingFaction'), tool=byId('briefingTool'), symbols=byId('briefingSymbol');
  const list=byId('placedItems');
  byId('briefingMission').textContent=data.title;
  for(const faction of data.factions) picker.add(new Option(faction,faction,false,faction===data.faction));
  picker.onchange=()=>{
    url.searchParams.set('faction',picker.value);
    picker.value=data.faction;
    location.assign(url);
  };
  const initialText=data.initialAvailable
    ? data.initialMarkers.length+' mission markers · '+data.initialShapes.length+' mission areas'
    : 'Mission marker metadata unavailable';
  status.textContent=initialText+(data.canEdit?'':' · View only');
  function preview() {
    setState({markers:[...data.initialMarkers,...data.markers],
      shapes:[...data.initialShapes,...data.shapes,...(draft?[{...draft,points:hover?[...draft.points,...hover]:draft.points,
        lineColor:draft.closed?draft.fillColor:draft.lineColor,width:draft.closed?2:draft.width}]:[])],
      markersAvailable:true,drawingsAvailable:true});
  }
  function changed() {
    dirty=true;
    save.disabled=false;
    status.textContent='Unsaved briefing changes';
    refreshItems();
    preview();
  }
  function refreshItems() {
    list.replaceChildren();
    data.markers.forEach((m,i)=>list.add(new Option(m.label||m.iconName,'m'+i)));
    data.shapes.forEach((s,i)=>list.add(new Option((s.closed?'Area ':'Line ')+(i+1),'s'+i)));
    byId('removeItem').disabled=!list.options.length;
  }
  function key() {return {missionId:data.missionId,eventRevision:data.eventRevision,revision:data.revision,faction:data.faction};}
  async function write(suffix,body) {
    const token=await fetch('/api/auth/csrf',{cache:'no-store'});
    if(!token.ok) throw Error('Sign in again to save.');
    const response=await fetch(api+suffix,{method:'PUT',headers:{'Content-Type':'application/json',
      'X-CSRF-TOKEN':(await token.json()).token},body:JSON.stringify({...key(),...body})});
    if(!response.ok) throw Error(response.status===403?'Your slot no longer has edit access.':
      (await response.json().catch(()=>({}))).error || 'Could not save the briefing.');
    data.revision=(await response.json()).revision;
  }
  function lock(value) {
    busy=value; tools.inert=value; byId('commandTools').inert=value; picker.disabled=value;
  }
  if(data.canAssign) {
    const commander=byId('commandSlot');
    commander.add(new Option('Select a slot',''));
    for(const slot of data.slots) commander.add(new Option(slotTitle(slot),slot.index,false,slot.index===data.commander));
    byId('commandTools').hidden=false;
    byId('setCommander').onclick=async()=>{
      if(!commander.value || busy || dirty || draft) {status.textContent='Select a command slot and save any edits first.';return;}
      lock(true);
      try {await write('/commander',{slot:Number(commander.value)});location.reload();}
      catch(error) {status.textContent=error.message;lock(false);}
    };
  }
  function slotTitle(slot) {return [slot.callsign,slot.name,'#'+(slot.index+1)].filter(Boolean).join(' · ');}
  const annotations=byId('annotations');
  if(annotations) annotations.checked=true;
  preview();
  void loadTerrain({metadata:{world:data.world},terrain:data.terrain});
  if(!data.canEdit) return;
  tools.hidden=false;
  window.addEventListener('beforeunload',e=>{if(dirty || draft){e.preventDefault();e.returnValue='';}});
  for(const [title,resource,names] of [['Reforger',nativeSet,nativeMarkers],["Woody’s USSR tactical graphics",woodySet,woodyMarkers],
    ...Object.entries(groupMarkers).map(([side,names])=>[side+' group symbols','UI/Textures/GroupManagement/FlagIcons/GroupFlags'+side+'.imageset',names])]) {
    const group=document.createElement('optgroup');
    group.label=title;
    for(const name of names) {
      const option=new Option(name.replaceAll('-',' ').replaceAll('_',' '),name);
      option.dataset.resource=resource;
      group.append(option);
    }
    symbols.append(group);
  }
  symbols.value='objective-marker';
  function symbol() {return {iconResource:symbols.selectedOptions[0].dataset.resource,iconName:symbols.value};}
  symbols.onchange=()=>{byId('symbolPreview').src=markerIcon(symbol()).url;};
  symbols.onchange();
  const editPicker=byId('editMarker'),editLabel=byId('editLabel'),editRotation=byId('editRotation');
  function editTargets() {return [...data.initialMarkers,...data.markers];}
  function selectMarker() {
    const marker=editTargets()[editPicker.selectedIndex];
    editLabel.disabled=editRotation.disabled=!marker;
    editLabel.value=marker?.label ?? '';
    editRotation.value=marker?.rotation ?? 0;
  }
  function updateMarker(position) {
    const marker=editTargets()[editPicker.selectedIndex];
    if(!marker || !editRotation.reportValidity() || !Number.isFinite(editRotation.valueAsNumber)) return;
    marker.label=editLabel.value;marker.rotation=editRotation.valueAsNumber;
    if(position) marker.position=position;
    if(marker.sourceKey) {
      const edit={key:marker.sourceKey,label:marker.label,rotation:marker.rotation,position:marker.position};
      data.markerEdits=(data.markerEdits||[]).filter(item=>item.key!==edit.key).concat(edit);
    }
    editPicker.selectedOptions[0].textContent=marker.label || marker.iconName;
    changed();
  }
  editPicker.onchange=selectMarker;
  editLabel.oninput=editRotation.oninput=()=>updateMarker();
  tool.onchange=()=>{
    const placing=tool.value==='marker',drawing=['line','area'].includes(tool.value);
    const editing=tool.value==='edit';
    byId('existingMarker').hidden=!editing;
    if(editing) {
      editPicker.replaceChildren(...editTargets().map(m=>new Option(m.label||m.iconName)));
      selectMarker();
    }
    byId('markerOptions').hidden=!placing;
    byId('strokeOptions').hidden=!drawing;
    byId('colorField').hidden=!placing;
    byId('strokeWidthField').hidden=tool.value!=='line';
    resetDraft();
    byId('toolHint').textContent=editing?'Choose a marker to edit its label or rotation. Click the map to move it.':placing?'Click the map to place a marker.':drawing?'Click each vertex. Press Enter to finish or Escape to cancel.':'';
    canvas.style.cursor=tool.value==='pan'?'grab':'crosshair';
  };
  for(const slot of data.slots.filter(s=>s.index!==data.commander)) {
    const label=document.createElement('label'),check=document.createElement('input');
    check.type='checkbox';check.checked=data.grants.includes(slot.index);
    check.onchange=()=>{data.grants=data.grants.filter(i=>i!==slot.index);if(check.checked)data.grants.push(slot.index);changed();};
    label.append(check,slotTitle(slot));byId('grantSlots').append(label);
  }
  byId('removeItem').onclick=()=>{
    if(!list.value) return;
    (list.value[0]==='m'?data.markers:data.shapes).splice(Number(list.value.slice(1)),1);
    changed();
    if(tool.value==='edit') tool.onchange();
  };
  save.onclick=async()=>{
    if(busy || gesture!==null || draft) return;
    lock(true);
    try {
      await write('',{markers:data.markers,shapes:data.shapes,grants:data.grants,markerEdits:data.markerEdits||[]});
      dirty=false;save.disabled=true;status.textContent='Briefing saved';
    } catch(error) {status.textContent=error.message;}
    finally {lock(false);}
  };
  function locationAt(e) {return world(e.offsetX,e.offsetY).map(v=>Math.round(v*100)/100);}
  function point(e) {const [x,,z]=locationAt(e);return [x,z];}
  function color(alpha) {return alpha*0x1000000+parseInt(byId('briefingColor').value.slice(1),16);}
  function capture(name,callback) {
    canvas.addEventListener(name,e=>{
      if(tool.value==='pan') return;
      e.stopImmediatePropagation();
      if(!busy && e.isPrimary) callback(e);
    },true);
  }
  function draftControls() {
    byId('undoPoint').disabled=!draft?.points.length;
    byId('finishStroke').disabled=!draft || draft.points.length<(draft.closed?6:4);
    save.disabled=!dirty || Boolean(draft);
  }
  function resetDraft() {
    draft=null;hover=null;gesture=null;
    draftControls();preview();
  }
  function finish() {
    if(byId('finishStroke').disabled) return;
    data.shapes.push(draft);
    resetDraft();changed();
  }
  function undoPoint() {
    if(!draft) return;
    draft.points.splice(-2);
    if(!draft.points.length) resetDraft();
    else {draftControls();preview();}
  }
  byId('finishStroke').onclick=finish;
  byId('undoPoint').onclick=undoPoint;
  canvas.addEventListener('keydown',e=>{
    if(!draft) return;
    if(e.key==='Escape') resetDraft();
    else if(e.key==='Enter') finish();
    else if(e.key==='Backspace') undoPoint();
    else return;
    e.preventDefault();
  });
  capture('pointerdown',e=>{
    if(e.button!==0 || [...tools.querySelectorAll('input[type="number"]')].some(el=>!el.closest('[hidden]') && !el.reportValidity())) return;
    canvas.focus({preventScroll:true});
    canvas.setPointerCapture(e.pointerId);
    gesture=e.pointerId;
  });
  capture('pointermove',e=>{if(draft){hover=point(e);preview();}});
  capture('pointerup',e=>{
    if(gesture!==e.pointerId) return;
    gesture=null;
    if(tool.value==='edit'){updateMarker(locationAt(e));return;}
    if(tool.value==='marker'){
      data.markers.push({...symbol(),position:locationAt(e),label:byId('markerLabel').value,
        rotation:byId('markerRotation').valueAsNumber,size:byId('markerSize').valueAsNumber,minSize:0,
        worldScale:byId('worldSize').checked,color:color(255)});
      changed();return;
    }
    const closed=tool.value==='area';
    const tint=Number(byId('strokeAlpha').value)*0x1000000+Number(byId('strokeColor').value);
    draft??={source:'tilw',points:[],closed,inverted:false,worldWidth:!closed,
      width:closed?0:0.5*byId('strokeWidth').valueAsNumber**2,lineColor:closed?0:tint,fillColor:closed?tint:0};
    const [x,z]=point(e);
    if(x!==draft.points.at(-2)||z!==draft.points.at(-1)) draft.points.push(x,z);
    hover=null;draftControls();preview();
    if(draft.points.length>=256) finish();
  });
  capture('pointercancel',()=>{gesture=null;});
  tool.value='marker';
  tool.onchange();
  refreshItems();
}
