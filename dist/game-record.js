import {factionName} from './faction-name.mjs';
import {slotLabel, leadershipStatLabels} from './mission-presentation.mjs?v=metadata-7';

const $ = id => document.getElementById(id);
const record = $('record');
const ownProfile = location.pathname === '/account/player';
const api = ownProfile ? '/api/account/game' : location.pathname.startsWith('/sessions') ? '/api/session-data/game' : '/api/admin/game';
const params = new URLSearchParams(location.search);
const enc = encodeURIComponent;
const playerUrl = identity => '/players?identity=' + enc(identity);
const sessionUrl = s => '/sessions/' + enc(s.serverId) + '/' + enc(s.sessionId);
const missionUrl = id => '/missions?id=' + enc(id);
const date = t => t == null ? 'Date unrecorded' : new Date(t * 1000).toLocaleString();
const number = n => n == null ? '—' : Number(n).toLocaleString(undefined,{maximumFractionDigits:1});
const duration = n => n == null ? '—' : n < 60 ? Math.floor(n) + ' sec' : (n >= 3600 ? Math.floor(n/3600) + ' hr ' : '') + Math.floor(n/60)%60 + ' min';
const groups = [
  ['Combat', {kills:'Player kills',aiKills:'AI kills',teamKills:'Team kills',deaths:'Deaths',deathsByPlayers:'Deaths to players',deathsByAI:'Deaths to AI',shots:'Shots fired',grenades:'Grenades'}],
  ['Time & movement',{playSeconds:'Play time',walkMetres:'Distance on foot',driveMetres:'Distance driven',pilotMetres:'Distance piloted',radioSecondsClientReported:'Radio time (client reported)'}],
  ['Teamwork',{bandagesOthers:'Teammates bandaged',...leadershipStatLabels}]
];
function el(tag,text){const e=document.createElement(tag);if(text!=null)e.textContent=text;return e;}
function link(text,href){const e=el('a',text);e.href=href;return e;}
function heading(title,sub){document.title=title+' · Global Conflicts';$('title').textContent=title;$('subtitle').textContent=sub;}
function section(title){const s=el('section');s.append(el('h2',title));record.append(s);return s;}
function row(parent,cells,tag='td'){const tr=el('tr');for(const item of cells){const cell=el(tag);cell.append(item instanceof Node?item:document.createTextNode(item??'—'));tr.append(cell);}parent.append(tr);return tr;}
function table(parent,labels){const wrap=el('div'),t=el('table'),thead=el('thead'),body=el('tbody');wrap.className='table-scroll';row(thead,labels,'th');t.append(thead,body);wrap.append(t);parent.append(wrap);return body;}
async function get(url){const r=await fetch(url,{cache:'no-store'});if(!r.ok)throw Error(r.status===404?'This record could not be found.':r.status===401?'Your sign-in expired. Reload to sign in.':'Could not load game records ('+r.status+').');return r.json();}
function cards(parent,values){const box=el('div');box.className='mission-stats';for(const [label,value] of values){const card=el('div');card.append(el('strong',value),el('span',label));box.append(card);}parent.append(box);}
function stats(parent,counters){
  const dl=el('dl');dl.className='mission-metadata';
  for(const [group,fields] of groups){const items=Object.entries(fields).filter(([k])=>counters?.[k]!=null);if(!items.length)continue;
    const block=el('div'),values=el('dd');block.append(el('dt',group),values);
    for(const [k,label] of items){const v=counters[k];values.append(el('span',label+' · '+(k.includes('Seconds')?duration(v):number(v)+(k.endsWith('Metres')?' m':''))));}dl.append(block);}
  if(dl.children.length)parent.append(dl);else parent.append(el('p','No counters recorded.'));
}
function assignments(details){return [...new Set((details?.assignments||[]).map(a=>[a.faction,a.groupName,a.role?slotLabel({prefab:a.role}):null].filter(Boolean).join(' / ')).filter(Boolean))].join(' · ');}
function breakdown(counters,details){
  const d=el('details');d.append(el('summary','Stats & roles'));stats(d,counters);
  const a=assignments(details);if(a)d.append(el('p',a));
  if(details?.roles?.length){const body=table(d,['Role','Time','Selections']);
    for(const role of details.roles)row(body,[slotLabel(role),duration(role.seconds),number(role.selections)]).cells[1].dataset.sort=role.seconds;
    GCTables.local(body.closest("table"),{label:"roles"});}
  return d;
}
async function paginate(parent,load,render,empty){
  const table=parent.querySelector('table'),more=el('button','Show more');
  parent.append(more);
  let cursor=null,pending=null,finished=false;
  function page(){
    if(pending || finished)return pending;
    more.disabled=true;
    pending=(async()=>{
      const data=await load(cursor);
      for(const item of data.items)render(item);
      if(cursor===null && !data.items.length)parent.append(el('p',empty));
      cursor=data.next;finished=cursor==null;more.hidden=finished;
    })().finally(()=>{more.disabled=false;pending=null;});
    return pending;
  }
  more.onclick=()=>page().catch(e=>{$('status').textContent=e.message;});
  GCTables.local(table,{label:parent.querySelector('h2')?.textContent.toLowerCase() || (parent.closest('.player-profile')?'records':'players'),
    prepare:async()=>{while(!finished && table.isConnected)await page();}});
  await page();
}
async function showPlayers(){
  heading('Players','Game profiles from recorded sessions.');
  const body=table(record,['Player','Recorded sessions']);
  const more=el('button','Show more'),notice=el('p');record.append(notice,more);
  let offset=0,version=0;
  const input=el('input');input.type='search';input.placeholder='Find a player';input.setAttribute('aria-label',input.placeholder);
  input.value=params.get('search')||'';record.prepend(input);
  const state=GCTables.controls(body.closest('table'),{keys:['name','sessions'],input,state:{sort:'name'},change:()=>load(true)});
  async function load(reset){
    const request=++version;
    if(reset){offset=0;body.replaceChildren();}
    more.disabled=true;
    try{
      const data=await get(api+'/players?'+new URLSearchParams({...state,offset}));
      if(request!==version)return;
      for(const p of data.players)row(body,[link(p.name||p.identity,playerUrl(p.identity)),number(p.sessions)]);
      offset=data.nextOffset;more.hidden=offset==null;notice.textContent=body.children.length?'':'No players found.';
    }catch(e){if(request===version)notice.textContent=e.message;}
    finally{if(request===version)more.disabled=false;}
  }
  more.onclick=()=>load(false);await load(true);
}
async function showSessions(){
  heading('Sessions','');$('subtitle').hidden=true;
  const fields=[['time','Time'],['mission','Mission name'],['map','Map'],['outcome','Outcome'],['duration','Duration']];
  let sort=fields.some(([key])=>key===params.get('sort'))?params.get('sort'):'time';
  let direction=params.get('direction')==='asc'?'asc':'desc',mine=params.get('mine')==='true',search=params.get('search')||'',cursor=null,version=0;
  const controls=el('div');controls.className='session-controls';
  const tabs=el('div');tabs.className='session-tabs';tabs.setAttribute('aria-label','Session scope');
  const all=el('button','All sessions'),my=el('button','My sessions');tabs.append(all,my);
  const form=el('form'),input=el('input'),apply=el('button','Search');input.type='search';input.maxLength=200;input.placeholder='Search mission, map or outcome';input.setAttribute('aria-label',input.placeholder);input.value=params.get('search')||'';
  form.append(input,apply);controls.append(tabs,form);record.append(controls);
  const notice=el('p');notice.className='muted';notice.hidden=true;record.append(notice);
  const body=table(record,['',...fields.map(([,label])=>label)]);
  body.parentElement.querySelector('th').setAttribute('aria-label','Playback');
  GCTables.controls(body.closest('table'),{keys:[null,...fields.map(([key])=>key)],input,state:{sort,direction},
    change:q=>{sort=q.sort;direction=q.direction;search=q.search;reload();}});
  const empty=el('p'),more=el('button','Show more');empty.hidden=true;more.hidden=true;record.append(empty,more);
  function draw(s){
    const m=s.metadata||{},name=s.missionName||m.missionName||'Untitled session',ids=s.recordingIds||[];
    let play;
    if(ids.length===1)play=link('▶','/playback?'+new URLSearchParams({server:s.serverId,recording:ids[0]}));
    else if(ids.length>1)play=link('▶',sessionUrl({...s,sessionId:s.missionId})+'#playback');
    else {play=el('button','▶');play.disabled=true;}
    play.className='session-play';play.title=ids.length?'Play '+name:'No replay telemetry has been indexed for this session.';play.setAttribute('aria-label',play.title);
    row(body,[play,link(date(s.startedAt),sessionUrl({...s,sessionId:s.missionId})),s.catalogId?link(name,missionUrl(s.catalogId)):name,s.map||'—',m.outcome||'—',duration(m.observedSeconds)]);
  }
  async function load(reset=false){
    const request=++version;
    if(reset){cursor=null;body.replaceChildren();empty.hidden=true;}
    more.disabled=true;more.hidden=true;$('status').textContent='Loading…';
    const query=new URLSearchParams({sort,direction,mine:String(mine),search,offset:String(cursor??0)});
    const address=new URLSearchParams(query);address.delete('offset');history.replaceState(null,'','/sessions?'+address);
    all.setAttribute('aria-pressed',String(!mine));my.setAttribute('aria-pressed',String(mine));
    notice.hidden=true;
    try{
      const [data,steam]=await Promise.all([get(api+'/sessions?'+query),mine?get('/api/account/steam'):Promise.resolve(null)]);
      if(request!==version)return;
      data.sessions.forEach(draw);cursor=data.nextOffset;more.hidden=cursor==null;
      empty.textContent=mine?'No matching sessions for your linked game account.':'No matching sessions.';empty.hidden=body.children.length!==0;
      if(steam && steam.connection.status!=='matched'){
        const messages={not_linked:'Link your Steam account to find your sessions.',awaiting_server:'Your Steam account is linked. Sessions will appear once a server confirms your game identity.',conflict:'Your game identity could not be matched uniquely. Check your linked account.'};
        notice.replaceChildren(document.createTextNode(messages[steam.connection.status]||'Your game identity is not matched yet.'),document.createTextNode(' '),link('Account settings','/account.html'));notice.hidden=false;
      }
      $('status').textContent='';
    }catch(error){if(request===version){$('status').textContent=error.message;more.hidden=cursor==null;}}
    finally{if(request===version)more.disabled=false;}
  }
  function reload(){void load(true);}
  all.onclick=()=>{mine=false;reload();};my.onclick=()=>{mine=true;reload();};
  more.onclick=()=>void load();await load(true);
}
async function showPlayer(identity){
  const p=await get(api+'/player?identity='+enc(identity));
  heading(p.name||identity,'');$('subtitle').hidden=true;
  record.classList.add('player-profile');
  if(p.accountName){const tags=el('div');tags.className='mission-tags';tags.append(el('span','Website account · '+p.accountName));record.append(tags);}
  cards(record,[['Sessions played',number(p.sessions)],['Player kills',number(p.totals.kills)],['Deaths',number(p.totals.deaths)],['Play time',duration(p.totals.playSeconds)]]);
  const tabs=el('div');tabs.className='session-tabs';record.append(tabs);
  const panels=[];
  function panel(label){
    const button=el('button',label),content=section(label);
    content.firstChild.className='visually-hidden';
    panels.push([button,content]);tabs.append(button);
    button.onclick=()=>{for(const [tab,view] of panels){view.hidden=tab!==button;tab.setAttribute('aria-pressed',String(tab===button));}};
    return content;
  }
  const overall=panel('Overall stats'),history=panel('Sessions played'),records=panel('Records');
  const roles=panel('Discord roles'),roleList=el('p','Loading roles…'),changed=el('small');
  roles.append(roleList,changed);
  let loadingRoles=false;
  async function refreshRoles(){
    if(loadingRoles||roles.hidden||document.hidden)return;
    loadingRoles=true;
    try{
      const data=await get(api+'/player/roles?identity='+enc(identity));
      const statuses={unlinked:'No linked Discord account.',not_member:'This player is outside the community Discord server.',unavailable:data.detail||'Discord roles are temporarily unavailable.'};
      roleList.textContent=statuses[data.status]??(data.roles.map(role=>role.name).join(' · ')||'No assigned roles.');
      changed.textContent=data.changedAt?'Last observed change · '+new Date(data.changedAt).toLocaleString():'';
    }catch(error){roleList.textContent=error.message;changed.textContent='';}
    finally{loadingRoles=false;}
  }
  panels.at(-1)[0].addEventListener('click',refreshRoles);
  document.addEventListener('visibilitychange',refreshRoles);
  setInterval(refreshRoles,20000);
  panels[0][0].click();
  const totals=table(overall,['Statistic','Category','Total']);
  for(const [group,fields] of groups){
    for(const [key,label] of Object.entries(fields)){
      const value=p.totals[key];if(value==null)continue;
      const tr=row(totals,[label,group,key.includes('Seconds')?duration(value):number(value)+(key.endsWith('Metres')?' m':'')]);
      tr.cells[2].dataset.sort=value;
    }
  }
  GCTables.local(totals.closest('table'),{label:'statistics'});
  if(!totals.rows.length)overall.append(el('p','No recorded statistics.'));
  const body=table(history,['Session','Mission','Player kills','Deaths','Play time','Performance']);
  const sessions=paginate(history,async cursor=>{const p=await get(api+'/player/sessions?'+new URLSearchParams({identity,offset:cursor??0}));return {items:p.sessions,next:p.nextOffset};},
    s=>{const tr=row(body,[ownProfile?date(s.startedAt):link(date(s.startedAt),sessionUrl(s)),s.catalogId?link(s.missionName,missionUrl(s.catalogId)):s.missionName,number(s.counters.kills),number(s.counters.deaths),duration(s.counters.playSeconds),breakdown(s.counters,s.details)]);tr.cells[0].dataset.sort=s.startedAt??'';tr.cells[4].dataset.sort=s.counters.playSeconds??'';},'No recorded sessions.');
  await Promise.all([sessions,playerRecords(records,identity)]);
}

async function playerRecords(panel,identity){
  const endpoint=api+'/player/records?identity='+enc(identity);
  const list=el('div');panel.append(list);
  async function refresh(){
    list.replaceChildren();
    const body=table(list,['Date','Type','Record','Added by']);
    await paginate(list,async cursor=>get(endpoint+(cursor?'&before='+cursor:'')),item=>{
      const stamp=new Date(item.createdAt);
      const labels={warning:'Warning',ban:'Ban record',note:'Note'};
      const tr=row(body,[stamp.toLocaleString(),item.adminOnly?'Admin-only note':labels[item.kind],item.message,item.author]);
      tr.cells[0].dataset.sort=stamp.getTime();
    },'No records.');
  }
  if(!ownProfile){
    const editor=el('details');editor.className='record-editor';
    editor.append(el('summary','Add record'));panel.prepend(editor);
    const form=el('form');
    const kind=el('select');
    for(const [key,label] of [['warning','Warning'],['ban','Ban record'],['note','Note']])kind.add(new Option(label,key));
    const kindLabel=el('label','Type');kind.id='recordType';kindLabel.htmlFor=kind.id;
    const message=el('textarea');message.required=true;message.maxLength=2000;message.rows=3;
    const messageLabel=el('label','Details');messageLabel.append(message);
    const privacy=el('label'),check=el('input');check.type='checkbox';
    privacy.append(check,' Admin-only note');privacy.hidden=true;
    const visibility=el('small','Visible to the player.');
    function update(){privacy.hidden=kind.value!=='note';if(privacy.hidden)check.checked=false;
      visibility.textContent=check.checked?'Visible to developers only.':kind.value==='ban'?'Visible to the player. Records a ban without changing access.':'Visible to the player.';}
    kind.onchange=check.onchange=update;
    const submit=el('button','Add record'),error=el('p');error.setAttribute('role','alert');
    form.append(kindLabel,kind,messageLabel,privacy,visibility,submit,error);editor.append(form);
    form.onsubmit=async event=>{
      event.preventDefault();if(submit.disabled)return;submit.disabled=true;error.textContent='';
      try {
        const csrf=await get('/api/auth/csrf');
        const response=await fetch(endpoint,{method:'POST',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':csrf.token},
          body:JSON.stringify({kind:kind.value,message:message.value,adminOnly:check.checked})});
        if(!response.ok)throw Error('Could not add this record.');
        form.reset();update();editor.open=false;
        await refresh();
      }catch(e){error.textContent=e.message;editor.open=true;}finally{submit.disabled=false;}
    };
  }
  await refresh();
}
async function showSession(server,id){
  const path='/api/session-data/missions/'+enc(server)+'/'+enc(id);
  const s=await get(api+'/sessions/'+enc(server)+'/'+enc(id)),summary=s.summary||{},meta=s.metadata||summary.streams?.history?.metadata||{};
  const knownProfiles=new Set(s.profileIdentities||[]);
  const person=(identity,name)=>knownProfiles.has(identity)?link(name||identity,playerUrl(identity)):(name||identity||'—');
  const name=s.missionName||meta.missionName||'Recorded session';
  heading(name+' · Session',[date(s.startedAt??meta.startedAt??summary.streams?.stats?.metadata?.startedAt),meta.serverName,meta.status,meta.outcome].filter(Boolean).join(' · '));
  if(s.catalogId)record.append(link('View mission: '+name,missionUrl(s.catalogId)));
  if(meta.description)record.append(el('p',meta.description));
  cards(record,[['Recorded players',number(s.recordedPlayers)],['Player kills',number(s.totals.kills)],['Deaths',number(s.totals.deaths)],['Session duration',duration(meta.observedSeconds)]]);
  if(meta.winningFactions?.length)record.append(el('p','Winning factions: '+meta.winningFactions.map(key=>factionName(meta.factions?.find(f=>f.key===key)?.name,key)).join(', ')));
  if(meta.commanders?.length){const leaders=el('p');leaders.append('Commanders: ');meta.commanders.forEach((c,i)=>{if(i)leaders.append(' · ');leaders.append(person(c.identity,c.name),c.faction?' ('+factionName(c.factionName || meta.factions?.find(f=>f.key===c.faction)?.name,c.faction)+')':'');});record.append(leaders);}
  const players=section('Players'),body=table(players,['Player','Team / squad / role','Player kills','Deaths','Play time','Performance']);
  await paginate(players,async after=>{const p=await get(path+'/players'+(after?'?after='+enc(after):''));return {items:p.players,next:p.nextAfter};},
    p=>row(body,[link(p.name||p.identity,playerUrl(p.identity)),assignments(p.details)||'—',number(p.counters.kills),number(p.counters.deaths),duration(p.counters.playSeconds),breakdown(p.counters,p.details)]),'No player stats recorded.');
  stats(section('Session totals'),s.totals);
  if(meta.phases?.length){const phases=section('Mission phases'),rows=table(phases,['Phase','Elapsed','Local time']);
    for(const phase of meta.phases){const tr=row(rows,[phase.phase,duration(phase.sessionSeconds),date(phase.at)]);tr.cells[1].dataset.sort=phase.sessionSeconds;tr.cells[2].dataset.sort=phase.at;}
    GCTables.local(rows.closest('table'),{label:'phases'});}
  if(summary.eventCount){
    const events=section('Session timeline'),rows=table(events,['Elapsed','Event','Player','Target']);

    await paginate(events,async cursor=>{const p=await get(path+'/events?afterSequence='+(cursor??0));return {items:p.events,next:p.nextAfterSequence};},
      e=>{row(rows,[duration(e.sessionSeconds),e.type,person(e.actor,e.actorName),person(e.target,e.targetName)]).cells[0].dataset.sort=e.sessionSeconds;},'No events recorded.');
  }
  if(summary.recordingIds?.length){const replays=section('Playback');replays.id='playback';for(const [i,r] of summary.recordingIds.entries())replays.append(link('Recording '+(i+1),'/playback?'+new URLSearchParams({server,recording:r})),document.createTextNode(' '));}
  else section('Playback').append(el('p','No replay telemetry has been indexed for this session. A recording link appears here once the server data is processed.'));
  const coverage=section('Recording coverage');for(const [key,v] of Object.entries(summary.streams||{}))coverage.append(el('p',key+' · '+(!v.available?'Not recorded':v.droppedRecords||v.allBatchesPresent===false||v.sourceComplete===false?'Partial data':v.closed?'Closed':'In progress')));
}
(async()=>{try{const path=location.pathname.replace(/\/$/,'');if(path==='/sessions'){await showSessions();return;}else if(path.startsWith('/sessions/')){const [, ,server,id]=path.split('/');await showSession(server,id);}else if(params.has('identity'))await showPlayer(params.get('identity'));else await showPlayers();$('status').textContent='';}catch(e){$('status').textContent=e.message;}})();
