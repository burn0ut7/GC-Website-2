import {historyDay,historyMatches,inventoryLabel,lastPlayedDate,newMission,updatedMission} from './mission-history.mjs?v=5';
import {createMissionBrowser, missionPage} from './mission-browser.mjs?v=12';
import {searchableFilter} from './mission-filter.mjs?v=6';
import {missionTypes,orderedMissionTags} from './mission-types.mjs?v=manual-1';
let isMissionSpecificMod,mapName,missionFactions,missionFactionName,missionLabels;
const $=id=>document.getElementById(id);

const node=(tag,text)=>{const e=document.createElement(tag);if(text!=null)e.textContent=text;return e;};

const link=(text,url)=>{const a=node('a',text);a.href=url;return a;};

async function get(url,cache='no-store'){const r=await fetch(url,{cache});if(!r.ok)throw Object.assign(Error(r.status===401?'Sign in to view play history.':r.status===403?'Play history and playback require Discord Member access.':`Could not load data (${r.status}).`),{status:r.status});return r.json();}

let sessionNext=null,missionId=new URLSearchParams(location.search).get('id');

const filters=$('filters');
const initialFilters=new URLSearchParams(location.search);
for(const key of ['history','server']){
  const field=filters.elements.namedItem(key), value=initialFilters.get(key);
  if(value && Array.from(field.options).some(o=>o.value===value))field.value=value;
}
function syncHistoryFilters(){
  const url=new URL(location.href);
  for(const key of ['history','server']){
    const value=filters.elements.namedItem(key).value;
    if(value)url.searchParams.set(key,value);
    else url.searchParams.delete(key);
  }
  window.history.replaceState(window.history.state,'',url.href);
}
let installation=new Map(),packInfo=null,checkingPack=false,packTag=null;
function historyHelp(history,server){
  const hints=[];
  if(history==='new')hints.push('Unplayed missions first seen on GitHub by this site in the last 30 days.');
  if(history==='updated')hints.push('Existing GC missions edited in the last 30 days, including changes to mission layers.');
  if(history==='first')hints.push('Installed GC missions with all listed add-ons and no sign of play on either site.');
  if(history==='none')hints.push('No play, session or matching server chart entry was found. Older records may be incomplete.');
  if(history==='review')hints.push('A session was recorded or the title appeared on the old server chart. Neither confirmed a play.');
  if(history==='absent')hints.push('No match in the old catalog.');
  if(server==='addons')hints.push('All required mods are installed on the GC server.');
  if(server==='missing-mods')hints.push('At least one required mod is missing from the server. Select a mod to narrow the results.');
  if(server==='present')hints.push('All required mods are included in the GC Workshop pack.');
  if(server==='absent')hints.push('Requires at least one mod outside the GC Workshop pack.');
  if(server==='new')hints.push('Uses a mod first installed on the GC server in the last 30 days. The initial scan is excluded.');
  if(server || history==='first'){
    if(!packInfo)hints.push('Checking the installed pack…');
    else if(!packInfo.available || packInfo.stale)hints.push('Current server inventory unavailable. Installation filters will resume after a complete scan.');
    else {
      hints.push('Server mods checked '+new Date(packInfo.checkedAt).toLocaleString()+'.');
      if((server==='addons' || history==='first') && Array.from(installation.values()).some(p=>p.installed && p.missingAddons==null))
        hints.push('Missions with unverified dependencies are excluded.');
    }
  }
  $('historyHint').textContent=hints.join(' ');
  $('historyHint').hidden=hints.length===0;
}
async function refreshInstallations(){
  if(checkingPack)return;
  checkingPack=true;
  try{
    const response=await fetch('/api/catalog/installations',{cache:'no-cache',headers:packTag?{'If-None-Match':packTag}:undefined});
    if(response.status===304)return;
    if(!response.ok)throw Error();
    const tag=response.headers.get('ETag');
    if(tag && tag===packTag)return;
    packInfo=await response.json();
    packTag=tag;
  }
  catch{packTag=null;packInfo={available:false};}
  finally{checkingPack=false;}
  installation=new Map(packInfo.available && !packInfo.stale?packInfo.missions.map(x=>[x.id,x]):[]);
  if(!missionId){
    if(catalogData)applyCatalog(catalogData,catalogTag);
    return;
  }
  const note=$('packStatusNote'),p=installation.get(missionId);
  note.hidden=!p;
  if(!p)return;
  const info=[p.installed?'Installed in GC Missions Dev '+packInfo.version:'Not in installed pack (GC Missions Dev '+packInfo.version+'). A release or server update may be pending.'];
  if(p.addedAt)info.push('First observed '+new Date(p.addedAt).toLocaleDateString());
  if(p.returnedAt)info.push('Returned '+new Date(p.returnedAt).toLocaleDateString());
  if(p.identityChanged)info.push('Check changed scenario ID');
  if(p.missingAddons?.length)info.push('Server missing '+p.missingAddons.length+(p.missingAddons.length===1?' add-on':' add-ons')+' ('+downloadSize(p.missingSize)+') — '+p.missingAddons.join(', '));
  else if(p.missingAddons)info.push('All listed add-ons present');
  else info.push('Add-on coverage unverified');
  note.classList.toggle('warning',!p.installed || p.identityChanged || !!p.missingAddons?.length);
  note.textContent=info.join(' · ');
}
const catalogOrder=GCTables.controls($('catalogTable'),{
  keys:['name','type','map','author','players','duration','last','plays','modpack','extra'],
  searchable:false,change:()=>updateCatalog()
});
for(const [value,label] of Object.entries(missionTypes)) {
  const option=node('option',label);
  option.value=value;
  filters.elements.type.append(option);
}
const catalogFilters=new Map([['type',searchableFilter(filters.elements.type,['TRNG','TEST','BROKEN'])]]);

const newButton=$('newMissions'),updatedButton=$('updatedMissions'),playHistory=$('filter-history');
const dateHeading=$('catalogDate').querySelector('.column-sort');
let showingNew=false,showingUpdated=false;
for(const [button,value] of [[newButton,'new'],[updatedButton,'updated']])button.addEventListener('click',()=>{
  playHistory.value=playHistory.value===value?'':value;
  playHistory.dispatchEvent(new Event('change',{bubbles:true}));
});

function catalogRow(m) {
  const row=node('tr'),name=node('td');
  name.className='catalog-mission';
  name.append(link(m.displayName,'/missions?id='+m.id));
  if(!showingNew && newMission(m)){
    const badge=node('span','New');
    badge.className='catalog-new';
    badge.title='Added to the catalog '+historyDay(m.catalogSince.slice(0,10));
    name.append(badge);
  }
  if(m.description.trim()) {
    const preview=node('p',m.description);
    preview.className='catalog-description';
    name.append(preview);
  }
  const labels=orderedMissionTags(m.type,m.era,m.factions || [],m.startTime,m.tags);
  if(m.availability)labels.push(m.availability);
  if(labels.length)name.append(node('small',labels.join(' · ')));
  const availability=installation.get(m.id);
  const status=inventoryLabel(availability)+(availability?.missingAddons?.length?' \u00b7 '+downloadSize(availability.missingSize):'');
  if(status){
    const flag=node('small',status);
    flag.className='history-label';
    if(availability.identityChanged || !availability.installed || availability.missingAddons?.length)
      flag.classList.add('history-warning');
    const details=[];
    if(!availability.installed)details.push('Not found in GC Missions Dev '+packInfo.version+'. A pack release or server update may be pending.');
    if(availability.missingAddons?.length)details.push(availability.missingAddons.join(', '));
    if(details.length)flag.title=details.join(' ');
    name.append(flag);
  }
  const extra=node('td',extraLabel(m.modpackSize?.beyondCore ?? availability?.beyondCore));
  extra.title='Estimated download beyond the GC Workshop pack. Players may already have some of these mods.';
  const size=node('td');
  displayPackSize(size,m.modpackSize);
  row.append(name,...[missionTypes[m.type]||m.type||'—',m.map||'—',m.author||'—',
    playerRange(m),duration(m.averageSeconds),showingUpdated?historyDay(m.lastUpdated.slice(0,10)):showingNew?historyDay(m.catalogSince.slice(0,10)):lastPlayedDate(m),m.playCount].map(v=>node('td',v)),size,extra);
  row.cells[7].title=(m.legacyPlayCount??0)+' old website · '+(m.playCount-(m.legacyPlayCount??0))+' new website';
  return row;
}

const pager=$('catalogBottom');
let missionBrowser, matches=[], currentPage=1;

function downloadSize(size) {
  if(size?.bytes==null)return 'Size unknown';
  const gb=size.bytes/1e9;
  return (gb>0 && gb<0.01?'<0.01':gb.toLocaleString(undefined,{maximumFractionDigits:2}))+' GB';
}

function extraLabel(extra) {
  if(!extra)return '\u2014';
  if(!extra.count)return 'Core only';
  return downloadSize(extra)+' \u00b7 '+extra.count+(extra.count===1?' mod':' mods');
}

function displayPackSize(element,size) {
  if(size?.bytes == null) {
    element.textContent='—';
    element.title='Modpack size unavailable';
    return;
  }
  const gb=size.bytes/1e9;
  const amount=size.complete || size.estimated ? gb : Math.floor(gb*100)/100;
  const label=amount>0 && amount<0.01 ? '<0.01' : amount.toLocaleString(undefined,{maximumFractionDigits:2});
  element.textContent=(size.complete?'':size.estimated?'≈ ':'≥ ')+label+' GB';
  element.title=size.complete?'Workshop download size including dependencies':size.estimated?
    'Estimate from the last Workshop check':'Known download size. Some Workshop dependencies could not be verified.';
}

function renderCatalogPage() {
  const result=missionPage(matches,currentPage,Number($('catalogPageSize').value));
  currentPage=result.page;
  $('missions').replaceChildren(...result.rows.map(catalogRow));
  pager.hidden=!matches.length;
  const label=pager.querySelector('.catalog-page-status');
  const status=matches.length ? 'Page '+currentPage+' of '+result.pageCount+' · '+matches.length+
    (matches.length===1?' mission':' missions') : '';
  if(label.textContent!==status)label.textContent=status;
  pager.querySelector('[data-page-step="-1"]').disabled=currentPage===1;
  pager.querySelector('[data-page-step="1"]').disabled=currentPage===result.pageCount;
  $('catalogStatus').textContent=matches.length?'':'No missions match your search or filters.';
}

function updateCatalog(resetPage=true) {
  const data=new FormData(filters);
  const fields={name:data.get('name'),players:data.get('players'),playerMode:data.get('playerMode'),excluded:{}};
  for(const name of ['type','map','author','label','mod']) {
    fields[name]=data.getAll(name).filter(Boolean);
    fields.excluded[name]=catalogFilters.get(name)?.excludedValues() ?? [];
  }
  const changedExclusions=Array.from(catalogFilters.values()).some(filter=>filter.exclusionsChanged());
  $('clearFilters').disabled=!changedExclusions && !Array.from(data.values()).some(value=>value.trim()) &&
    !filters.elements.players.validity.badInput;
  if(!missionBrowser || !filters.checkValidity())return;
  const history=data.get('history'),server=data.get('server'),now=Date.now();
  if(showingNew!==(history==='new') || showingUpdated!==(history==='updated')){
    showingUpdated=history==='updated';
    updatedButton.setAttribute('aria-pressed',String(showingUpdated));
    showingNew=history==='new';
    newButton.setAttribute('aria-pressed',String(showingNew));
    dateHeading.firstChild.nodeValue=showingUpdated?'Last updated':showingNew?'Added':'Last played';
    catalogOrder.resetSort();
  }
  const order=(showingNew || showingUpdated) && (!catalogOrder.sort || catalogOrder.sort==='last')
    ?{sort:showingUpdated?'updated':'added',direction:catalogOrder.sort?catalogOrder.direction:'desc'}:catalogOrder;
  fields.server=server;
  matches=missionBrowser.find(fields,order);
  if(server)matches=matches.filter(m=>historyMatches(m,installation.get(m.id),'',server,now));
  const recent=matches.filter(m=>newMission(m,now));
  $('newMissionCount').textContent=String(recent.length);
  const updated=matches.filter(m=>updatedMission(m,now));
  $('updatedMissionCount').textContent=String(updated.length);
  if(showingUpdated)matches=updated;
  else if(showingNew)matches=recent;
  else if(history)matches=matches.filter(m=>historyMatches(m,installation.get(m.id),history,'',now));
  historyHelp(history,server);
  if(resetPage)currentPage=1;
  renderCatalogPage();
}

filters.addEventListener('input',event=>{
  if(!event.target.name || event.target.tagName==='SELECT')return;
  if(event.target.name==='players')catalogOrder.resetSort();
  updateCatalog();
});
filters.addEventListener('change',event=>{
  if(event.target.tagName!=='SELECT')return;
  if(event.target.name==='playerMode')catalogOrder.resetSort();
  if(['server','history'].includes(event.target.name))syncHistoryFilters();
  updateCatalog();
});
filters.addEventListener('submit',event=>{event.preventDefault();updateCatalog();});
filters.addEventListener('reset',()=>setTimeout(()=>{
  for(const filter of catalogFilters.values())filter.reset();
  syncHistoryFilters();
  updateCatalog();
},0));

$('catalogPageSize').addEventListener('change',()=>{
  currentPage=1;
  renderCatalogPage();
});
for(const button of pager.querySelectorAll('[data-page-step]')) {
  button.addEventListener('click',()=>{
    currentPage+=Number(button.dataset.pageStep);
    renderCatalogPage();
    $('missions').querySelector('a')?.focus();
  });
}

$('retryCatalog').onclick=loadCatalog;
$('moreSessions').onclick=()=>plays(true);

let catalogData=null,catalogTag=null,checkingCatalog=false,lastCatalogCheck=0;

function applyCatalog(data,tag) {
  const first=!missionBrowser;
  catalogData=data;
  const nextBrowser=createMissionBrowser(data,installation,installation.size?packInfo.modNames:[]);
  const types=filters.elements.type;
  const known=new Set(Array.from(types.options,option=>option.value));
  for(const {type} of data.missions)if(type && !known.has(type)) {
    types.append(new Option(type,type));
    known.add(type);
  }
  for(const [name,options] of Object.entries(nextBrowser.options)) {
    const select=filters.elements.namedItem(name);
    const prior=Array.from(select.options).slice(1);
    const chosen=new Set(prior.filter(option=>option.selected).map(option=>option.value));
    const values=new Map();
    for(const option of options) {
      const value=option?.trim();
      if(value)values.set(value.toLowerCase(),value);
    }
    for(const value of chosen)values.set(value.toLowerCase(),value);
    const filter=catalogFilters.get(name);
    for(const value of filter?.excludedValues() ?? [])values.set(value.toLowerCase(),value);
    const sorted=[...values.values()].sort((a,b)=>a.localeCompare(b));
    if(filter && sorted.length===prior.length && sorted.every((value,index)=>value===prior[index].value))continue;
    const choices=sorted.map(value=>new Option(value,value,false,chosen.has(value)));
    select.replaceChildren(select.options[0],...choices);
    select.disabled=false;
    if(filter)filter.close();
    else catalogFilters.set(name,searchableFilter(select));
  }
  missionBrowser=nextBrowser;
  catalogTag=tag;
  updateCatalog(first);
}

async function loadCatalog() {
  if(checkingCatalog)return;
  checkingCatalog=true;
  lastCatalogCheck=Date.now();
  const first=!missionBrowser;
  if(first) {
    $('retryCatalog').hidden=true;
    $('catalogStatus').textContent='Loading missions…';
    $('catalogTable').setAttribute('aria-busy','true');
  }
  try {
    const headers=catalogTag?{'If-None-Match':catalogTag}:undefined;
    const response=await fetch('/api/catalog/browse',{cache:'no-cache',headers});
    if(!response.ok && response.status!==304)throw Error('Could not load missions.');
    $('catalogStale').hidden=response.headers.get('X-Catalog-Stale')!=='true';
    if(response.status===304)return;
    const tag=response.headers.get('ETag');
    if(tag && tag===catalogTag)return;
    applyCatalog(await response.json(),tag);
  } catch {
    if(first) {
      $('catalogStatus').textContent='Could not load missions.';
      $('retryCatalog').hidden=false;
    } else $('catalogStale').hidden=false;
  } finally {
    checkingCatalog=false;
    if(first)$('catalogTable').removeAttribute('aria-busy');
  }
}

function checkForCatalogUpdates() {
  if(!document.hidden && Date.now()-lastCatalogCheck>=30000){void loadCatalog();void refreshInstallations();}
}

async function showCatalogIssues() {
  try {
    const data=await get('/api/catalog/status');
    const issues=data.sources.flatMap(source=>source.issues || []);
    if(data.sources.some(source=>source.error))
      $('catalogIssues').append(node('p','Showing the last successful import because a source update failed.'));
    if(!issues.length)return;
    const details=node('details');
    details.append(node('summary',issues.length+' source file'+(issues.length===1?' needs':'s need')+' attention'));
    for(const issue of issues) {
      const reason=issue.reason==='missing_scenario_identity'?'Missing .conf.meta: listed, launch unavailable'
        :issue.retained?'Last valid version retained':'Missing or invalid mission header';
      details.append(node('p',issue.path+' · '+reason));
    }
    $('catalogIssues').append(details);
  } catch {
    // The catalog can still be browsed if import status is unavailable.
  }
}

async function enableManualMissions(detail) {
  const endpoint='/api/mission-launch/manual';
  const access=await fetch(endpoint,{cache:'no-store'}).catch(()=>null);
  const entry=new URLSearchParams(location.search).get('add');
  const direct=!missionId && ['manual','mode'].includes(entry);
  if(access?.status!==204) {
    if(direct) {
      const message=$('manualAccess');
      message.hidden=false;
      if(access?.status===401)message.append(link('Sign in','/account.html'),' with a Developer, Game Master or Admin account to add a mission.');
      else message.textContent=access?.status===403?'Adding a mission requires Developer, Game Master or Admin access.':'Could not verify mission access. Refresh to try again.';
    }
    return;
  }
  const [{modeEditor},{readMissionConfig}]=await Promise.all([import('./game-modes.mjs?v=3'),import('./manual-mission.mjs?v=1')]);
  const dialog=$('manualDialog'),form=$('manualForm'),error=$('manualError');
  const add=$(missionId?'addFromDetail':'addMission');
  add.hidden=false;
  async function post(url,input){
    const {token}=await get('/api/auth/csrf');
    const response=await fetch(url,{method:'POST',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':token},body:JSON.stringify(input)});
    const result=await response.json().catch(()=>({}));
    if(!response.ok || !result.id)throw Error(result.error || 'Could not save. Check your sign-in and permissions.');
    return result.id;
  }
  const editor=modeEditor(form,get,post);
  add.onclick=()=>{editor.reset();dialog.showModal();};
  if(!missionId){
    $('addMode').hidden=false;
    $('addMode').onclick=()=>{editor.reset();editor.startMode();dialog.showModal();};
  }
  if(missionId){
    const mission=await detail.catch(()=>null);
    if(mission?.repository==='local/manual' && mission.metadata?.profile){
      const edit=node('button','Edit game mode');edit.type='button';add.after(edit);
      edit.onclick=async()=>{
        try{await editor.edit(mission);dialog.showModal();}
        catch(e){edit.textContent=e.message;}
      };
    }
  }
  $('cancelManual').onclick=()=>dialog.close();
  function clearConfig() {
    $('missionFile').value='';
    $('missionJson').value='';
    $('importError').textContent='';
  }
  dialog.onclose=()=>{
    clearConfig();
    if(direct)history.replaceState(null,'','/missions');
  };
  $('missionFile').onchange=async ()=>{
    const file=$('missionFile').files[0];
    if(!file)return;
    $('missionJson').value='';
    $('importError').textContent='';
    if(file.size>1024*1024) {
      $('importError').textContent='Choose a JSON file under 1 MB or paste just the game section.';
      return;
    }
    try {
      const text=await file.text();
      if(dialog.open && file===$('missionFile').files[0])$('missionJson').value=text;
    } catch { $('importError').textContent='Could not read the file.'; }
  };
  $('applyMission').onclick=async()=>{
    try {
      if(await editor.importConfig($('missionJson').value)){
        clearConfig();$('importMission').open=false;error.textContent='';return;
      }
      const config=readMissionConfig($('missionJson').value);
      form.elements.scenarioId.value=config.scenarioId;
      form.elements.mods.value=config.modIds.join('\n');
      form.elements.mods.dispatchEvent(new Event('input'));
      form.elements.maxPlayers.value=config.maxPlayers;
      clearConfig();
      $('importMission').open=false;
      error.textContent='';
      form.elements.namedItem('name').focus();
    } catch(e) { $('importError').textContent=e.message; }
  };
  if(direct){editor.reset();if(entry==='mode')editor.startMode();dialog.showModal();}
  form.onsubmit=async event=>{
    event.preventDefault();
    const submit=form.querySelector('[type=submit]');
    submit.disabled=true;
    error.textContent='';
    try {
      if($('missionJson').value.trim() || $('missionFile').files.length) {
        $('importMission').open=true;
        throw Error('Select Fill mission fields to apply your config before saving.');
      }
      const id=await post(endpoint,editor.read());
      location.assign('/missions?id='+encodeURIComponent(id));
    } catch(e) { error.textContent=e.message; submit.disabled=false; }
  };
}

async function start() {
  const detail=missionId?get('/api/catalog/'+encodeURIComponent(missionId)):null;
  void enableManualMissions(detail).catch(()=>{
    $('manualAccess').hidden=false;
    $('manualAccess').textContent='Mission editor unavailable.';
  });
  void refreshInstallations();
  if(!missionId) {
    const bootstrap=$('catalogBootstrap');
    if(bootstrap) {
      try {
        applyCatalog(JSON.parse(bootstrap.textContent),bootstrap.dataset.etag);
        $('catalogStale').hidden=bootstrap.dataset.stale!=='true';
        lastCatalogCheck=Date.now();
      } catch {
        // A missing or unusable inline snapshot can be recovered through the API.
      }
      bootstrap.remove();
    }
    if(!missionBrowser)await loadCatalog();
    void showCatalogIssues();
    // A newly started server can answer before its first inventory scan.
    // Recheck briefly while warming, then use the normal background interval.
    let retries=0;
    const warmup=setInterval(()=>{
      const pending=!catalogData || (catalogData.missions.length && !catalogData.missions.some(m=>m.modpackSize?.bytes!=null));
      if(!document.hidden && pending)void loadCatalog();
      if(!document.hidden && !packInfo?.available)void refreshInstallations();
      if((!pending && packInfo?.available) || ++retries>=5)clearInterval(warmup);
    },2000);
    setInterval(checkForCatalogUpdates,30000);
    document.addEventListener('visibilitychange',checkForCatalogUpdates);
    return;
  }
  $('catalog').hidden=true;
  try {
    const launchAccess=get('/api/mission-launch/access').catch(()=>({}));
    const [mission,addons,presentation]=await Promise.all([
      detail,
      import('./mission-addons.mjs?v=mod-api-2'),
      import('./mission-presentation.mjs?v=manual-detail-header-1')
    ]);
    ({isMissionSpecificMod}=addons);
    ({mapName,missionFactions,missionFactionName,missionLabels}=presentation);
    if(mission.metadata?.world && !mapName(mission.metadata,[]))
      void get('/api/catalog/maps','default').then(names=>{
        $('missionMap').textContent=mapName(mission.metadata,names)||'';
      }).catch(()=>{});
    $('detail').hidden=false;
    void import('./media-gallery.mjs').then(({preview})=>preview($('missionMedia'),{mission:missionId}));
    void import('./mission-event-access.js').then(module => module.showMissionEvents(missionId));
    isProfile=mission.repository==='local/manual' && !!mission.metadata?.profile;
    void import('./mission-editor.mjs?v=2').then(module=>module.enableEditor(missionId));
    await showMission(mission,launchAccess);
  } catch(e) {
    $('status').textContent=e.message;
  }
}

function playerRange(m){const min=m.minPlayers??m.metadata?.minPlayers,max=m.rangeMaxPlayers??m.maxPlayers;return min&&max&&min!==max?min+'\u2013'+max:max?String(max):min?min+'+':'\u2014';}

let access = {},isProfile=false;
const api = '/api/mission-launch/' + encodeURIComponent(missionId);
const eventId=new URLSearchParams(location.search).get('event');
const requestKey = 'mission-launch/' + missionId + (eventId?'/'+eventId:'');
let requestId = null;
let trackingLaunch = false, readMods=null, loadGeneration=0;
const launchNames=new Map();
const describeLaunch=text=>text.replace(/\b[0-9A-F]{16}\b/gi,id=>{
  const name=launchNames.get(id.toUpperCase());
  return name && name!==id ? name+' ('+id+')' : id;
});
let resultPending = false;
function trackLaunch(active) {
  trackingLaunch = active;
  resultPending = !active;
  $('loadAction').textContent = active ? 'View launch status' : 'View launch result';
}
$('loadDialog').addEventListener('close', () => {
  if (resultPending) {
    resultPending = false;
    $('loadAction').textContent = eventId?'Load event mission':'Load mission';
  }
});
function showLaunchProgress() {
  $('launchMods').hidden=true;
  if($('launchLog').hidden || !$('launchLog').childElementCount) showLaunchSteps({status:'queued'});
  $('loadTitle').textContent = 'Mission launch';
  $('loadMessage').textContent = $('missionName').textContent;
  $('confirmLoad').hidden = $('silentLoad').hidden = true;
  $('dismissLoad').textContent = 'Close';
  if (!$('loadDialog').open) $('loadDialog').showModal();
  $('dismissLoad').focus();
}

async function showMods(m,refresh=false) {
  const list = $('requiredMods'), status = $('modsStatus');
  if(!refresh){
    list.replaceChildren();
    displayPackSize($('modpackSize'), null);
    status.textContent = 'Checking Workshop dependencies…';
  }
  try {
    const pack = await get('/api/catalog/'+encodeURIComponent(m.id)+'/mods');
    if (pack.verified === false) {
      list.replaceChildren();
      displayPackSize($('modpackSize'),null);
      status.textContent = 'This mission is waiting for a verified runtime add-on list.';
      return;
    }
    const gc = m.repository?.toLowerCase() === 'global-conflicts-arma/gc-reforger-missions';
    const specific=pack.missionSpecificIds && new Set(pack.missionSpecificIds);
    const items=pack.mods.filter(mod=>(!specific || specific.has(mod.id)) &&
      (pack.coreVerified || !gc || isMissionSpecificMod(mod)));
    list.replaceChildren(...items.map(mod => {
      const row = node('li');
      row.append(link(mod.name,'https://reforger.armaplatform.com/workshop/'+mod.id));
      return row;
    }));
    displayPackSize($('modpackSize'),pack.size);
    if(pack.beyondCore)$('modpackSize').textContent+=' total \u00b7 Beyond core '+extraLabel(pack.beyondCore);
    status.textContent = !pack.complete ? 'Some Workshop dependencies could not be verified. Additional mods may be required.'
      : items.length ? '' : 'No mission-specific mods listed.';
  } catch {
    status.textContent = refresh?'Could not refresh Workshop sizes. Retrying shortly.':'Mission mod list unavailable.';
  }
}

async function showMission(m,launchAccess) {
  const meta = m.metadata || {};
  const title=m.displayName;
  const capacity=playerRange(m);
  document.title = title + ' — Global Conflicts';
  $('missionName').textContent = title;
  $('missionAuthor').textContent = m.author ? 'by '+m.author : '';
  $('missionType').textContent=missionTypes[meta.missionType] || meta.missionType || '';
  $('missionMap').textContent=mapName(meta,[])||'';
  $('missionCapacity').textContent=capacity==='—'?'':capacity+' players';
  $('missionAvailability').textContent=m.available?'':meta.missingScenarioIdentity?'Missing scenario ID':'Archived';
  $('description').textContent = m.description;
  $('description').hidden = !m.description;
  const factions=missionFactions(meta);
  for(const label of missionLabels(meta,m.tags)) {
    $('tags').append(node('span',label));
  }
  function facts(title,values,target=$('missionFacts')) {
    if(!values.length)return;
    const section=node('section'), list=node('ul');
    section.append(node('h2',title),list);
    for(const value of values){const item=node('li');item.append(value);list.append(item);}
    target.append(section);
  }
  if(meta.sourceKind==='manual')facts('Scenario ID',[m.scenarioId]);
  facts('Factions',factions.map(key=>missionFactionName(key,meta)));
  facts('Placed assets',Object.entries(meta.generated?.assets || {}).filter(([,count])=>count>0)
    .map(([name,count])=>count+' × '+name.replaceAll('_',' ').toLowerCase()));
  let checkingMods=false;
  async function refreshMods(refresh=true){
    if(checkingMods || (refresh && document.hidden))return;
    checkingMods=true;
    try{await showMods(m,refresh);}finally{checkingMods=false;}
  }
  void refreshMods(false);
  window.setInterval(refreshMods,60000);
  document.addEventListener('visibilitychange',()=>refreshMods());
  const summary=showSummary();
  access = await launchAccess;
  $('loadMission').hidden = !access.allowed;
  const missingRuntime = m.repository?.toLowerCase() === 'global-conflicts-arma/gc-reforger-missions'
    && meta.addonCoverage !== 'runtime';
  const unavailable = !m.available || !m.scenarioId || meta.missionType==='BROKEN' || missingRuntime;
  $('loadMission').disabled = unavailable;
  if(unavailable) $('loadMission').title = missingRuntime ? 'This mission is waiting for a verified runtime add-on list.' : 'This mission is unavailable for launch.';
  if(access.allowed && access.configured!==false && !unavailable && (requestId=sessionStorage.getItem(requestKey))) {
    trackLaunch(true);
    $('launchStatus').textContent = 'Checking launch status…';
    showLaunchProgress();
    void monitor();
  }
  await Promise.all([plays(),summary]);
}

const playStates={legacy:'Old website',running:'In progress',completed:'Completed',idle:'Last seen empty',incomplete:'Incomplete',interrupted:'Interrupted',crashed:'Crashed',recorded:'Recorded'};
const outcomes={draw:'Draw',failed:'Mission failed',defeat:'Defeat',complete:'Mission complete',victory:'Victory'};
const dayFormat=new Intl.DateTimeFormat(undefined,{month:'short',day:'numeric',year:'numeric'});
const timeFormat=new Intl.DateTimeFormat(undefined,{hour:'numeric',minute:'2-digit'});

function duration(seconds) {
  if(seconds==null || !Number.isFinite(Number(seconds)))return '—';
  const minutes=Math.round(Number(seconds)/60);
  if(minutes===0 && seconds>0)return '<1 min';
  if(minutes<60)return minutes+' min';
  return Math.floor(minutes/60)+' hr'+(minutes%60?' '+minutes%60+' min':'');
}

async function showSummary() {
  const stats=$('missionStats');
  try {
    const s=await get('/api/catalog/'+encodeURIComponent(missionId)+'/play-summary');
    const metrics=[['Plays',s.plays],['Last played',lastPlayedDate(s)],
      ['Recorded players',s.recordedPlayers],['Avg. duration',duration(s.averageSeconds)]];
    const info=$('historySource'),notes=[];
    if(s.legacyPlayCount)notes.push(s.legacyPlayCount+' old website · '+(s.plays-s.legacyPlayCount)+' new website. Player and duration statistics use new captures only.');
    info.textContent=notes.join(' ');
    if(s.legacyId)info.append(' ',link('View original history','/missions/archive?mission='+encodeURIComponent(s.legacyId)));
    info.hidden=!info.textContent;
    for(const [label,value] of metrics) {
      const metric=node('div');
      if(label==='Avg. duration')metric.title='Average duration of completed plays';
      metric.append(node('dt',label),node('dd',value));
      stats.append(metric);
    }
  } catch {stats.hidden=true;}
}

function playRow(play) {
  const row=node('tr'), dateCell=node('th');
  dateCell.scope='row';
  const started=play.startedAt==null?null:new Date(play.startedAt*1000);
  const day=play.day?historyDay(play.day):started?dayFormat.format(started):'Date unavailable';
  dateCell.append(play.recordUrl?link(day,play.recordUrl):node('span',day));
  if(play.day)dateCell.append(node('small','Last known day'));
  else if(started)dateCell.append(node('small',timeFormat.format(started)));
  if(play.timingReview)dateCell.append(node('small','Check original timing'));
  row.append(dateCell);
  for(const [label,value] of [['Duration',duration(play.seconds)],['Players',play.recordedPlayers??'—'],['Status',playStates[play.status] || 'Unknown']]) {
    const cell=node('td',value);cell.dataset.label=label;
    if(label==='Status' && play.day)cell.append(node('small',play.credit+' earlier '+(play.credit===1?'play':'plays')+' in total'));
    if(label==='Status' && play.credit===0)cell.append(node('small','No play credit'));
    row.append(cell);
  }
  const result=node('td');result.dataset.label='Outcome';
  for(const winner of play.winners || []) {
    result.append(node('strong',winner.team+' won'));
    if(winner.commander)result.append(node('small','Commander · '+winner.commander));
  }
  if(!result.children.length)result.textContent=play.day?'Count only':play.status==='legacy'?(play.outcome || 'Unrecorded'):
    outcomes[play.outcome] || (play.status==='running'?'Pending':'Unrecorded');
  row.append(result);return row;
}

let playVersion=0;
async function plays(append=false) {
  const version=++playVersion, more=$('moreSessions'), message=$('playMessage');
  const params=new URLSearchParams({search:$('playSearch').value,sort:playOrder.sort,direction:playOrder.direction,offset:append?sessionNext:0,status:$('playStatus').value});
  if($('playDates').value) {
    const start=new Date();start.setHours(0,0,0,0);start.setDate(start.getDate()-Number($('playDates').value)+1);
    params.set('since',Math.floor(start.getTime()/1000));
  }
  more.disabled=true;
  if(!append){$('sessions').replaceChildren();more.hidden=true;}
  message.textContent='Loading plays…';
  try {
    const prefix=access.records?'/api/session-data/catalog/':'/api/catalog/';
    const data=await get(prefix+encodeURIComponent(missionId)+'/plays?'+params);
    if(version!==playVersion)return;
    for(const play of data.plays)$('sessions').append(playRow(play));
    sessionNext=data.nextOffset;more.hidden=sessionNext==null;
    const empty=!$('sessions').children.length;
    $('playsTable').hidden=empty;
    message.textContent=empty?($('playStatus').value || $('playDates').value || $('playSearch').value?'No matching plays.':'No plays recorded yet.'):'';
  } catch {if(version===playVersion)message.textContent='Could not load plays.';}
  finally {if(version===playVersion)more.disabled=false;}
}
const playOrder=GCTables.controls($('playsTable'),{keys:['date','duration','players','status','outcome'],input:$('playSearch'),state:{sort:'date',direction:'desc'},change:()=>plays()});
$('playStatus').onchange=()=>plays();
$('playDates').onchange=()=>plays();

const states={queued:'Queued. Waiting for the mission launcher…',running:'Starting mission…',completed:'Mission loaded',failed:'Mission failed to load',cancelled:'Replaced by another launch'};
const oldCheck='Checking for server updates and installing any available updates.';
const oldCurrent='Arma Reforger Server is up to date.';
function downloadDetails(mod,speed) {
  const parts=[];
  const {receivedMB,totalMB}=mod;
  if(totalMB>0 && receivedMB>=0) parts.push(receivedMB+' / '+totalMB+' MB');
  const rate=/^([\d.]+) ([KMG]?B)\/s$/.exec(speed || '');
  if(rate) {
    const mb=Number(rate[1])*({'B':1/1048576,KB:1/1024,MB:1,GB:1024}[rate[2]]);
    parts.push(mb>=1?mb.toFixed(1)+' MB/s':speed);
    if(mb>0 && totalMB>receivedMB) {
      const seconds=Math.ceil((totalMB-receivedMB)/mb);
      parts.push(seconds<60?'~'+seconds+'s left':'~'+Math.ceil(seconds/60)+' min left');
    }
  }
  return parts.join(' \u00b7 ');
}

function showLaunchSteps(report) {
  const list=$('launchLog');
  const {status,startup,activity=[]}=report;
  const mods=startup?.mods || [];
  const phase=startup?.phase;
  const done=status==='completed';
  const stopped=status==='failed'||status==='cancelled';
  const online=done || phase==='Online' || phase==='Acknowledged';
  const loaded=online || phase==='WorldLoaded';
  const ready=loaded || phase==='LoadingWorld' || phase==='ModsReady';
  const started=ready || mods.length>0 || phase==='CheckingMods' || phase==='Downloading';
  const update=report.serverUpdate?.state || (activity.includes(oldCurrent)?'current':activity.includes(oldCheck)?'checking':null);
  const updated=started || phase==='Starting' || update==='current' || update==='updated';
  const prepared=updated || !!update || !!report.planReadyAt || !!report.startupRequestedAt;
  const existing=new Map(Array.from(list.children,item=>[item.dataset.key,item]));
  let index=0;
  function step(key,title,complete,active,label,percent,detail='') {
    let item=existing.get(key);
    if(!item) {
      item=node('li');
      item.dataset.key=key;
      const bar=node('progress');
      bar.max=100;
      bar.setAttribute('aria-label',title+' progress');
      item.append(node('span',title),node('strong'),bar,node('small'));
    }
    existing.delete(key);
    if(list.children[index]!==item) list.insertBefore(item,list.children[index] || null);
    index++;
    const [,value,bar,info]=item.children;
    const state=complete?'done':!active?'pending':stopped || (key==='update' && update==='failed')?'stopped':'active';
    item.dataset.state=state;
    const measured=state==='active' && Number.isInteger(percent) && percent>=0 && percent<=100;
    const message=state==='done'?'Complete':state==='pending'?'Pending':state==='stopped'?
      (status==='cancelled'?'Cancelled':'Failed'):measured?percent+'%':label;
    if(value.textContent!==message) value.textContent=message;
    bar.hidden=!measured;
    if(measured) bar.value=percent;
    info.hidden=state!=='active' || !detail;
    if(info.textContent!==detail) info.textContent=detail;
  }
  step('plan','Prepare mission',prepared,status==='running','Checking');
  step('update','Update Arma Reforger Server',updated,!!update || !!report.startupRequestedAt,
    update==='verifying'?'Verifying':update==='updating'?'Updating':'Checking',report.serverUpdate?.percent);
  step('start','Start server',started,updated,'Starting');
  step('mods','Check Workshop mods',ready,started,mods.length?'Downloading':'Checking');
  const current=startup?.activeMod || mods.at(-1)?.name;
  for(const mod of mods) {
    const active=mod.name===current;
    step('mod/'+mod.name,mod.name,ready || mod.percent===100,true,active?'Downloading':'Verifying',
      active?mod.percent:null,active?downloadDetails(mod,startup.downloadSpeed):'');
  }
  step('world','Load world',loaded,ready,'Loading');
  step('online','Bring server online',online,loaded,'Connecting');
  step('confirm','Confirm mission startup',done,online,phase==='Acknowledged'?'Verifying':'Waiting');
  for(const item of existing.values()) item.remove();
  list.hidden=false;
}
function finish(status) {
  $('launchStatus').textContent=states[status];
  if(['completed','failed','cancelled'].includes(status)) {
    sessionStorage.removeItem(requestKey); requestId=null; trackLaunch(false);
  }
}
async function monitor() {
  try {
    const r=await fetch(api+'/'+requestId,{cache:'no-store'});
    if(r.status===404) { $('launchStatus').textContent='Request not found. Try loading again.'; sessionStorage.removeItem(requestKey); requestId=null; trackLaunch(false); return; }
    if(r.status===401 || r.status===403){$('launchStatus').textContent='Launch access expired.';$('loadMission').hidden=true;return;}
    if(!r.ok)throw Error();
    const report=await r.json();
    if(report.status==='completed' && report.discord==='pending')
      $('launchStatus').textContent='Mission loaded. Waiting for the Discord post…';
    else finish(report.status);
    if(report.discord==='posted' && report.aarThreadUrl) {
      const thread=node('a','Open Discord AAR thread');
      thread.href=report.aarThreadUrl;
      $('launchStatus').append(' · ',thread);
    }
    showLaunchSteps(report);
    if(report.status==='completed' && report.detail?.includes('startup. ')) $('launchStatus').append(' · '+describeLaunch(report.detail.slice(report.detail.indexOf('startup. ')+9)));
    if(report.status==='running' && report.startup?.modIssue)$('launchStatus').append(' · '+describeLaunch(report.startup.modIssue));
    if(report.status==='failed'){
      const detail=report.detail||report.startup?.modIssue||'Check launcher.log on the game host.';
      $('launchStatus').append(' - '+describeLaunch(detail));
      if(readMods){
        const review=$('reviewMods');
        review.hidden=false;
        review.onclick=()=>{
          if(trackingLaunch||requestId)return;
          review.hidden=true;
          resultPending=false;
          $('loadAction').textContent=eventId?'Load event mission':'Load mission';
          $('loadTitle').textContent='Review mods before retrying';
          $('dismissLoad').textContent='Cancel';
          $('launchLog').hidden=true;
          $('launchMods').hidden=$('confirmLoad').hidden=$('silentLoad').hidden=false;
          readMods.review(detail);
        };
      }
    }
    if(report.discord==='failed') $('launchStatus').append(' - Could not post to the Discord AAR thread.');
    if(report.status==='queued' && Date.now()-Date.parse(report.queuedAt)>30000)
      $('launchStatus').textContent=access.local?'Waiting for the local website worker. Run Launch.cmd on the Reforger host to start it.':'Still waiting for the game host. Check that the GC Lobby worker is running.';

  } catch { $('launchStatus').textContent='Reconnecting to launch status…'; }
  if(requestId)setTimeout(monitor,3000);
}
$('loadMission').onclick=async()=>{
  if(trackingLaunch || resultPending) { showLaunchProgress(); return; }
  $('reviewMods').hidden=true;
  const offline=access.configured===false;
  $('loadTitle').textContent=offline?'Game host connection required':'Launch mission';
  $('loadMessage').textContent = offline ? 'The website has no GC Lobby launcher configured.' :
    `Launching ${$('missionName').textContent}`;
  $('dismissLoad').textContent=offline?'Close':'Cancel';
  $('launchStatus').textContent='';
  $('launchLog').hidden=true;
  $('confirmLoad').hidden=$('silentLoad').hidden=offline;
  const generation=++loadGeneration;
  readMods=null;
  const panel=$('launchMods');
  panel.hidden=offline;panel.textContent='Loading mod options…';
  $('confirmLoad').disabled=$('silentLoad').disabled=true;
  $('loadDialog').returnValue=''; $('loadDialog').showModal();
  if(offline)return;
  try{
    const [options,{launchEditor}]=await Promise.all([get(api+'/mods'),import('./launch-mods.mjs?v=5')]);
    if(generation!==loadGeneration)return;
    for(const mod of options.mods)launchNames.set(mod.id,mod.name);
    readMods=launchEditor(panel,options);
  }catch(e){
    if(generation!==loadGeneration)return;
    if(isProfile){
      panel.textContent='Could not verify game mode settings. Close and reopen to retry.';
      return;
    }
    panel.textContent='Mod options unavailable. Launch will use the mission defaults. '+e.message;
  }
  $('confirmLoad').disabled=$('silentLoad').disabled=false;
};
$('confirmLoad').onclick=()=>submitLaunch(true);
$('silentLoad').onclick=()=>submitLaunch(false);
async function submitLaunch(postToDiscord){
  if(trackingLaunch || access.configured===false)return;
  $('reviewMods').hidden=true;
  $('launchLog').replaceChildren();
  trackLaunch(true);
  $('launchStatus').textContent='Requesting launch…';
  showLaunchProgress();
  try {
    const session=await fetch('/api/auth/csrf',{cache:'no-store'});
    if(!session.ok)throw Error(session.status===401?'Sign in again to load a mission.':'Could not verify launch access.');
    const {token}=await session.json();
    requestId ||= crypto.randomUUID();
    sessionStorage.setItem(requestKey,requestId);
    const r=await fetch(api,{method:'POST',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':token},body:JSON.stringify({requestId,postToDiscord,eventId,modSelection:readMods?.()})});
    if(!r.ok && r.status>=400 && r.status<500){sessionStorage.removeItem(requestKey);requestId=null;}
    if(!r.ok)throw Error(r.status===403?'Launch permission denied.':(await r.json().catch(()=>({}))).error || 'Could not request launch.');
    if(requestId)monitor();
  } catch(e){ $('launchStatus').textContent=e.message; trackLaunch(false); }
};
start();
