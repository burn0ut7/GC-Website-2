import {planning} from './event-planning.mjs';
import {icon,hydrate} from './event-controls.mjs';
import {briefingColorPicker} from './briefing-color.mjs';
import {nativeMarkers, woodyMarkers, groupMarkers, markerIcon} from './playback-marker-icons.mjs';

import {woodyPaths} from './briefing-woody-paths.mjs';

const cachedPaths=new Map();
function vectorBounds(marker,icon) {
  return icon?.url.startsWith('/icons/woody/') && woodyPaths[marker.iconName];
}
function drawWoodySymbol(ctx,marker,icon,size) {
  const bounds=vectorBounds(marker,icon);
  if(!bounds) return false;
  const [x,y,width,height,outline]=bounds;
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
  hydrate(byId('briefingTools'));
  byId('eventBack').href=eventPath;
  canvas.setAttribute('aria-label','Faction briefing map. Drag to pan or draw. Scroll to zoom.');
  let data;
  try {
    const response=await fetch(api+url.search,{cache:'no-store'});
    if(!response.ok) throw Error(response.status===403?'Your slot no longer has access.':'Briefing unavailable.');
    data=await response.json();
  } catch(error) {status.textContent=error.message;return;}
  const missionMarkers=new WeakSet(data.initialMarkers);
  let drag=null;
  let dirty=false,busy=false,draft=null,hover=null,selected=null,stroke=null,modifier=null,geometry=null;
  const list=byId('placedItems'),popup=byId('mapOptions');
  byId('briefingMission').textContent=data.title;
  byId('briefingFaction').textContent=data.factionName || data.faction;
  const initialText=data.initialAvailable
    ? data.initialMarkers.length+' markers · '+data.initialShapes.length+' areas'
    : 'Mission layers unavailable';
  status.textContent=initialText+(data.canEdit?'':' · View only');
  function preview() {
    setState({markers:[...data.initialMarkers,...data.markers],
      shapes:[...data.initialShapes,...data.shapes,...(draft?[{...draft,points:hover?[...draft.points,...hover]:draft.points,
        lineColor:draft.closed?draft.fillColor:draft.lineColor,width:draft.closed?2:draft.width}]:[])],
      markersAvailable:true,drawingsAvailable:true,drawSelection,missionMarkers,vectorBounds,drawMarker:drawWoodySymbol});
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
    const target=body===null?'/api'+eventPath+suffix:api+suffix;
    const response=await fetch(target,{method:'PUT',headers:{'Content-Type':'application/json',
      'X-CSRF-TOKEN':(await token.json()).token},body:body===null?undefined:JSON.stringify({...key(),...body})});
    if(!response.ok) throw Error(response.status===403?'Your slot no longer has edit access.':
      (await response.json().catch(()=>({}))).error || 'Could not save the briefing.');
    if(body!==null)data.revision=(await response.json()).revision;
  }
  let revoked=false,watch,checking=false,rerun=false,refreshTimer;
  const plan=planning(data,{change:()=>changed(false),write,save:()=>save.onclick(),
    canAct:()=>!busy && !dirty && !draft,refresh:refreshAccess});
  function lock(value) {
    busy=value;tools.inert=value;plan.busy(value);popup.inert=value;save.disabled=value || !dirty || Boolean(draft);
  }
  function leave() {
    revoked=true;dirty=false;draft=null;
    watch?.close();clearTimeout(refreshTimer);
    plan.close();popup.replaceChildren();
    byId('briefingTools').replaceChildren();
    setState({markers:[],shapes:[],markersAvailable:false,drawingsAvailable:false});
    location.replace(eventPath);
  }
  async function refreshAccess() {
    if(revoked || document.hidden)return;
    if(checking){rerun=true;return;}
    checking=true;clearTimeout(refreshTimer);
    try{
      const response=await fetch(api+'?faction='+encodeURIComponent(data.faction)+'&accessOnly=true',{cache:'no-store'});
      if([401,403,404].includes(response.status) || response.redirected){leave();return;}
      if(!response.ok) throw Error();
      const permissions=await response.json();
      if(permissions.missionId!==data.missionId || permissions.canEdit!==data.canEdit ||
          permissions.canGrant!==data.canGrant || permissions.canAssign!==data.canAssign){
        leave();return;
      }
      data.slots=permissions.slots;data.commander=permissions.commander;
      plan.update();
      if(!busy && (permissions.revision!==data.revision || permissions.eventRevision!==data.eventRevision)){
        if(!dirty && !draft) location.reload();
        else status.textContent='Briefing changed elsewhere. Reload before saving.';
      }
    }catch{
      // A disconnected server is not evidence of a changed permission. Retry the read.
      if(!dirty)status.textContent='Reconnecting…';
    }finally{
      checking=false;
      if(!revoked){
        refreshTimer=setTimeout(refreshAccess,rerun?100:watch?.readyState===1?60000:8000);
        rerun=false;
      }
    }
  }
  if(typeof EventSource==='function') {
    watch=new EventSource('/api'+eventPath+'/roster/changes');
    watch.onmessage=refreshAccess;
  }
  refreshTimer=setTimeout(refreshAccess,30000);
  document.addEventListener('visibilitychange',refreshAccess);
  window.addEventListener('pageshow',e=>{if(e.persisted)refreshAccess();});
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
  window.addEventListener('beforeunload',e=>{if(dirty || draft){e.preventDefault();e.returnValue='';}});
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
        chosen=symbol;Object.assign(selected,symbol);displaySymbol(symbol);byId('symbolMenu').open=false;
        changed();
      };
      grid.append(button);
    }
  }
  function displaySymbol(m) {
    const image=byId('symbolPreview'),url=markerIcon(m)?.url;
    if(url) image.src=url;else image.removeAttribute('src');
    image.hidden=!url;byId('symbolName').textContent=m.iconName || 'Mission marker';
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
    if(busy || draft || revoked) return false;
    const issue=plan.error();
    if(issue){status.textContent=issue;return false;}
    if(selected && (!byId('markerSize').reportValidity() || !byId('markerRotation').reportValidity())) return;
    if(stroke && (!byId('geometrySize').reportValidity() || !byId('markerRotation').reportValidity() ||
      (!stroke.closed && !byId('strokeWidth').reportValidity()))) return;
    lock(true);
    try {
      await write('',{markers:data.markers,shapes:data.shapes,pages:data.pages});
      dirty=false;save.disabled=true;byId('saveOrders').disabled=true;status.textContent='Briefing saved';return true;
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
    save.disabled=field('saveOrders').disabled=!dirty || Boolean(draft);
  }
  function closePanel() {
    drag=null;
    selected=null;stroke=null;draft=null;hover=null;modifier=null;
    popup.hidden=true;field('symbolMenu').open=false;field('colorPicker').open=false;hint.textContent='';draftControls();preview();
  }
  function panel(title,marker) {
    field('popupTitle').textContent=title;popup.hidden=false;
    field('markerOptions').hidden=!marker;field('strokeOptions').hidden=marker;
    field('deleteSelection').hidden=!selected && !stroke;
    icon(field('deleteSelection'),'trash',stroke?(stroke.closed?'Delete shape':'Delete line'):'Delete marker');
    field('touchDrawing').hidden=true;
    field('drawingActions').hidden=!draft;
    field('rotationOptions').hidden=Boolean(draft);
    field('geometrySizeField').hidden=!stroke;
  }
  function showMarker(m) {
    panel('Edit marker',true);displaySymbol(m);
    field('markerLabel').value=m.label || '';sizeReadout(m.size);
    field('worldSize').checked=m.worldScale;angleReadout(m.rotation);preview();readTint(m.color);draftControls();
  }
  function markerProperty(key,value) {
    const m=selected;
    if(!m) return;
    m[key]=value;
    changed(key==='label');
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
    selected={...chosen,position:locationAt(e),label:'',rotation:0,size:48,minSize:0,worldScale:false,color:tint()};
    data.markers.push(selected);
    showMarker(selected);changed();revealMarker?.(selected,popup);
    if(e.pointerType==='touch') {
      field('touchDrawing').hidden=false;
      const convertToStroke=area=>{
        const position=selected.position;
        deleteSelection();
        startStroke(position,area);
      };
      field('touchLine').onclick=()=>convertToStroke(false);
      field('touchShape').onclick=()=>convertToStroke(true);
    }
  }
  function deleteSelection() {
    const item=selected || stroke;
    if(!item || busy) return;
    const items=stroke?data.shapes:data.markers;
    const index=items.indexOf(item);
    if(index<0) return;
    items.splice(index,1);
    closePanel();changed();
  }
  field('deleteSelection').onclick=deleteSelection;
  field('closeOptions').onclick=closePanel;
  window.addEventListener('keyup',e=>{if(modifier && e.key===modifier) finish();});
  window.addEventListener('blur',()=>{if(modifier) closePanel();});
  document.addEventListener('keydown',e=>{
    if(e.target.closest?.('dialog'))return;
    if(e.key==='Escape' && activeTool){setTool(null);return;}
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
    return {x,y,rx:Math.max(10,w/2+4),ry:Math.max(10,h/2+4),angle,w,h};
  }
  function drawSelection(ctx) {
    if(!selected) return;
    const {x,y,rx,ry,angle}=handles(selected);
    ctx.save();ctx.translate(x,y);ctx.rotate(angle);
    ctx.strokeStyle='#e5efcc';ctx.fillStyle='#28361f';ctx.lineWidth=1.5;
    ctx.strokeRect(-rx,-ry,2*rx,2*ry);
    ctx.beginPath();ctx.moveTo(0,-ry);ctx.lineTo(0,-ry-22);ctx.stroke();
    ctx.beginPath();ctx.arc(0,-ry-22,5,0,Math.PI*2);ctx.fill();ctx.stroke();
    for(const sx of [-1,0,1]) for(const sy of [-1,0,1]) {
      if(!sx && !sy) continue;
      ctx.fillRect(sx*rx-3,sy*ry-3,6,6);ctx.strokeRect(sx*rx-3,sy*ry-3,6,6);
    }
    ctx.restore();
  }
  function handleAt(x,y) {
    if(!selected) return null;
    const h=handles(selected),dx=x-h.x,dy=y-h.y;
    const cos=Math.cos(h.angle),sin=Math.sin(h.angle);
    const u=dx*cos+dy*sin,v=dy*cos-dx*sin;
    if(Math.hypot(u,v+h.ry+22)<=8)
      return {kind:'rotate',x:h.x,y:h.y,angle:Math.atan2(dy,dx),rotation:selected.rotation,cursor:'grab'};
    if(Math.abs(u)>h.rx+5 || Math.abs(v)>h.ry+5) return null;
    const sx=Math.abs(Math.abs(u)-h.rx)<=5?Math.sign(u):0;
    const sy=Math.abs(Math.abs(v)-h.ry)<=5?Math.sign(v):0;
    if(!sx && !sy) return null;
    const ax=sx*h.w/2,ay=sy*h.h/2;
    const vx=ax*cos-ay*sin,vy=ax*sin+ay*cos;
    const axis=(Math.round(Math.atan2(vy,vx)/(Math.PI/4))+8)%4;
    return {kind:'resize',x,y,vx,vy,size:selected.size,cursor:['ew-resize','nwse-resize','ns-resize','nesw-resize'][axis]};
  }
  function applyTransform(e) {
    const dx=e.offsetX-transform.x,dy=e.offsetY-transform.y;
    if(transform.kind==='rotate') rotate(transform.rotation+(Math.atan2(dy,dx)-transform.angle)*180/Math.PI);
    else {
      const {vx,vy,size}=transform;
      resizeMarker(size*(1+(dx*vx+dy*vy)/Math.max(0.0001,vx*vx+vy*vy)));
    }
  }
  function markerHit(x,y,markers=data.markers) {
    for(let i=markers.length-1;i>=0;i--) {
      const m=markers[i];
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
  let capture=null,transform=null,drewWithPointer=false;
  function addVertex(e) {
    const [x,z]=point(e);
    if(x!==draft.points.at(-2)||z!==draft.points.at(-1)) draft.points.push(x,z);
    hover=null;draftControls();preview();if(draft.points.length>=8192) finish();
  }
  function moveItem(e) {
    if(!drag.moved && Math.hypot(e.clientX-drag.x,e.clientY-drag.y)<5) return;
    drag.moved=true;
    const [x,,z]=locationAt(e),dx=x-drag.at[0],dz=z-drag.at[2];
    if(selected) markerProperty('position',[drag.origin[0]+dx,drag.origin[1],drag.origin[2]+dz]);
    else if(stroke) styleStroke('points',drag.origin.map((value,i)=>value+(i%2===0?dx:dz)));
  }
  const buttons=Array.from(tools.querySelectorAll('[data-tool]'));
  let activeTool=null;
  function setTool(tool) {
    closePanel();activeTool=tool;
    for(const button of buttons)button.setAttribute('aria-pressed',String(button.dataset.tool===activeTool));
    hint.textContent=tool?'Select a position on the map.':'';
  }
  for(const button of buttons)button.onclick=()=>setTool(activeTool===button.dataset.tool?null:button.dataset.tool);
  function mapClick(e) {
    if(busy) return true;
    if(e.button===2) {startMarker(e);canvas.focus({preventScroll:true});return true;}
    if(e.button!==0) return false;
    if(activeTool) {
      const tool=activeTool;setTool(null);
      if(tool==='marker')startMarker(e);
      else startStroke(locationAt(e),tool==='area');
    } else if(draft) addVertex(e);
    else if(!popup.hidden) closePanel();
    else if(e.pointerType==='touch' && !markerHit(e.offsetX,e.offsetY,data.initialMarkers)) startMarker(e);
    else return false;
    canvas.focus({preventScroll:true});
    return true;
  }
  canvas.addEventListener('pointerdown',e=>{
    if(busy || activeTool || e.isPrimary===false || e.button!==0) return;
    const key=e.ctrlKey?'Control':e.shiftKey?'Shift':null;
    transform=!key && handleAt(e.offsetX,e.offsetY);
    drewWithPointer=false;
    if(transform) canvas.style.cursor=transform.kind==='resize'?transform.cursor:'grabbing';
    else if(key) {
      if(!draft || draft.closed!==(key==='Control')) startStroke(locationAt(e),key==='Control',key);
      else addVertex(e);
    } else {
      if(draft) {hover=null;preview();return;}
      const marker=markerHit(e.offsetX,e.offsetY);
      const shape=!marker && shapeHit(e.offsetX,e.offsetY);
      if(!marker && !shape) return;
      closePanel();
      if(marker) {selected=marker;showMarker(marker);}
      else {stroke=shape;showStroke(shape);}
      drag={at:locationAt(e),x:e.clientX,y:e.clientY,origin:marker?marker.position:shape.points,moved:false};
      canvas.style.cursor='grabbing';
    }
    e.stopImmediatePropagation();e.preventDefault();capture=e.pointerId;canvas.setPointerCapture(capture);canvas.focus({preventScroll:true});
  },true);
  canvas.addEventListener('pointermove',e=>{
    if(drag && capture===e.pointerId) moveItem(e);
    else if(transform && capture===e.pointerId) applyTransform(e);
    else if(capture===null) canvas.style.cursor=handleAt(e.offsetX,e.offsetY)?.cursor || '';
    if(draft && (capture===e.pointerId || !e.buttons)) {
      hover=point(e);
      const p=screen([draft.points.at(-2),0,draft.points.at(-1)]);
      if(capture===e.pointerId && e.buttons===1 && Math.hypot(e.offsetX-p[0],e.offsetY-p[1])>=8) {drewWithPointer=true;addVertex(e);}
      else preview();
    }
    if(capture===e.pointerId)e.stopImmediatePropagation();
  },true);
  for(const type of ['pointerup','pointercancel']) canvas.addEventListener(type,e=>{
    if(capture!==null && capture!==e.pointerId) return;
    if(type==='pointerup' && capture===e.pointerId && draft && drewWithPointer) addVertex(e);
    if(drag && capture===e.pointerId) {
      if(type==='pointerup') moveItem(e);
      if(drag.moved && stroke) geometry=measureStroke(stroke.points);
      if(!drag.moved && type==='pointerup' && selected) revealMarker?.(selected,popup);
      drag=null;
    }
    if(type==='pointerup' && transform && capture===e.pointerId) applyTransform(e);
    transform=null;canvas.style.cursor='';
    if(capture===e.pointerId){capture=null;e.stopImmediatePropagation();}
  },true);
  canvas.addEventListener('contextmenu',e=>{
    e.preventDefault();
    // Right-click and touch placement are already handled by pointer events.
    if(e.button!==2 && e.pointerType!=='touch' && !busy && !draft && !e.ctrlKey) startMarker(e);
  });
  refreshItems();
  return mapClick;
}
