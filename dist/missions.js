import {missionTypes, mapName, missionFactions, missionLabels, slotLabel} from './mission-presentation.mjs?v=metadata-6';
let mapNames=[];
const $=id=>document.getElementById(id);

const node=(tag,text)=>{const e=document.createElement(tag);if(text!=null)e.textContent=text;return e;};

const link=(text,url)=>{const a=node('a',text);a.href=url;return a;};

const date=value=>value?new Date(value*1000).toLocaleString(): '—';

async function get(url){const r=await fetch(url,{cache:'no-store'});if(!r.ok)throw Object.assign(Error(r.status===401?'Sign in to view session history.':r.status===403?'Session history and playback require the Developer role.':`Could not load data (${r.status}).`),{status:r.status});return r.json();}

let next=null,sessionNext=null,missionId=new URLSearchParams(location.search).get('id');

async function list(append=false){$('status').textContent='Loading…';try{const q=new URLSearchParams({search:$('search').value,tag:$('tag').value,offset:append?next:0});const data=await get('/api/catalog?'+q);if(!append)$('missions').replaceChildren();for(const m of data.missions){const row=node('tr'),name=node('td');name.append(link(m.name,'/missions?id='+m.id),node('small',[...missionLabels(m.metadata),...(!m.available&&m.metadata?.kind!=='test'?['Archived']:[])].join(' · ')));row.append(name,...[missionTypes[m.metadata?.missionType]||'—',mapName(m.metadata,mapNames)||'—',m.author||'—',playerRange(m),m.playCount,date(m.lastPlayedAt)].map(v=>node('td',v)));$('missions').append(row);}next=data.nextOffset;$('more').hidden=next==null;$('status').textContent=$('missions').children.length?'':'No missions found.';}catch(e){$('status').textContent=e.message;}}

async function start(){try{mapNames=await get('/api/catalog/maps').catch(()=>[]);if(missionId){
  $('catalog').hidden=true;
  $('recordsNav').hidden=true;
  $('detail').hidden=false;
  const m=await get('/api/catalog/'+encodeURIComponent(missionId));
  await showMission(m);
}else{await list();const data=await get('/api/catalog/status').catch(()=>null);if(!data){freshness.textContent='Update status unavailable.';return;}for(const tag of data.tags){const o=node('option',tag);o.value=tag;$('tag').append(o);}const issues=data.sources.flatMap(s=>(s.issues||[]).map(i=>({...i,repository:s.repository})));if(issues.length){const details=node('details');details.append(node('summary',issues.length+' source file'+(issues.length===1?' needs':'s need')+' attention'));for(const issue of issues)details.append(node('p',issue.path+' · '+(issue.retained?'Last valid version retained':'Missing or invalid mission header')));$('freshness').after(details);}const dates=data.sources.map(s=>s.succeededAt).filter(Boolean).sort();$('freshness').textContent=data.sources.some(s=>s.error)?'Update unavailable · showing the last successful import':data.sources.every(s=>s.branch==='local')?'Test mission library':dates.length?'Automatically updated · checked '+new Date(dates[0]).toLocaleString():'Waiting for the first automatic import';}}catch(e){$('status').textContent=e.message;}}

$('filters').onsubmit=e=>{e.preventDefault();list();};$('more').onclick=()=>list(true);$('moreSessions').onclick=()=>plays(true);


function playerRange(m){const min=m.metadata?.minPlayers,max=m.maxPlayers;return min&&max&&min!==max?min+'\u2013'+max:max?String(max):min?min+'+':'\u2014';}

let access = {};
const api = '/api/mission-launch/' + encodeURIComponent(missionId);
const requestKey = 'mission-launch/' + missionId;
let requestId = null;

async function showMission(m) {
  const meta = m.metadata || {};
  document.title = m.name + ' — Global Conflicts';
  $('missionName').textContent = m.name;
  $('missionMeta').textContent = [mapName(meta,mapNames), m.author && 'By '+m.author,
    playerRange(m) !== '—' && playerRange(m)+' players', !m.available && 'Archived'].filter(Boolean).join(' · ');
  $('description').textContent = m.description;
  $('description').hidden = !m.description;
  const tags = [...new Set([missionTypes[meta.missionType], ...(meta.tags || []), ...(m.tags || []).map(t=>missionTypes[t] || t)].filter(Boolean))];
  tags.forEach((tag,i) => (i<6 ? $('tags') : $('moreTags').lastElementChild).append(node('span',tag)));
  if(tags.length>6) {
    $('moreTags').firstElementChild.textContent = (tags.length-6)+' more tags';
    $('moreTags').hidden = false;
  }
  const body = $('detailsBody');
  if(meta.details) body.append(node('p',meta.details));
  for(const [label,values] of [['Factions',missionFactions(meta)],['Mods',meta.mods||[]]]) {
    if(values.length) body.append(node('h3',label), node('p',values.join(' · ')));
  }
  const slots=meta.generated?.playerSlots || [];
  if(slots.length) {
    const roster=node('details'), list=node('ul');
    roster.append(node('summary','Player slots ('+slots.length+')'),list);
    for(const s of slots) list.append(node('li',[s.group,slotLabel(s)].filter(Boolean).join(' · ')));
    body.append(roster);
  }
  if(meta.generated?.assets) {
    const assets=Object.entries(meta.generated.assets).map(([name,count])=>name.replaceAll('_',' ')+' × '+count);
    if(assets.length)body.append(node('h3','Placed assets'),node('p',assets.join(' · ')));
    for(const limitation of meta.generated.limitations||[])body.append(node('small',limitation));
  }
  if(meta.sourceKind!=='local' && m.repository)body.append(link('Mission source ↗','https://github.com/'+m.repository));
  $('missionContent').hidden = !body.children.length;
  access = await get('/api/mission-launch/access').catch(()=>({}));
  $('playStats').hidden = !access.records;
  $('loadMission').hidden = !(access.allowed && m.available && m.scenarioId && meta.missionType!=='BROKEN');
  $('loadMessage').textContent = 'The current session will end and '+m.name+' will load.';
  if(access.allowed && (requestId=sessionStorage.getItem(requestKey))) monitor();
  await plays();
}

async function plays(append=false) {
  const container=$('sessions'), more=$('moreSessions');
  more.disabled=true;
  try {
    const path=access.records ? '/api/admin/catalog/'+missionId+'/sessions' : '/api/catalog/'+missionId+'/plays';
    const data=await get(path+'?offset='+(append?sessionNext:0));
    if(!append) container.replaceChildren();
    for(const play of data.sessions || data.plays) {
      const row=node('div'); row.className='play-row';
      const when=play.startedAt ? date(play.startedAt) : 'Date unavailable';
      row.append(access.records ? link(when,'/sessions/'+play.serverId+'/'+play.missionId) : node('span',when));
      const seconds=play.seconds ?? play.metadata?.observedSeconds;
      row.append(node('span',play.running || play.metadata?.status==='running' ? 'In progress' : seconds!=null ? Math.round(seconds/60)+' min' : ''));
      container.append(row);
    }
    sessionNext=data.nextOffset;
    more.hidden=sessionNext==null;
    if(!container.children.length)container.textContent='No plays recorded yet.';
  } catch { $('status').textContent='Could not load plays.'; }
  finally { more.disabled=false; }
}

$('playStats').addEventListener('toggle', async () => {
  const stats=$('missionStats');
  if(!$('playStats').open || stats.children.length || stats.dataset.loading)return;
  stats.dataset.loading='true';
  try {
    const s=await get('/api/admin/catalog/'+missionId+'/statistics');
    stats.replaceChildren();
    for(const [name,value] of [['Sessions',s.sessions],['Players',s.players],['Playbacks',s.recordings],
      ['Player hours',s.playerSeconds==null?null:(s.playerSeconds/3600).toFixed(1)],['Kills',s.kills],['Deaths',s.deaths]]) {
      const item=node('div');item.append(node('strong',value??'—'),node('span',name));stats.append(item);
    }
  } catch {stats.textContent='Statistics unavailable.';}
  finally {delete stats.dataset.loading;}
});

const states={queued:'Queued for launch',running:'Starting mission…',completed:'Mission loaded',failed:'Mission failed to load',cancelled:'Replaced by another launch'};
function finish(status) {
  $('launchStatus').textContent=states[status];
  if(['completed','failed','cancelled'].includes(status)) {
    sessionStorage.removeItem(requestKey); requestId=null; $('loadMission').disabled=false;
  }
}
async function monitor() {
  $('loadMission').disabled=true;
  try {
    const r=await fetch(api+'/'+requestId,{cache:'no-store'});
    if(r.status===404) { $('launchStatus').textContent='Request not found. Try loading again.'; $('loadMission').disabled=false; return; }
    if(r.status===401 || r.status===403){$('launchStatus').textContent='Launch access expired.';$('loadMission').hidden=true;return;}
    if(!r.ok)throw Error();
    finish((await r.json()).status);
  } catch { $('launchStatus').textContent='Reconnecting to launch status…'; }
  if(requestId)setTimeout(monitor,3000);
}
$('loadMission').onclick=()=>{ $('loadDialog').returnValue=''; $('loadDialog').showModal(); };
$('loadDialog').addEventListener('close',async()=>{
  if($('loadDialog').returnValue!=='load')return;
  $('loadMission').disabled=true;
  $('launchStatus').textContent='Requesting launch…';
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
  } catch(e){ $('launchStatus').textContent=e.message; $('loadMission').disabled=false; }
});
start();
