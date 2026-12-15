import {workshopIds,readMissionConfig} from './manual-mission.mjs?v=1';
import {createMissionBrowser, missionPage} from './mission-browser.mjs?v=7';
import {searchableFilter} from './mission-filter.mjs?v=5';
import {missionTypes,orderedMissionTags} from './mission-types.mjs?v=manual-1';
let mapNames=[],addonGroups,isMissionSpecificMod,mapName,missionFactions,missionFactionName,missionLabels;
const $=id=>document.getElementById(id);

const node=(tag,text)=>{const e=document.createElement(tag);if(text!=null)e.textContent=text;return e;};

const link=(text,url)=>{const a=node('a',text);a.href=url;return a;};

const date=value=>value?new Date(value*1000).toLocaleString(): '—';

async function get(url,cache='no-store'){const r=await fetch(url,{cache});if(!r.ok)throw Object.assign(Error(r.status===401?'Sign in to view play history.':r.status===403?'Play history and playback require Discord Member access.':`Could not load data (${r.status}).`),{status:r.status});return r.json();}

let sessionNext=null,missionId=new URLSearchParams(location.search).get('id');

const filters=$('filters');
const catalogOrder=GCTables.controls($('catalogTable'),{
  keys:['name','type','map','author','players','duration','last','plays','modpack'],
  searchable:false,change:()=>updateCatalog()
});
for(const [value,label] of Object.entries(missionTypes)) {
  const option=node('option',label);
  option.value=value;
  filters.elements.type.append(option);
}
const catalogFilters=new Map([['type',searchableFilter(filters.elements.type,['BROKEN'])]]);

function catalogRow(m) {
  const row=node('tr'),name=node('td');
  name.className='catalog-mission';
  name.append(link(m.displayName,'/missions?id='+m.id));
  if(m.description.trim()) {
    const preview=node('p',m.description);
    preview.className='catalog-description';
    name.append(preview);
  }
  const labels=orderedMissionTags(m.type,m.era,m.factions || [],m.startTime,m.tags);
  if(m.availability)labels.push(m.availability);
  if(labels.length)name.append(node('small',labels.join(' · ')));
  const size=node('td');
  displayPackSize(size,m.modpackSize);
  row.append(name,...[missionTypes[m.type]||m.type||'—',m.map||'—',m.author||'—',
    playerRange(m),duration(m.averageSeconds),date(m.lastPlayedAt),m.playCount].map(v=>node('td',v)),size);
  return row;
}

const pager=$('catalogBottom');
let missionBrowser, matches=[], currentPage=1;

function displayPackSize(element,size) {
  if(size?.bytes == null) {
    element.textContent='—';
    element.title='Modpack size unavailable';
    return;
  }
  const gb=size.bytes/1e9;
  const amount=size.complete ? gb : Math.floor(gb*100)/100;
  const label=amount>0 && amount<0.01 ? '<0.01' : amount.toLocaleString(undefined,{maximumFractionDigits:2});
  element.textContent=(size.complete?'':'≥ ')+label+' GB';
  element.title=size.complete?'Workshop download size including dependencies':'Known download size. Some Workshop dependencies could not be verified.';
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
  const hasExclusions=Object.values(fields.excluded).some(values=>values.length);
  $('clearFilters').disabled=!hasExclusions && !Array.from(data.values()).some(value=>value.trim()) &&
    !filters.elements.players.validity.badInput;
  if(!missionBrowser || !filters.checkValidity())return;
  matches=missionBrowser.find(fields,catalogOrder);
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
  updateCatalog();
});
filters.addEventListener('submit',event=>{event.preventDefault();updateCatalog();});
filters.addEventListener('reset',()=>setTimeout(()=>{
  for(const filter of catalogFilters.values())filter.reset();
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

let catalogTag=null,checkingCatalog=false,lastCatalogCheck=0;

function applyCatalog(data,tag) {
  const first=!missionBrowser;
  const nextBrowser=createMissionBrowser(data);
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
  if(!document.hidden && Date.now()-lastCatalogCheck>=30000)void loadCatalog();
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

async function enableManualMissions() {
  const endpoint='/api/mission-launch/manual';
  const access=await fetch(endpoint,{cache:'no-store'}).catch(()=>null);
  const direct=!missionId && new URLSearchParams(location.search).get('add')==='manual';
  if(access?.status!==204) {
    if(direct) {
      const message=$('manualAccess');
      message.hidden=false;
      if(access?.status===401)message.append(link('Sign in','/account.html'),' with a Developer, Game Master or Admin account to add a mission.');
      else message.textContent=access?.status===403?'Adding a mission requires Developer, Game Master or Admin access.':'Could not verify mission access. Refresh to try again.';
    }
    return;
  }
  const dialog=$('manualDialog'),form=$('manualForm'),error=$('manualError');
  const add=$(missionId?'addFromDetail':'addMission');
  add.hidden=false;
  add.onclick=()=>dialog.showModal();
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
  $('applyMission').onclick=()=>{
    try {
      const config=readMissionConfig($('missionJson').value);
      form.elements.scenarioId.value=config.scenarioId;
      form.elements.mods.value=config.modIds.join('\n');
      form.elements.maxPlayers.value=config.maxPlayers;
      clearConfig();
      $('importMission').open=false;
      error.textContent='';
      form.elements.namedItem('name').focus();
    } catch(e) { $('importError').textContent=e.message; }
  };
  if(direct)dialog.showModal();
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
      const {name,scenarioId,mods,missionType,maxPlayers}=Object.fromEntries(new FormData(form));
      const modIds=workshopIds(mods);
      const {token}=await get('/api/auth/csrf');
      const response=await fetch(endpoint,{method:'POST',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':token},
        body:JSON.stringify({name,scenarioId,modIds,missionType,maxPlayers:maxPlayers?Number(maxPlayers):null})});
      const result=await response.json().catch(()=>({}));
      if(!response.ok || !result.id)throw Error(result.error || 'Could not save the mission. Check your sign-in and permissions.');
      location.assign('/missions?id='+encodeURIComponent(result.id));
    } catch(e) { error.textContent=e.message; submit.disabled=false; }
  };
}

async function start() {
  void enableManualMissions();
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
    setInterval(checkForCatalogUpdates,30000);
    document.addEventListener('visibilitychange',checkForCatalogUpdates);
    return;
  }
  $('catalog').hidden=true;
  try {
    const [mission,maps,addons,presentation]=await Promise.all([
      get('/api/catalog/'+encodeURIComponent(missionId)),
      get('/api/catalog/maps').catch(()=>[]),
      import('./mission-addons.mjs?v=verified-runtime-1'),
      import('./mission-presentation.mjs?v=manual-detail-header-1')
    ]);
    ({addonGroups,isMissionSpecificMod}=addons);
    ({mapName,missionFactions,missionFactionName,missionLabels}=presentation);
    mapNames=maps;
    $('detail').hidden=false;
    void import('./mission-event-access.js').then(module => module.showMissionEvents(missionId));
    await showMission(mission);
  } catch(e) {
    $('status').textContent=e.message;
  }
}

function playerRange(m){const min=m.minPlayers??m.metadata?.minPlayers,max=m.rangeMaxPlayers??m.maxPlayers;return min&&max&&min!==max?min+'\u2013'+max:max?String(max):min?min+'+':'\u2014';}

let access = {};
const api = '/api/mission-launch/' + encodeURIComponent(missionId);
const eventId=new URLSearchParams(location.search).get('event');
const requestKey = 'mission-launch/' + missionId + (eventId?'/'+eventId:'');
let requestId = null;
let trackingLaunch = false;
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
  $('loadTitle').textContent = 'Mission launch';
  $('loadMessage').textContent = $('missionName').textContent;
  $('confirmLoad').hidden = $('silentLoad').hidden = true;
  $('dismissLoad').textContent = 'Close';
  if (!$('loadDialog').open) $('loadDialog').showModal();
  $('dismissLoad').focus();
}

async function showMods(m) {
  const metadata = m.metadata || {};
  const unverified = m.repository?.toLowerCase() === 'global-conflicts-arma/gc-reforger-missions'
    && metadata.addonCoverage !== 'runtime';
  const fallback = unverified || metadata.addonCoverage === 'runtime' ? [] : addonGroups(metadata).required;
  function render(workshop, status) {
    const mods = new Map(fallback.map(mod => [mod.id || mod.name.toLowerCase(), mod]));
    for (const mod of workshop)
      if (mod.name !== mod.id || !mods.has(mod.id)) mods.set(mod.id, mod);
    const items = [...mods.values()].filter(mod => m.repository?.toLowerCase() !== 'global-conflicts-arma/gc-reforger-missions' || isMissionSpecificMod(mod)).sort((a,b) => a.name.localeCompare(b.name));
    $('requiredMods').replaceChildren(...items.map(addon => {
      const row = node('li');
      row.append(addon.id ? link(addon.name,'https://reforger.armaplatform.com/workshop/'+addon.id) : addon.name);
      return row;
    }));
    $('modsStatus').textContent = status || (!items.length ? 'No mission-specific mods listed.' : '');
  }
  if (unverified) {
    displayPackSize($('modpackSize'), null);
    render([], 'This mission is waiting for a verified runtime add-on list.');
    return;
  }
  render([], 'Checking Workshop dependencies…');
  try {
    const data=await get('/api/catalog/'+encodeURIComponent(m.id)+'/mods');
    displayPackSize($('modpackSize'),data.size);
    render(data.complete ? data.mods : [], data.complete ? '' : 'The complete Workshop dependency list could not be verified.');
  } catch { displayPackSize($('modpackSize'),null); render([], 'Workshop dependencies are unavailable.'); }
}

async function showMission(m) {
  const meta = m.metadata || {};
  const title=m.displayName;
  const capacity=playerRange(m);
  document.title = title + ' — Global Conflicts';
  $('missionName').textContent = title;
  $('missionAuthor').textContent = m.author ? 'by '+m.author : '';
  $('missionMeta').textContent = [missionTypes[meta.missionType] || meta.missionType, mapName(meta,mapNames),
    capacity !== '—' && capacity+' players', !m.available && (m.metadata?.missingScenarioIdentity?'Missing scenario ID':'Archived')].filter(Boolean).join(' · ');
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
  void showMods(m);
  access = await get('/api/mission-launch/access').catch(()=>({}));
  const summary=showSummary();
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

const playStates={running:'In progress',completed:'Completed',idle:'Last seen empty',incomplete:'Incomplete',interrupted:'Interrupted',crashed:'Crashed',recorded:'Recorded'};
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
    const metrics=[['Plays',s.plays],['Recorded players',s.recordedPlayers],['Avg. duration',duration(s.averageSeconds)]];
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
  const day=started?dayFormat.format(started):'Date unavailable';
  dateCell.append(play.recordUrl?link(day,play.recordUrl):node('span',day));
  if(started)dateCell.append(node('small',timeFormat.format(started)));
  row.append(dateCell);
  for(const [label,value] of [['Duration',duration(play.seconds)],['Players',play.recordedPlayers??'—'],['Status',playStates[play.status] || 'Unknown']]) {
    const cell=node('td',value);cell.dataset.label=label;row.append(cell);
  }
  const result=node('td');result.dataset.label='Outcome';
  for(const winner of play.winners || []) {
    result.append(node('strong',winner.team+' won'));
    if(winner.commander)result.append(node('small','Commander · '+winner.commander));
  }
  if(!result.children.length)result.textContent=outcomes[play.outcome] || (play.status==='running'?'Pending':'Unrecorded');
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
function showServerUpdate(report) {
  const box=$('serverUpdate'), label=$('serverUpdateLabel'), bar=$('serverUpdateProgress');
  const activity=report?.activity || [];
  let state=report?.serverUpdate?.state;
  const percent=report?.serverUpdate?.percent;
  // A request may have started under an older worker.
  if(!state && activity.includes(oldCurrent))state='current';
  if(!state && activity.includes(oldCheck))state='checking';
  if(!state && report?.status==='running' && report.startupRequestedAt && access.local)state='pending';
  if(['checking','updating','verifying','pending'].includes(state) && report.status!=='running')
    state=report.status==='cancelled'?'cancelled':'unconfirmed';
  const labels={pending:'Waiting for SteamCMD…',checking:'Checking for updates…',
    updating:'Updating',verifying:'Verifying update',current:'Up to date',updated:'Update installed',
    failed:'Update failed',cancelled:'Check cancelled',unconfirmed:'Update not confirmed'};
  box.hidden=!Object.hasOwn(labels,state);
  if(box.hidden){label.textContent='';bar.hidden=true;delete box.dataset.state;return;}
  const measured=['updating','verifying'].includes(state) && Number.isInteger(percent) && percent>=0 && percent<=100;
  box.dataset.state=state;
  const message=labels[state]+(measured?' · '+percent+'%':'');
  if(label.textContent!==message)label.textContent=message;
  bar.hidden=!measured;
  if(measured)bar.value=percent;
}
function showLaunchSteps(report) {
  const {status,startup,discord}=report;
  const done=status==='completed', stopped=status==='failed'||status==='cancelled';
  const phase=startup?.phase;
  const mods=startup?.mods || [];
  const online=done || phase==='Online' || phase==='Acknowledged';
  const loaded=online || phase==='WorldLoaded';
  const ready=loaded || phase==='LoadingWorld' || phase==='ModsReady';
  const rows=[];
  function row(name,label,state='active',percent) {
    if(stopped && state==='active') {
      label=status==='cancelled'?'Cancelled':'Stopped';
      state='stopped';
      percent=null;
    }
    rows.push({name,label,state,percent});
  }
  const recent=mods.slice(-4);
  if(mods.length>recent.length) {
    const count=mods.length-recent.length;
    row(count===1?'1 earlier mod':count+' earlier mods',ready?'Complete':'Awaiting verification',ready?'done':'muted');
  }
  recent.forEach(({name,percent},i)=>{
    if(ready || percent===100) row(name,'Complete','done');
    else if(i<recent.length-1) row(name,'Awaiting verification','muted');
    else {
      const measured=Number.isInteger(percent) && percent>=0 && percent<100;
      row(name,measured?'Downloading � '+percent+'%':'Downloading�','active',measured?percent:null);
    }
  });
  if(ready && !mods.length && startup) row('Workshop mods','Ready','done');
  if(loaded) row('World','Loaded','done');
  else if(ready) row('World','Loading�');
  if(done) row('Server','Confirmed online','done');
  else if(online) row('Server',phase==='Acknowledged'?'Verifying mission requirements�':'Waiting for mission confirmation�');
  else if(loaded) row('Server','Waiting to come online�');
  else if(!ready && (!mods.length || mods.at(-1).percent===100)) {
    if(phase==='CheckingMods' || mods.length) row('Workshop mods','Checking�');
    else if(phase==='Starting' || ['current','updated'].includes(report.serverUpdate?.state))
      row('Server','Starting�');
    else if(!report.serverUpdate && !report.activity?.includes(oldCurrent) && !report.activity?.includes(oldCheck)
        && !report.startupRequestedAt && status==='running')
      row('Mission',report.planReadyAt?'Waiting for server launch�':'Checking mission and mods�');
  }
  if(status==='failed') row('Launch',report.detail || 'Check launcher.log on the game host.','failed');
  if(discord==='failed') row('Discord','Could not post to the AAR thread.','failed');
  const list=$('launchLog');
  rows.forEach(({name,label,state,percent},i)=>{
    let item=list.children[i];
    if(!item) {
      item=node('li');
      const bar=node('progress');
      bar.max=100;
      item.append(node('span'),node('strong'),bar);
      list.append(item);
    }
    const [title,value,bar]=item.children;
    item.dataset.state=state;
    if(title.textContent!==name) title.textContent=name;
    if(value.textContent!==label) value.textContent=label;
    bar.hidden=percent==null;
    if(!bar.hidden) {
      bar.setAttribute('aria-label',name+' download progress');
      bar.value=percent;
    }
  });
  while(list.children.length>rows.length) list.lastElementChild.remove();
  list.hidden=!rows.length;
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
    showServerUpdate(report);
    if(report.status==='completed' && report.discord==='pending')
      $('launchStatus').textContent='Mission loaded. Waiting for the Discord post…';
    else finish(report.status);
    if(report.discord==='posted' && report.aarThreadUrl) {
      const thread=node('a','Open Discord AAR thread');
      thread.href=report.aarThreadUrl;
      $('launchStatus').append(' · ',thread);
    }
    showLaunchSteps(report);
    if(report.status==='queued' && Date.now()-Date.parse(report.queuedAt)>30000)
      $('launchStatus').textContent=access.local?'Waiting for the local website worker. Run Launch.cmd on the Reforger host to start it.':'Still waiting for the game host. Check that the GC Lobby worker is running.';

  } catch { $('launchStatus').textContent='Reconnecting to launch status…'; }
  if(requestId)setTimeout(monitor,3000);
}
$('loadMission').onclick=()=>{
  if(trackingLaunch || resultPending) { showLaunchProgress(); return; }
  const offline=access.configured===false;
  $('loadTitle').textContent=offline?'Game host connection required':'Post to Discord';
  $('loadMessage').textContent = offline ? 'The website has no GC Lobby launcher configured.' :
    `Launching ${$('missionName').textContent}`;
  $('dismissLoad').textContent=offline?'Close':'Cancel';
  $('launchStatus').textContent='';
  showServerUpdate(null);
  $('launchLog').hidden=true;
  $('confirmLoad').hidden=$('silentLoad').hidden=offline;
  $('loadDialog').returnValue=''; $('loadDialog').showModal(); };
$('confirmLoad').onclick=()=>submitLaunch(true);
$('silentLoad').onclick=()=>submitLaunch(false);
async function submitLaunch(postToDiscord){
  if(trackingLaunch || access.configured===false)return;
  $('launchLog').replaceChildren(); $('launchLog').hidden=true;
  showServerUpdate(null);
  trackLaunch(true);
  $('launchStatus').textContent='Requesting launch…';
  showLaunchProgress();
  try {
    const session=await fetch('/api/auth/csrf',{cache:'no-store'});
    if(!session.ok)throw Error(session.status===401?'Sign in again to load a mission.':'Could not verify launch access.');
    const {token}=await session.json();
    requestId ||= crypto.randomUUID();
    sessionStorage.setItem(requestKey,requestId);
    const r=await fetch(api,{method:'POST',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':token},body:JSON.stringify({requestId,postToDiscord,eventId})});
    if(!r.ok)throw Error(r.status===403?'Launch permission denied.':(await r.json().catch(()=>({}))).error || 'Could not request launch.');
    if(requestId)monitor();
  } catch(e){ $('launchStatus').textContent=e.message; trackLaunch(false); }
};
start();
