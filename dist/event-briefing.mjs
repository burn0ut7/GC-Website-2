import {briefingColorPicker} from './briefing-color.mjs';
import {nativeMarkers, woodyMarkers, groupMarkers, markerIcon} from './playback-marker-icons.mjs';

import {woodyPaths} from './briefing-woody-paths.mjs';

const cachedPaths=new Map();
function drawWoodySymbol(ctx,marker,icon,size) {
  if(!icon?.url.startsWith('/icons/woody/') || !Object.hasOwn(woodyPaths,marker.iconName)) return false;
  const [x,y,width,height,outline]=woodyPaths[marker.iconName];
  let path=cachedPaths.get(marker.iconName);
  if(!path) {path=new Path2D(outline);cachedPaths.set(marker.iconName,path);}
  // Use the visible artwork as the footprint; the source atlas tiles have uneven padding.
  const scale=size/Math.max(width,height);
  if(scale>0) {
    ctx.scale(scale,scale);
    ctx.translate(-x-(width-1)/2,-y-(height-1)/2);
    ctx.fill(path,'evenodd');
  }
  return true;
}

const nativeSet='UI/Textures/Icons/icons_mapMarkersUI.imageset';
const woodySet='imagesets/Soviet_Tactical_Graphics.imageset';
const byId=id=>document.getElementById(id);

export async function openBriefing({canvas,world,screen,markerBounds,mapScale,revealMarker,setState,loadTerrain}) {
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
  let dirty=false,busy=false,draft=null,hover=null,anchor=null,selected=null,stroke=null,modifier=null,geometry=null;
  const list=byId('placedItems'),popup=byId('mapOptions');
  byId('briefingMission').textContent=data.title;
  byId('briefingFaction').textContent=data.factionName || data.faction;
  const initialText=data.initialAvailable
    ? data.initialMarkers.length+' mission markers · '+data.initialShapes.length+' mission areas'
    : 'Mission marker metadata unavailable';
  status.textContent=initialText+(data.canEdit?'':' · View only');
  function preview() {
    setState({markers:[...data.initialMarkers,...data.markers,...(anchor?[anchor]:[])],
      shapes:[...data.initialShapes,...data.shapes,...(draft?[{...draft,points:hover?[...draft.points,...hover]:draft.points,
        lineColor:draft.closed?draft.fillColor:draft.lineColor,width:draft.closed?2:draft.width}]:[])],
      markersAvailable:true,drawingsAvailable:true,drawSelection,drawMarker:drawWoodySymbol});
  }
  function changed(updateList=true) {
    dirty=true;
    draftControls();
    status.textContent='Unsaved briefing changes';
    if(updateList) refreshItems();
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
    busy=value; tools.inert=value; byId('commandTools').inert=value; popup.inert=value;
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
  for(const id of ['mapMarkers','mapShapes']) if(byId(id)) byId(id).checked=true;
  preview();
  void loadTerrain({metadata:{world:data.world},terrain:data.terrain});
  if(!data.canEdit) return;
  tools.hidden=false;
  canvas.tabIndex=0;
  canvas.parentElement.append(popup);
  const hint=byId('toolHint');
  window.addEventListener('beforeunload',e=>{if(dirty || draft || anchor){e.preventDefault();e.returnValue='';}});
  const gallery=byId('symbolGallery');
  let chosen={iconResource:nativeSet,iconName:'objective-marker'};
  for(const [title,resource,names] of [['Reforger',nativeSet,nativeMarkers],["Woody’s USSR tactical graphics",woodySet,woodyMarkers],
    ...Object.entries(groupMarkers).map(([side,names])=>[side+' group symbols','UI/Textures/GroupManagement/FlagIcons/GroupFlags'+side+'.imageset',names])]) {
    const heading=document.createElement('strong');heading.textContent=title;gallery.append(heading);
    const grid=document.createElement('div');grid.className='symbol-grid';gallery.append(grid);
    for(const name of names) {
      const symbol={iconResource:resource,iconName:name};
      const button=document.createElement('button');button.type='button';button.title=name;button.setAttribute('aria-label',title+' · '+name);
      const image=document.createElement('img');image.src=markerIcon(symbol).url;image.loading='lazy';image.alt='';
      button.append(image);button.onclick=()=>{
        chosen=symbol;Object.assign(selected||anchor,symbol);displaySymbol(symbol);byId('symbolMenu').open=false;
        if(selected) markerChanged(symbol);else preview();
      };
      grid.append(button);
    }
  }
  function displaySymbol(m) {
    const image=byId('symbolPreview'),url=markerIcon(m)?.url;
    if(url) image.src=url;else image.removeAttribute('src');
    image.hidden=!url;byId('symbolName').textContent=m.iconName || 'Mission marker';
  }
  function markerChanged(fields) {
    if(selected.sourceKey) {
      selected.textColor=selected.color;selected.alignText=false;
      const edits=data.markerEdits ||= [];
      let edit=edits.find(e=>e.key===selected.sourceKey);
      if(!edit){edit={key:selected.sourceKey};edits.push(edit);}
      Object.assign(edit,{label:selected.label??'',rotation:selected.rotation,position:selected.position},fields);
    }
    changed("label" in fields || "iconName" in fields);
  }
  list.onchange=()=>{
    const item=list.value;if(!item || busy) return;
    closePanel();
    if(item[0]==='m'){selected=data.markers[Number(item.slice(1))];showMarker(selected);revealMarker?.(selected,popup);}
    else {stroke=data.shapes[Number(item.slice(1))];showStroke(stroke);}
    list.value=item;
  };
  byId('removeItem').onclick=()=>{
    if(!list.value) return;
    closePanel();
    (list.value[0]==='m'?data.markers:data.shapes).splice(Number(list.value.slice(1)),1);
    changed();
  };
  save.onclick=async()=>{
    if(busy || anchor || draft) return;
    if(selected && (!byId('markerSize').reportValidity() || !byId('markerRotation').reportValidity())) return;
    if(stroke && (!byId('geometrySize').reportValidity() || !byId('markerRotation').reportValidity() ||
      (!stroke.closed && !byId('strokeWidth').reportValidity()))) return;
    lock(true);
    try {
      await write('',{markers:data.markers,shapes:data.shapes,markerEdits:data.markerEdits||[]});
      dirty=false;save.disabled=true;status.textContent='Briefing saved';
    } catch(error) {status.textContent=error.message;}
    finally {lock(false);}
  };
  function locationAt(e) {return world(e.offsetX,e.offsetY).map(v=>Math.round(v*100)/100);}
  function point(e) {const [x,,z]=locationAt(e);return [x,z];}
  const field=byId;
  let alphaByte=255;
  const colors=briefingColorPicker(field('colorPicker'),recolor);
  function tint() {
    return alphaByte*0x1000000+colors.getRgb();
  }
  function readTint(color) {
    const packed=color>>>0;
    colors.setRgb(packed&0xffffff);
    alphaByte=packed>>>24;
    field('alpha').value=Math.round((packed>>>24)*100/255);
    field('alphaValue').textContent=field('alpha').value+'%';
  }
  function draftControls() {
    field('undoPoint').disabled=!draft?.points.length;
    field('finishStroke').disabled=!draft || draft.points.length<(draft.closed?6:4);
    save.disabled=!dirty || Boolean(draft || anchor);
  }
  function closePanel() {
    selected=null;stroke=null;draft=null;anchor=null;hover=null;modifier=null;
    popup.hidden=true;field('symbolMenu').open=false;field('colorPicker').open=false;hint.textContent='';draftControls();preview();
  }
  function panel(title,marker) {
    field('popupTitle').textContent=title;popup.hidden=false;
    field('markerOptions').hidden=!marker;field('strokeOptions').hidden=marker;
    field('deleteSelection').hidden=!selected && !stroke;
    field('deleteSelection').textContent=stroke?(stroke.closed?'Delete shape':'Delete line'):'Delete marker';
    field('placeMarker').hidden=!anchor;field('touchDrawing').hidden=true;
    field('drawingActions').hidden=!draft;
    field('rotationOptions').hidden=Boolean(draft);
    field('geometrySizeField').hidden=!stroke;
  }
  function showMarker(m) {
    panel(anchor?'Place marker':'Edit marker',true);displaySymbol(m);
    field('markerLabel').value=m.label || '';sizeReadout(m.size);
    field('worldSize').checked=m.worldScale;angleReadout(m.rotation);preview();readTint(m.color);draftControls();
  }
  function markerProperty(key,value) {
    const m=selected || anchor;
    if(!m) return;
    m[key]=value;
    if(selected) markerChanged({[key]:value});else preview();
  }
  field('markerLabel').oninput=e=>markerProperty('label',e.target.value);
  function sizeReadout(size,updateSlider=true) {
    if(updateSlider) field('markerSize').value=Math.round(Math.log2(size)*1000)/1000;
    field('sizeValue').textContent=Number(size.toFixed(1));
    field('markerSize').setAttribute('aria-valuetext',String(size));
  }
  function resizeMarker(size,updateSlider=true) {
    size=Math.max(1,Math.min(2048,Math.round(size*10)/10));
    sizeReadout(size,updateSlider);markerProperty('size',size);
  }
  field('markerSize').oninput=e=>resizeMarker(2**e.target.valueAsNumber,false);
  field('worldSize').onchange=e=>markerProperty('worldScale',e.target.checked);
  function angleReadout(angle) {
    angle=Math.round(angle*10)/10%360;
    if(angle>180) angle-=360;
    if(angle< -180) angle+=360;
    field('markerRotation').value=angle;
    field('angleValue').textContent=Number(angle.toFixed(1))+'°';
  }
  function rotate(angle) {
    angleReadout(angle);
    if(stroke) transformStroke();else markerProperty('rotation',Number(field('markerRotation').value));
  }
  field('markerRotation').oninput=e=>rotate(e.target.valueAsNumber);
  // TilW stores world-space vertices. Bake edits into those same vertices for the game.
  function measureStroke(points) {
    const count=points.length/2;
    let x=0,z=0;
    for(let i=0;i<points.length;i+=2){x+=points[i]/count;z+=points[i+1]/count;}
    let radius=0,heading=0,foundDirection=false;
    for(let i=0;i<points.length;i+=2){
      radius=Math.max(radius,Math.hypot(points[i]-x,points[i+1]-z));
      const dx=points[i]-points[0],dz=points[i+1]-points[1];
      if(!foundDirection && (dx || dz)){heading=Math.atan2(dx,dz)*180/Math.PI;foundDirection=true;}
    }
    return {points:[...points],x,z,span:Math.max(.01,radius*2),heading};
  }
  function transformStroke() {
    const span=field('geometrySize'),angle=field('markerRotation');
    if(!stroke || !span.validity.valid || !angle.validity.valid)return;
    const scale=span.valueAsNumber/geometry.span,delta=(angle.valueAsNumber-geometry.heading)*Math.PI/180;
    const cos=Math.cos(delta),sin=Math.sin(delta),points=[];
    for(let i=0;i<geometry.points.length;i+=2){
      const dx=(geometry.points[i]-geometry.x)*scale,dz=(geometry.points[i+1]-geometry.z)*scale;
      points.push(geometry.x+dx*cos+dz*sin,geometry.z-dx*sin+dz*cos);
    }
    field('spanValue').textContent=Number(span.valueAsNumber.toFixed(1));
    styleStroke('points',points);
  }
  field('geometrySize').oninput=transformStroke;
  function showStroke(item) {
    panel(item.closed?'Area properties':'Line properties',false);
    field('strokeWidthField').hidden=field('strokeScaleField').hidden=item.closed;
    field('widthValue').textContent=item.width;field('strokeWidth').value=item.width;field('strokeWorld').checked=item.worldWidth;
    if(stroke) {
      geometry=measureStroke(item.points);
      field('geometrySize').max=Math.min(2000000,geometry.span*4);
      field('geometrySize').value=geometry.span;
      field('spanValue').textContent=Number(geometry.span.toFixed(1));
      angleReadout(geometry.heading);
    }
    readTint(item.closed?item.fillColor:item.lineColor);draftControls();
  }
  function styleStroke(key,value) {
    const item=draft||stroke;if(!item)return;
    item[key]=value;
    if(draft) preview();else changed(false);
  }
  field('strokeWidth').oninput=e=>{field('widthValue').textContent=e.target.value;styleStroke('width',e.target.valueAsNumber);};
  field('strokeWorld').onchange=e=>styleStroke('worldWidth',e.target.checked);
  function recolor() {
    field('alphaValue').textContent=field('alpha').value+'%';
    if(draft || stroke) styleStroke((draft||stroke).closed?'fillColor':'lineColor',tint());
    else markerProperty('color',tint());
  }
  field('alpha').oninput=e=>{alphaByte=Math.round(e.target.valueAsNumber*255/100);recolor();};
  function startStroke(p,area,key=null) {
    closePanel();modifier=key;
    draft={source:'tilw',points:[p[0],p[2]],closed:area,inverted:false,worldWidth:!area,width:area?0:4.5,
      lineColor:area?0:tint(),fillColor:area?tint():0};
    showStroke(draft);preview();
  }
  function finish() {
    if(!draft) return;
    if(field('finishStroke').disabled){closePanel();return;}
    stroke=draft;draft=null;hover=null;modifier=null;data.shapes.push(stroke);
    showStroke(stroke);changed();
  }
  field('finishStroke').onclick=finish;
  field('undoPoint').onclick=()=>{
    if(!draft) return;
    draft.points.splice(-2);if(!draft.points.length) closePanel();else {draftControls();preview();}
  };
  function startMarker(e) {
    closePanel();
    anchor={...chosen,position:locationAt(e),label:'',rotation:0,size:48,minSize:0,worldScale:false,color:tint()};
    showMarker(anchor);preview();revealMarker?.(anchor,popup);
    if(e.pointerType==='touch') {
      field('touchDrawing').hidden=false;
      field('touchLine').onclick=()=>startStroke(anchor.position,false);
      field('touchShape').onclick=()=>startStroke(anchor.position,true);
    }
  }
  function deleteSelection() {
    const item=selected || stroke;
    if(!item || busy) return;
    const items=stroke?data.shapes:selected.sourceKey?data.initialMarkers:data.markers;
    const index=items.indexOf(item);
    if(index<0) return;
    if(selected?.sourceKey) markerChanged({deleted:true});
    items.splice(index,1);
    closePanel();changed();
  }
  field('deleteSelection').onclick=deleteSelection;
  field('placeMarker').onclick=()=>{
    if(!anchor || !field('markerSize').reportValidity() || !field('markerRotation').reportValidity()) return;
    selected=anchor;anchor=null;data.markers.push(selected);showMarker(selected);changed();
  };
  field('closeOptions').onclick=closePanel;
  window.addEventListener('keyup',e=>{if(modifier && e.key===modifier) finish();});
  window.addEventListener('blur',()=>{if(modifier) closePanel();});
  document.addEventListener('keydown',e=>{
    if(e.key==='Escape' && !popup.hidden) closePanel();
    else if(e.key==='Delete' && (selected || stroke) && !busy && !e.repeat && !e.isComposing &&
      (e.target===canvas || e.target===list || e.target===document.body || e.target===field('deleteSelection'))) deleteSelection();
    else if(e.target===canvas && draft && e.key==='Enter') finish();
    else if(e.target===canvas && draft && e.key==='Backspace') field('undoPoint').click();
    else return;
    e.preventDefault();
  });
  // Handles are projected from the same bounds that draw the marker, including world scaling.
  function handles(marker) {
    const {x,y,w,h}=markerBounds(marker),angle=marker.rotation*Math.PI/180;
    const right=Math.max(12,w/2)+4,top=-Math.max(12,h/2)-4;
    const project=(dx,dy)=>[x+dx*Math.cos(angle)-dy*Math.sin(angle),y+dx*Math.sin(angle)+dy*Math.cos(angle)];
    return {x,y,right,top,angle,resize:project(right,-top),rotate:project(0,top-22)};
  }
  function drawSelection(ctx) {
    const marker=selected || anchor;
    if(!marker) return;
    const h=handles(marker);
    ctx.save();ctx.translate(h.x,h.y);ctx.rotate(h.angle);
    ctx.strokeStyle='#e5efcc';ctx.fillStyle='#28361f';ctx.lineWidth=1.5;
    ctx.strokeRect(-h.right,h.top,h.right*2,-h.top*2);
    ctx.beginPath();ctx.moveTo(0,h.top);ctx.lineTo(0,h.top-22);ctx.stroke();
    ctx.beginPath();ctx.arc(0,h.top-22,6,0,Math.PI*2);ctx.fill();ctx.stroke();
    ctx.fillRect(h.right-5,-h.top-5,10,10);ctx.strokeRect(h.right-5,-h.top-5,10,10);
    ctx.restore();
  }
  function handleAt(x,y) {
    const marker=selected || anchor;
    if(!marker) return null;
    const h=handles(marker);
    for(const kind of ['resize','rotate']) {
      const [hx,hy]=h[kind];
      if(Math.hypot(x-hx,y-hy)<=10) return {kind,x:h.x,y:h.y,size:marker.size,rotation:marker.rotation,
        radius:Math.hypot(x-h.x,y-h.y),angle:Math.atan2(y-h.y,x-h.x)};
    }
    return null;
  }
  function markerHit(x,y) {
    for(const m of [...data.initialMarkers,...data.markers].reverse()) {
      const b=markerBounds(m),dx=x-b.x,dy=y-b.y,a=m.rotation*Math.PI/180;
      if(Math.abs(dx*Math.cos(a)+dy*Math.sin(a))<=Math.max(7,b.w/2) &&
        Math.abs(dy*Math.cos(a)-dx*Math.sin(a))<=Math.max(7,b.h/2)) return m;
    }
  }
  function shapeHit(x,y) {
    for(const shape of [...data.shapes].reverse()) {
      let inside=false,previous;
      const pts=shape.points;
      if(shape.closed) previous=screen([pts.at(-2),0,pts.at(-1)]);
      for(let i=0;i<pts.length;i+=2) {
        const next=screen([pts[i],0,pts[i+1]]);
        if(previous) {
          const [ax,ay]=previous,[bx,by]=next,dx=bx-ax,dy=by-ay;
          const t=Math.max(0,Math.min(1,((x-ax)*dx+(y-ay)*dy)/(dx*dx+dy*dy||1)));
          if(Math.hypot(x-ax-t*dx,y-ay-t*dy)<=Math.max(5,shape.width*(shape.worldWidth?mapScale():1)/2)) return shape;
          if((ay>y)!==(by>y) && x<ax+(y-ay)*dx/dy) inside=!inside;
        }
        previous=next;
      }
      if(shape.closed && inside) return shape;
    }
  }
  let capture=null,touch=null,grab=null,transform=null,drewWithPointer=false;
  function addVertex(e) {
    const [x,z]=point(e);
    if(x!==draft.points.at(-2)||z!==draft.points.at(-1)) draft.points.push(x,z);
    hover=null;draftControls();preview();if(draft.points.length>=8192) finish();
  }
  canvas.addEventListener('pointerdown',e=>{
    if(busy || e.isPrimary===false || ![0,2].includes(e.button)) return;
    const key=e.button===0 && (e.ctrlKey?'Control':e.shiftKey?'Shift':null);
    const hit=!key && !draft && e.button===0 && markerHit(e.offsetX,e.offsetY);
    const shape=!key && !hit && !draft && e.button===0 && shapeHit(e.offsetX,e.offsetY);
    drewWithPointer=false;
    transform=!key && e.button===0 && handleAt(e.offsetX,e.offsetY);
    if(transform) canvas.style.cursor=transform.kind==='resize'?'nwse-resize':'grabbing';
    else if(e.button===2) startMarker(e);
    else if(key && (!draft || draft.closed!==(key==='Control'))) startStroke(locationAt(e),key==='Control',key);
    else if(draft) addVertex(e);
    else if(hit || shape) {
      closePanel();
      if(hit) {selected=hit;showMarker(hit);}
      else {stroke=shape;showStroke(stroke);}
      grab={at:locationAt(e),origin:hit?[...hit.position]:[...shape.points],x:e.clientX,y:e.clientY,moving:false};
    } else {
      if(!popup.hidden) closePanel();
      if(e.pointerType==='touch') touch={x:e.clientX,y:e.clientY,id:e.pointerId};
      return;
    }
    e.stopImmediatePropagation();e.preventDefault();capture=e.pointerId;canvas.setPointerCapture(capture);canvas.focus({preventScroll:true});
  },true);
  canvas.addEventListener('pointermove',e=>{
    if(transform && capture===e.pointerId) {
      const dx=e.offsetX-transform.x,dy=e.offsetY-transform.y;
      if(transform.kind==='resize') resizeMarker(transform.size*Math.hypot(dx,dy)/transform.radius);
      else rotate(transform.rotation+(Math.atan2(dy,dx)-transform.angle)*180/Math.PI);
    } else if(capture===null) {
      const target=handleAt(e.offsetX,e.offsetY);
      canvas.style.cursor=target?(target.kind==='resize'?'nwse-resize':'grab'):'';
    }
    if(touch && Math.hypot(e.clientX-touch.x,e.clientY-touch.y)>6) touch=null;
    if(grab && capture===e.pointerId && (grab.moving || Math.hypot(e.clientX-grab.x,e.clientY-grab.y)>3)) {
      const p=locationAt(e),dx=p[0]-grab.at[0],dz=p[2]-grab.at[2];
      grab.moving=true;canvas.style.cursor='grabbing';
      if(stroke) styleStroke('points',grab.origin.map((v,i)=>v+(i%2===0?dx:dz)));
      else if(selected) markerProperty('position',[grab.origin[0]+dx,grab.origin[1],grab.origin[2]+dz]);
    }
    if(draft) {
      hover=point(e);
      const p=screen([draft.points.at(-2),0,draft.points.at(-1)]);
      if(capture===e.pointerId && e.buttons===1 && Math.hypot(e.offsetX-p[0],e.offsetY-p[1])>=8) {drewWithPointer=true;addVertex(e);}
      else preview();
    }
    if(capture===e.pointerId)e.stopImmediatePropagation();
  },true);
  for(const type of ['pointerup','pointercancel']) canvas.addEventListener(type,e=>{
    if(capture!==null && capture!==e.pointerId) return;
    if(grab?.moving && stroke) geometry=measureStroke(stroke.points);
    if(type==='pointerup' && capture===e.pointerId && draft && drewWithPointer) addVertex(e);
    if(type==='pointerup' && touch?.id===e.pointerId && !busy && !anchor) startMarker(e);
    if(type==='pointerup' && grab && selected) revealMarker?.(selected,popup);
    touch=null;grab=null;transform=null;canvas.style.cursor='';
    if(capture===e.pointerId){capture=null;e.stopImmediatePropagation();}
  },true);
  canvas.addEventListener('contextmenu',e=>{e.preventDefault();if(!busy && !e.ctrlKey && !anchor && !draft) startMarker(e);});
  refreshItems();
}
