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

let listVersion=0;
async function list(append=false){const version=++listVersion;$('more').disabled=true;$('status').textContent='Loading…';try{const q=new URLSearchParams({search:$('search').value,tag:$('tag').value,sort:catalogOrder.sort,direction:catalogOrder.direction,offset:append?next:0});const data=await get('/api/catalog?'+q);if(version!==listVersion)return;if(!append)$('missions').replaceChildren();for(const m of data.missions){const row=node('tr'),name=node('td');name.append(link(m.name,'/missions?id='+m.id),node('small',[...summaryLabels(m.metadata,m.tags),...(!m.available&&m.metadata?.kind!=='test'?[m.metadata?.missingScenarioIdentity?'Missing scenario ID':'Archived']:[])].join(' · ')));row.append(name,...[missionTypes[m.metadata?.missionType]||'—',mapName(m.metadata,mapNames)||'—',m.author||'—',playerRange(m),m.playCount,date(m.lastPlayedAt)].map(v=>node('td',v)));$('missions').append(row);}next=data.nextOffset;$('more').hidden=next==null;$('status').textContent=$('missions').children.length?'':'No missions found.';}catch(e){if(version===listVersion)$('status').textContent=e.message;}finally{if(version===listVersion)$('more').disabled=false;}}

async function start(){try{mapNames=await get('/api/catalog/maps').catch(()=>[]);if(missionId){
  $('catalog').hidden=true;
  $('recordsNav').hidden=true;
  const m=await get('/api/catalog/'+encodeURIComponent(missionId));
  $('detail').hidden=false;
  await showMission(m);
}else{await list();const data=await get('/api/catalog/status').catch(()=>null);if(!data){freshness.textContent='Update status unavailable.';return;}for(const tag of data.tags){const o=node('option',missionFactionName(tag, {}, tag.startsWith('#') ? 'Unknown faction' : tag));o.value=tag;$('tag').append(o);}const issues=data.sources.flatMap(s=>(s.issues||[]).map(i=>({...i,repository:s.repository})));if(issues.length){const details=node('details');details.append(node('summary',issues.length+' source file'+(issues.length===1?' needs':'s need')+' attention'));for(const issue of issues)details.append(node('p',issue.path+' · '+(issue.reason==='missing_scenario_identity'?'Missing .conf.meta: listed, launch unavailable':issue.retained?'Last valid version retained':'Missing or invalid mission header')));$('freshness').after(details);}const dates=data.sources.map(s=>s.succeededAt).filter(Boolean).sort();$('freshness').textContent=data.sources.some(s=>s.error)?'Update unavailable · showing the last successful import':data.sources.length>0&&data.sources.every(s=>s.branch==='local')?'Test mission library':dates.length?'Automatically updated · checked '+new Date(dates[0]).toLocaleString():'Waiting for the first automatic import';}}catch(e){$('status').textContent=e.message;}}

const catalogOrder=GCTables.controls($('missions').closest('table'),{keys:['name','type','map','author','players','plays','last'],input:$('search'),change:()=>list()});
$('tag').onchange=()=>list();
$('more').onclick=()=>list(true);$('moreSessions').onclick=()=>plays(true);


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
  // Some authors put the mode and slot range in the title. Keep both facts once.
  const prefix=/^([A-Z]+)\s*\((\d+)\s*[-–]\s*(\d+)\)\s+(.+)$/.exec(m.name);
  const hasRange=prefix && prefix[1]===meta.missionType && Number(prefix[3])===m.maxPlayers
    && (!meta.minPlayers || Number(prefix[2])===meta.minPlayers);
  const title=hasRange?prefix[4]:m.name;
  const capacity=hasRange?prefix[2]+'–'+prefix[3]:playerRange(m);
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
