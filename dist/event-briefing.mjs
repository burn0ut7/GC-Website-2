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
  let dirty=false,busy=false,draft=null,hover=null,anchor=null,moving=false;
  const picker=byId('briefingFaction'), symbols=byId('briefingSymbol');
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
    draftControls();
    status.textContent='Unsaved briefing changes';
    refreshItems();
    preview();
  }
  function refreshItems() {
    list.replaceChildren();
    data.markers.forEach((m,i)=>list.add(new Option(m.label||m.iconName,'m'+i)));
    data.shapes.forEach((s,i)=>list.add(new Option((s.closed?'Area ':'Line ')+(i+1),'s'+i)));
    byId('removeItem').disabled=!list.options.length;
    const previous=editPicker.selectedIndex;
    editPicker.replaceChildren(...editTargets().map(m=>new Option(m.label||m.iconName)));
    if(previous>=0 && previous<editPicker.length) editPicker.selectedIndex=previous;
    selectMarker();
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
      if(!commander.value || busy || dirty || draft || anchor) {status.textContent='Select a command slot and save any edits first.';return;}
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
  canvas.tabIndex=0;
  const popup=byId('mapOptions');
  document.body.append(popup);
  const hint=byId('toolHint');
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
    byId('moveMarker').disabled=editLabel.disabled=editRotation.disabled=!marker;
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
  byId('moveMarker').onclick=()=>{
    resetDraft();
    moving=true;
    hint.textContent='Click the new marker position. Escape cancels.';
    canvas.focus({preventScroll:true});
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
  };
  save.onclick=async()=>{
    if(busy || anchor || draft) return;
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
  function draftControls() {
    byId('undoPoint').disabled=!draft?.points.length;
    byId('finishStroke').disabled=!draft || draft.points.length<(draft.closed?6:4);
    save.disabled=!dirty || Boolean(draft || anchor);
  }
  function resetDraft() {
    draft=null;hover=null;anchor=null;moving=false;
    popup.hidden=true;hint.textContent='';
    draftControls();preview();
  }
  function finish() {
    if(byId('finishStroke').disabled || (!draft.closed && !byId('strokeWidth').reportValidity())) return;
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
  function showPopup(e,title) {
    byId('popupTitle').textContent=title;
    popup.hidden=false;
    const {width,height}=popup.getBoundingClientRect();
    const x=e.clientX+width+12<=window.innerWidth ? e.clientX+10 : e.clientX-width-10;
    popup.style.left=Math.max(4,Math.min(window.innerWidth-width-4,x))+'px';
    popup.style.top=Math.max(4,Math.min(window.innerHeight-height-4,e.clientY+10))+'px';
  }
  function begin(e,kind) {
    resetDraft();
    const marker=kind==='marker';
    byId('markerOptions').hidden=byId('colorField').hidden=byId('placeMarker').hidden=!marker;
    byId('strokeOptions').hidden=marker;
    byId('strokeWidthField').hidden=kind!=='line';
    if(marker) {
      anchor=locationAt(e);
      byId('touchDrawing').hidden=e.pointerType!=='touch';
      for(const [id,type] of [['touchLine','line'],['touchShape','area']]) byId(id).onclick=()=>begin(e,type);
    } else {
      byId('touchDrawing').hidden=true;
      draft={source:'tilw',points:point(e),closed:kind==='area',inverted:false,worldWidth:kind==='line'};
      styleDraft();
      hint.textContent='Click to add vertices. Enter finishes the drawing. Escape cancels.';
    }
    draftControls();
    showPopup(e,marker?'Place marker':kind==='line'?'Draw line':'Draw shape');
    (marker?symbols:canvas).focus({preventScroll:true});
  }
  function styleDraft() {
    if(!draft) return;
    const tint=Number(byId('strokeAlpha').value)*0x1000000+Number(byId('strokeColor').value);
    if(draft.closed) draft.width=0;
    else if(byId('strokeWidth').validity.valid) draft.width=0.5*byId('strokeWidth').valueAsNumber**2;
    draft.lineColor=draft.closed?0:tint;
    draft.fillColor=draft.closed?tint:0;
    preview();
  }
  for(const id of ['strokeWidth','strokeAlpha','strokeColor']) byId(id).oninput=styleDraft;
  byId('placeMarker').onclick=()=>{
    if(!anchor || !byId('markerSize').reportValidity() || !byId('markerRotation').reportValidity()) return;
    data.markers.push({...symbol(),position:anchor,label:byId('markerLabel').value,
      rotation:byId('markerRotation').valueAsNumber,size:byId('markerSize').valueAsNumber,minSize:0,
      worldScale:byId('worldSize').checked,color:color(255)});
    resetDraft();changed();canvas.focus({preventScroll:true});
  };
  byId('cancelGesture').onclick=()=>{resetDraft();canvas.focus({preventScroll:true});};
  document.addEventListener('keydown',e=>{
    if(e.key==='Escape' && (draft || anchor || moving)) resetDraft();
    else if(e.target===canvas && draft && e.key==='Enter') finish();
    else if(e.target===canvas && draft && e.key==='Backspace') undoPoint();
    else return;
    e.preventDefault();
  });
  // Capture authoring gestures before playback's pan/inspect handlers.
  let captured=null,touchStart=null;
  canvas.addEventListener('pointerdown',e=>{
    if(busy || e.isPrimary===false) return;
    const kind=e.button===2?'marker':e.button!==0?null:e.ctrlKey?'area':e.shiftKey?'line':null;
    if(!kind && !(e.button===0 && (draft || moving))) {
      if(anchor) resetDraft();
      if(e.pointerType==='touch') touchStart={id:e.pointerId,x:e.clientX,y:e.clientY};
      return;
    }
    e.stopImmediatePropagation();e.preventDefault();
    captured=e.pointerId;
    canvas.setPointerCapture(e.pointerId);
    canvas.focus({preventScroll:true});
    if(kind==='marker' || (kind && (!draft || draft.closed!==(kind==='area')))) begin(e,kind);
    else if(moving){updateMarker(locationAt(e));resetDraft();}
    else if(draft){
      const [x,z]=point(e);
      if(x!==draft.points.at(-2)||z!==draft.points.at(-1)) draft.points.push(x,z);
      hover=null;draftControls();preview();
      if(draft.points.length>=256) finish();
    }
  },true);
  canvas.addEventListener('pointermove',e=>{
    if(touchStart && Math.hypot(e.clientX-touchStart.x,e.clientY-touchStart.y)>6) touchStart=null;
    if(draft){hover=point(e);preview();}
    if(captured===e.pointerId) e.stopImmediatePropagation();
  },true);
  for(const type of ['pointerup','pointercancel']) canvas.addEventListener(type,e=>{
    if(type==='pointerup' && touchStart?.id===e.pointerId && !anchor && !draft && !busy) begin(e,'marker');
    touchStart=null;
    if(captured===e.pointerId){captured=null;e.stopImmediatePropagation();}
  },true);
  canvas.addEventListener('contextmenu',e=>{
    e.preventDefault();
    // Handle keyboard context menus and touch long-press without a right-button down.
    if(!busy && !e.ctrlKey && !anchor && captured===null) begin(e,'marker');
  });
  refreshItems();
}
