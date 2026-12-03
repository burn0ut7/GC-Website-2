import {searchableFilter} from './mission-filter.mjs?v=1';
import {addonGroups} from './mission-addons.mjs?v=3';
import {missionTypes, mapName, missionFactions, missionFactionName, missionLabels} from './mission-presentation.mjs?v=faction-labels-1';
let mapNames=[];
const $=id=>document.getElementById(id);

const node=(tag,text)=>{const e=document.createElement(tag);if(text!=null)e.textContent=text;return e;};

const link=(text,url)=>{const a=node('a',text);a.href=url;return a;};

const date=value=>value?new Date(value*1000).toLocaleString(): '—';

async function get(url){const r=await fetch(url,{cache:'no-store'});if(!r.ok)throw Object.assign(Error(r.status===401?'Sign in to view session history.':r.status===403?'Session history and playback require Discord Member access.':`Could not load data (${r.status}).`),{status:r.status});return r.json();}

let next=null,sessionNext=null,missionId=new URLSearchParams(location.search).get('id');

function summaryLabels(metadata,tags) {
  const mods=new Set((metadata?.mods || []).map(value=>value.toLowerCase()));
  return missionLabels(metadata,tags).filter(value=>!mods.has(value.toLowerCase()));
}

const filters=$('filters');
const catalogOrder=GCTables.controls($('catalogTable'),{
  keys:['name','type','map','author','players','plays','duration','last'],
  searchable:false,change:()=>list()
});
$('catalogTable').tHead.rows[0].cells[6].title='Average duration of completed plays';
for(const [value,label] of Object.entries(missionTypes)) {
  const option=node('option',label);
  option.value=value;
  filters.elements.type.append(option);
}
const syncFilters=[searchableFilter(filters.elements.type)];

function catalogRow(m) {
  const row=node('tr'),name=node('td');
  name.className='catalog-mission';
  name.append(link(m.displayName,'/missions?id='+m.id));
  if(m.description.trim()) {
    const preview=node('p',m.description);
    preview.className='catalog-description';
    name.append(preview);
  }
  const labels=[...m.browseTags];
  if(!m.available && m.metadata?.kind!=='test')
    labels.push(m.metadata?.missingScenarioIdentity?'Missing scenario ID':'Archived');
  if(labels.length)name.append(node('small',labels.join(' · ')));
  row.append(name,...[missionTypes[m.metadata?.missionType]||'—',m.map||'—',m.author||'—',
    playerRange(m),m.playCount,duration(m.averageSeconds),date(m.lastPlayedAt)].map(v=>node('td',v)));
  return row;
}

let listVersion=0, filterTimer, lastQuery;
async function list(append=false) {
  clearTimeout(filterTimer);
  const params=new URLSearchParams({sort:catalogOrder.sort,direction:catalogOrder.direction});
  for(const [key,value] of new FormData(filters)) {
    if(value.trim())params.set(key,value.trim());
  }
  $('clearFilters').disabled=params.size===2 && !filters.elements.players.validity.badInput;
  if(!filters.checkValidity())return;
  params.set('exact','true');
  const query=params.toString();
  append=append && next!=null && query===lastQuery;
  params.set('offset',append?next:0);
  const version=++listVersion,more=$('more'),body=$('missions'),status=$('catalogStatus');
  more.disabled=true;
  $('catalogTable').setAttribute('aria-busy','true');
  status.textContent='Loading missions…';
  try {
    const data=await get('/api/catalog?'+params);
    if(version!==listVersion)return;
    if(!append)body.replaceChildren();
    body.append(...data.missions.map(catalogRow));
    lastQuery=query;
    next=data.nextOffset;
    more.hidden=next==null;
    status.textContent=body.children.length?'':'No missions match your search or filters.';
  } catch(e) {
    if(version!==listVersion)return;
    if(!append){body.replaceChildren();more.hidden=true;}
    status.textContent=e.message;
  } finally {
    if(version===listVersion) {
      more.disabled=false;
      $('catalogTable').removeAttribute('aria-busy');
    }
  }
}

filters.addEventListener('input',event=>{
  if(!event.target.name || event.target.tagName==='SELECT')return;
  clearTimeout(filterTimer);
  filterTimer=setTimeout(list,180);
});
filters.addEventListener('change',event=>{if(event.target.tagName==='SELECT')void list();});
filters.addEventListener('submit',event=>{event.preventDefault();void list();});
filters.addEventListener('reset',()=>setTimeout(()=>{
  for(const sync of syncFilters)sync();
  void list();
},0));
$('more').onclick=()=>list(true);
$('moreSessions').onclick=()=>plays(true);

async function loadFilterOptions() {
  const dropdowns={maps:'map',authors:'author',tags:'label',mods:'mod'};
  try {
    const options=await get('/api/catalog/filters');
    for(const [key,name] of Object.entries(dropdowns)) {
      const select=filters.elements.namedItem(name);
      const values=[...new Map(options[key].map(value=>[value.trim().toLowerCase(),value.trim()])).values()].filter(Boolean);
      select.append(...values.sort((a,b)=>a.localeCompare(b)).map(value=>new Option(value,value)));
      select.disabled=false;
      syncFilters.push(searchableFilter(select));
    }
  } catch {
    for(const name of Object.values(dropdowns)) {
      filters.elements.namedItem(name).options[0].textContent='Options unavailable';
    }
  }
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

async function start() {
  if(!missionId) {
    await Promise.all([list(),loadFilterOptions(),showCatalogIssues()]);
    return;
  }
  $('catalog').hidden=true;
  try {
    const [mission,maps]=await Promise.all([
      get('/api/catalog/'+encodeURIComponent(missionId)),
      get('/api/catalog/maps').catch(()=>[])
    ]);
    mapNames=maps;
    $('detail').hidden=false;
    await showMission(mission);
  } catch(e) {
    $('status').textContent=e.message;
  }
}

function playerRange(m){const min=m.metadata?.minPlayers,max=m.maxPlayers;return min&&max&&min!==max?min+'\u2013'+max:max?String(max):min?min+'+':'\u2014';}

let access = {};
const api = '/api/mission-launch/' + encodeURIComponent(missionId);
const requestKey = 'mission-launch/' + missionId;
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
    $('loadAction').textContent = 'Load mission';
  }
});
function showLaunchProgress() {
  $('loadTitle').textContent = 'Mission launch';
  $('loadMessage').textContent = $('missionName').textContent;
  $('confirmLoad').hidden = true;
  $('dismissLoad').textContent = 'Close';
  if (!$('loadDialog').open) $('loadDialog').showModal();
  $('dismissLoad').focus();
}

async function showMods(m) {
  const metadata = m.metadata || {};
  const fallback = addonGroups(metadata).required;
  const coverage = metadata.addonCoverage === 'editorCapture'
    ? 'Includes mods recorded by the mission editor. The runtime list has not been reviewed.'
    : !metadata.requiredAddonIds?.length && !metadata.generated
      ? 'Only package and terrain dependencies are known for this mission.' : '';
  function render(workshop, status) {
    const mods = new Map(fallback.map(mod => [mod.id || mod.name.toLowerCase(), mod]));
    for (const mod of workshop)
      if (mod.name !== mod.id || !mods.has(mod.id)) mods.set(mod.id, mod);
    const items = [...mods.values()].sort((a,b) => a.name.localeCompare(b.name));
    $('requiredMods').replaceChildren(...items.map(addon => {
      const row = node('li');
      row.append(addon.id ? link(addon.name,'https://reforger.armaplatform.com/workshop/'+addon.id) : addon.name);
      return row;
    }));
    $('modsStatus').textContent = [coverage, status || (!items.length ? 'No mods listed for this mission.' : '')].filter(Boolean).join(' ');
  }
  render([], 'Checking Workshop dependencies…');
  try {
    const data=await get('/api/catalog/'+encodeURIComponent(m.id)+'/mods');
    render(data.mods, data.complete ? '' : 'Some Workshop dependencies could not be verified.');
  } catch { render([], 'Workshop dependencies are unavailable.'); }
}

async function showMission(m) {
  const meta = m.metadata || {};
  const title=m.displayName;
  const capacity=playerRange(m);
  document.title = title + ' — Global Conflicts';
  $('missionName').textContent = title;
  $('missionMeta').textContent = [mapName(meta,mapNames), m.author && 'By '+m.author,
    capacity !== '—' && capacity+' players', !m.available && (m.metadata?.missingScenarioIdentity?'Missing scenario ID':'Archived')].filter(Boolean).join(' · ');
  $('description').textContent = m.description;
  $('description').hidden = !m.description;
  const factions=missionFactions(meta);
  for(const label of summaryLabels(meta,[...(m.tags || []),meta.missionType])) {
    $('tags').append(node('span',label));
  }
  function facts(title,values,target=$('missionFacts')) {
    if(!values.length)return;
    const section=node('section'), list=node('ul');
    section.append(node('h2',title),list);
    for(const value of values){const item=node('li');item.append(value);list.append(item);}
    target.append(section);
  }
  facts('Factions',factions.map(key=>missionFactionName(key,meta)));
  facts('Placed assets',Object.entries(meta.generated?.assets || {}).filter(([,count])=>count>0)
    .map(([name,count])=>count+' × '+name.replaceAll('_',' ').toLowerCase()));
  void showMods(m);
  access = await get('/api/mission-launch/access').catch(()=>({}));
  const summary=showSummary();
  $('loadMission').hidden = !access.allowed;
  const unavailable = !m.available || !m.scenarioId || meta.missionType==='BROKEN';
  $('loadMission').disabled = unavailable;
  if(unavailable) $('loadMission').title = 'This mission is unavailable for launch.';
  if(access.allowed && access.configured!==false && !unavailable && (requestId=sessionStorage.getItem(requestKey))) {
    trackLaunch(true);
    $('launchStatus').textContent = 'Checking launch status…';
    showLaunchProgress();
    void monitor();
  }
  await Promise.all([plays(),summary]);
}

const playStates={running:'In progress',completed:'Completed',interrupted:'Interrupted',crashed:'Crashed'};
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

const states={queued:'Queued. Waiting for the GC Lobby launcher…',running:'Starting mission…',completed:'Mission loaded',failed:'Mission failed to load',cancelled:'Replaced by another launch'};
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
    finish(report.status);
    const entries=[[report.queuedAt,'Website queued the mission.'],
      [report.claimedAt,'Game host received the mission and began launch preparation.'],
      [report.planReadyAt,'GC Lobby verified the mission and its mod plan.'],
      [report.startupRequestedAt,'Server startup requested. Waiting for mission readiness.']];
    const log=$('launchLog');
    const lines=entries.filter(([time])=>time).map(([time,message])=>new Date(time).toLocaleTimeString()+' — '+message);
    lines.push(...(report.activity || []));
    if(report.finishedAt) lines.push(new Date(report.finishedAt).toLocaleTimeString()+' — '+(report.status==='completed'
      ? 'Server confirmed mission startup (PID '+report.processId+').'
      : report.detail || 'Launch failed. Check launcher.log on the game host.'));
    lines.forEach((line,i)=>{
      if(!log.children[i]) log.append(node('li',line));
      else if(log.children[i].textContent!==line) log.children[i].textContent=line;
    });
    while(log.children.length>lines.length) log.lastElementChild.remove();
    log.hidden=!log.childElementCount;
    if(report.status==='queued' && Date.now()-Date.parse(report.queuedAt)>30000)
      $('launchStatus').textContent=access.local?'Waiting for the local website worker. Run Launch.cmd on the Reforger host to start it.':'Still waiting for the game host. Check that the GC Lobby worker is running.';

  } catch { $('launchStatus').textContent='Reconnecting to launch status…'; }
  if(requestId)setTimeout(monitor,3000);
}
$('loadMission').onclick=()=>{
  if(trackingLaunch || resultPending) { showLaunchProgress(); return; }
  const offline=access.configured===false;
  $('loadTitle').textContent=offline?'Game host connection required':'Launch this mission on the GC server?';
  $('loadMessage').textContent = offline ? 'The website has no GC Lobby launcher configured.' :
    'Launching '+$('missionName').textContent+' will end any current session on the server.';
  $('dismissLoad').textContent=offline?'Close':'Cancel';
  $('launchStatus').textContent='';
  $('launchLog').hidden=true;
  $('confirmLoad').hidden=offline;
  $('loadDialog').returnValue=''; $('loadDialog').showModal(); };
$('confirmLoad').onclick=async()=>{
  if(trackingLaunch || access.configured===false)return;
  $('launchLog').replaceChildren(); $('launchLog').hidden=true;
  trackLaunch(true);
  $('launchStatus').textContent='Requesting launch…';
  showLaunchProgress();
  try {
    const session=await fetch('/api/auth/csrf',{cache:'no-store'});
    if(!session.ok)throw Error(session.status===401?'Sign in again to load a mission.':'Could not verify launch access.');
    const {token}=await session.json();
    requestId ||= crypto.randomUUID();
    sessionStorage.setItem(requestKey,requestId);
    const r=await fetch(api,{method:'POST',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':token},body:JSON.stringify({requestId})});
    if(!r.ok)throw Error(r.status===403?'Launch permission denied.':(await r.json().catch(()=>({}))).error || 'Could not request launch.');
    finish((await r.json()).status);
    if(requestId)monitor();
  } catch(e){ $('launchStatus').textContent=e.message; trackLaunch(false); }
};
start();
