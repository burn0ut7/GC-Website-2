import {eventSummary, elapsed} from './session-events.mjs?v=admin-player-names';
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
  const d=el('details');d.append(el('summary','Stats & roles'));playerStats(d,counters,details);
  return d;
}
function playerStats(d,counters,details){
  stats(d,counters);
  const a=assignments(details);if(a)d.append(el('p',a));
  if(details?.roles?.length){const body=table(d,['Role','Time','Selections']);
    for(const role of details.roles)row(body,[slotLabel(role),duration(role.seconds),number(role.selections)]).cells[1].dataset.sort=role.seconds;
    GCTables.local(body.closest("table"),{label:"roles"});}
}
async function paginate(parent,load,render,empty,options={}){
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
  const controls=GCTables.local(table,{...options,label:parent.closest('section')?.querySelector('h2')?.textContent.toLowerCase() || (parent.closest('.player-profile')?'records':'players'),
    prepare:async()=>{while(!finished && table.isConnected)await page();}});
  await page();
  if(options.input?.value && table.isConnected)await controls.refresh();
}
function communityStatus({status:value,linked,statusColor}){
  const badge=el('span',value);
  badge.className='community-status';
  badge.dataset.status=value;
  if(value==='Arma GM' && Number.isInteger(statusColor) && statusColor>0 && statusColor<=0xffffff)
    badge.style.color='#'+statusColor.toString(16).padStart(6,'0');
  if(value==='New Guy')badge.title=linked?'No Member, Voter or Arma GM role on Discord.':'No verified Discord link. See Discord roles on the player profile.';
  return badge;
}
function timeFilters(parent,directory,change){
  const controls=$('timeFilters').content.firstElementChild.cloneNode(true);
  const [period,from,through,status]=controls.querySelectorAll('select,input');
  const key=directory?'players-period':'profile-period';
  const localDay=d=>[d.getFullYear(),String(d.getMonth()+1).padStart(2,'0'),String(d.getDate()).padStart(2,'0')].join('-');
  const now=new Date(),start=new Date(now);
  start.setDate(start.getDate()-29);
  let saved={};
  try{saved=JSON.parse(localStorage.getItem(key))||{};}catch{}
  period.value=(directory&&params.get('period'))||saved.period||(directory?'all':'30');
  if(!period.value)period.value='all';
  from.value=(directory&&params.get('from'))||saved.from||localDay(start);
  through.value=(directory&&params.get('through'))||saved.through||localDay(now);
  status.parentElement.hidden=!directory;
  if(directory)status.value=params.get('status')||'';
  function sync(){
    from.parentElement.hidden=through.parentElement.hidden=period.value!=='custom';
    through.min=from.value;
    from.max=through.value;
    try{localStorage.setItem(key,JSON.stringify({period:period.value,from:from.value,through:through.value}));}catch{}
  }
  controls.onchange=()=>{sync();change();};
  sync();parent.append(controls);
  return (query,address)=>{
    if(period.value!=='all')address?.set('period',period.value);
    if(status.value){query.set('status',status.value);address?.set('status',status.value);}
    if(period.value==='custom'){
      if(!from.value||!through.value||from.value>through.value)throw Error('Choose a valid start and end date.');
      const end=new Date(through.value+'T00:00:00');
      end.setDate(end.getDate()+1);
      query.set('since',new Date(from.value+'T00:00:00').getTime()/1000);
      query.set('before',end.getTime()/1000);
      address?.set('from',from.value);address?.set('through',through.value);
    }else if(period.value==='year')query.set('since',new Date(new Date().getFullYear(),0,1).getTime()/1000);
    else if(period.value!=='all')query.set('since',Math.floor(Date.now()/1000)-Number(period.value)*86400);
  };
}
function recentPlay(identity,box){
  let pending=false,updated=0;
  return async function refresh(){
    if(box.hidden||document.hidden||pending||Date.now()-updated<60000)return;
    pending=true;
    try{
      const since=Math.floor(Date.now()/1000)-30*86400;
      const data=await get(api+'/participation?'+new URLSearchParams({identity,since}));
      const player=data.players[0];
      if(!player)throw Error('No recorded playtime.');
      const title=el('div');
      title.append(el('strong','Last 30 days'),communityStatus(player));
      const stats=el('dl');
      for(const [label,value] of [['Time played',duration(player.playSeconds)],
          ['Eligible time',duration(player.votingSeconds)],['Missions played',number(player.sessions)]]){
        const item=el('div');
        item.append(el('dt',label),el('dd',value));stats.append(item);
      }
      box.replaceChildren(title,stats);
      updated=Date.now();
    }catch{
      const retry=el('button','Retry');
      retry.type='button';retry.onclick=refresh;
      box.replaceChildren(el('span','Last 30 days unavailable'),retry);
    }finally{pending=false;}
  };
}
function participationProfile(view,identity){
  const community=el('div'),summary=el('div'),feedback=el('p');
  summary.className='participation-totals';
  community.className='participation-status';feedback.setAttribute('role','status');
  view.append(community,el('h3','Playtime'));
  const filters=timeFilters(view,false,load);
  view.append(summary,feedback);
  const hint=el('small','Voter time includes briefing, gameplay and post-game. Member time counts gameplay only. Both require an assignment on a dedicated server with at least three connected players. Current mission reflects the latest server report.');
  view.append(hint);
  let version=0;
  async function load(){
    const request=++version;
    feedback.textContent='Loading playtime...';
    try{
      const query=new URLSearchParams({identity});
      filters(query);
      const data=await get(api+'/participation?'+query);
      if(request!==version)return;
      const p=data.players[0];
      if(!p)throw Error('No recorded playtime.');
      community.replaceChildren();
      const title=el('h3','Community status ');
      title.append(communityStatus(p));community.append(title);
      if(p.status==='New Guy'){
        community.append(el('p',p.linked?'Earn Member with 20 eligible hours.':'Link Steam and Discord to receive roles.'));
      }else if(p.status==='Unknown')community.append(el('p','Discord status is temporarily unavailable.'));
      function progress(label,value,goal,detail){
        const group=el('div'),bar=el('progress');
        bar.max=goal;bar.value=Math.min(value,goal);bar.setAttribute('aria-label',label);
        group.append(el('strong',label),el('span',duration(value)+' / '+duration(goal)),bar,el('small',detail));
        community.append(group);
      }
      if(p.status==='New Guy')progress('Member',p.lifetimeEligible,72000,'Lifetime eligible time');
      if(p.status==='New Guy'){
        const locked=el('p','Voting unlocks with Member. Eligible time in the last 30 days · '+duration(p.votingSeconds));
        locked.className='muted';community.append(locked);
      }else if(p.status==='Unknown')community.append(el('p','Eligible time in the last 30 days · '+duration(p.votingSeconds)));
      else progress('Voter',p.votingSeconds,10800,'Eligible time in the last 30 days · Requires Member');
      summary.replaceChildren();
      cards(summary,[['Total time',duration(p.playSeconds)],
        ['Missions played',number(p.sessions)],['Current mission',duration(p.currentSeconds)]]);
      feedback.textContent='';
    }catch(e){if(request===version){summary.replaceChildren();feedback.textContent=e.message;}}
  }
  return load;
}
async function showPlayers(){
  heading('Player stats','');$('subtitle').hidden=true;
  const panel=el('div');panel.id='player-directory';panel.className='mission-catalog-panel session-catalog';record.append(panel);
  const form=$('playerFilters').content.firstElementChild.cloneNode(true);
  const search=form.elements.search;
  search.value=params.get('search')||'';
  const kilometres=n=>n==null?'—':number(n/1000);
  const compactTime=n=>n==null?'—':n<60?Math.floor(n)+'s':(n>=3600?Math.floor(n/3600)+'h ':'')+Math.floor(n/60)%60+'m';
  const fields=[
    ['name','Player',p=>link(p.name||p.identity,playerUrl(p.identity))],
    ['status','Status',communityStatus],
    ['playSeconds','Total time',p=>compactTime(p.playSeconds)],
    ['votingSeconds','Eligible · 30 days',p=>compactTime(p.votingSeconds)],['sessions','Missions played'],
    ['leaderMissions',leadershipStatLabels.leaderMissions],['kills','Kills'],['deaths','Deaths'],
    ['shots','Shots fired'],['grenades','Grenades'],['bandagesOthers','Bandages'],
    ['walkMetres','On foot (km)',p=>kilometres(p.walkMetres)],['driveMetres','Driven (km)',p=>kilometres(p.driveMetres)],
    ['lastSeen','Last played',p=>p.lastSeen==null?'—':new Date(p.lastSeen*1000).toLocaleDateString()]];
  const keys=fields.map(([key])=>key);
  const requested=params.get('sort')==='aiKills'?'kills':params.get('sort');
  const sort=keys.includes(requested)?requested:'playSeconds';
  const direction=params.get('direction')==='asc'?'asc':'desc';
  panel.append(form);
  const filters=timeFilters(form,true,()=>load(0));
  form.classList.add('participation-search');
  const hint=el('p','The Voter role requires Member and 3 eligible hours in the last 30 days. Changing the period only affects mission statistics and total time.');
  hint.className='participation-hint';panel.append(hint);
  const body=table(panel,fields.map(([,label])=>label));
  const heads=body.closest('table').tHead.rows[0].cells;
  heads[keys.indexOf('leaderMissions')].title='Missions in which the player led a group (once per play)';
  heads[keys.indexOf('bandagesOthers')].title='Teammates bandaged';
  const pager=$('playerPager').content.firstElementChild.cloneNode(true);
  const size=pager.querySelector('select'),range=pager.querySelector('[role=status]');
  const [previous,next]=pager.querySelectorAll('button');
  const retry=el('button','Retry');retry.hidden=true;
  panel.append(pager,retry);
  const state=GCTables.controls(body.closest('table'),{keys,input:search,state:{sort,direction},change:()=>load(0)});
  let version=0,offset=0;
  async function load(start,refresh=0){
    const request=++version,pageSize=Number(size.value);
    const address=new URLSearchParams();
    if(search.value.trim())address.set('search',search.value.trim());
    if(state.sort!=='playSeconds')address.set('sort',state.sort);
    if(state.direction!=='desc')address.set('direction',state.direction);

    const query=new URLSearchParams({search:search.value.trim(),sort:state.sort,direction:state.direction,offset:start,pageSize});
    previous.disabled=next.disabled=true;retry.hidden=true;
    range.textContent='Loading…';
    try{
      filters(query,address);
      window.history.replaceState(null,'','/players'+(address.size?'?'+address:''));
      const data=await get(api+'/players?'+query);
      if(request!==version)return;
      if(start && start>=data.total)return load(Math.max(0,Math.ceil(data.total/pageSize)-1)*pageSize);
      offset=start;
      body.replaceChildren();
      for(const p of data.players){
        row(body,fields.map(([key,,render])=>render?render(p):number(p[key])));
      }
      const end=offset+data.players.length;
      range.textContent=data.total?number(offset+1)+'–'+number(end)+' of '+number(data.total):'0 of 0';
      if(!end)row(body,[search.value.trim()?'No matching players.':'No players recorded.']).cells[0].colSpan=fields.length;
      previous.disabled=offset===0;next.disabled=data.nextOffset==null;
      if(data.refreshPending && refresh<25){
        range.textContent+=' · Updating Discord statuses…';
        setTimeout(()=>{if(request===version && panel.isConnected && !document.hidden)load(start,refresh+1);},1200);
      }
    }catch(e){
      if(request!==version)return;
      body.replaceChildren();range.textContent=e.message;retry.hidden=false;retry.onclick=()=>load(start);
    }
  }
  previous.onclick=()=>load(Math.max(0,offset-Number(size.value)));
  next.onclick=()=>load(offset+Number(size.value));
  size.onchange=()=>load(0);
  await load(0);
}
function sessionOutcome(meta,status){
  const winners=(meta.winningFactions||[]).map(key=>{
    const name=meta.factions?.find(faction=>faction.key===key)?.name;
    return factionName(name,key);
  });
  if(winners.length)return [winners.length===1?'Winning team':'Winning teams',winners.join(' & ')];
  if(status==='idle' && (!meta.outcome||meta.outcome==='unknown'))return ['Outcome','Unrecorded'];
  if(status==='incomplete' && (!meta.outcome||meta.outcome==='unknown'))return ['Outcome','Incomplete'];
  if((!meta.outcome||meta.outcome==='unknown')&&(status==='running'||meta.status==='running'||meta.status==='pregame'))return ['Outcome','Pending'];
  const labels={draw:'Draw',failed:'Mission failed',failure:'Mission failed',defeat:'Defeat',complete:'Mission complete',victory:'Victory (winner unrecorded)',unknown:'Outcome unrecorded'};
  return ['Outcome',labels[meta.outcome]||meta.outcome||'Outcome unrecorded'];
}
async function showSessions(){
  heading('Play History','');$('subtitle').hidden=true;
  const fields=[['mission','Mission'],['time','Played'],['map','Map'],['players','Players'],['duration','Duration'],['outcome','Outcome']];
  let sort=fields.some(([key])=>key===params.get('sort'))?params.get('sort'):'time';
  let direction=params.get('direction')==='asc'?'asc':'desc',mine=params.get('mine')==='true',cursor=null,version=0;
  const controls=el('div');controls.className='session-scope';
  const tabs=el('div');tabs.className='session-tabs';tabs.setAttribute('role','group');tabs.setAttribute('aria-label','Play history scope');
  const all=el('button','All plays'),my=el('button','My plays');tabs.append(all,my);
  controls.append(tabs);record.append(controls);
  const panel=el('div');panel.className='mission-catalog-panel session-catalog';record.append(panel);
  const form=$('sessionFilters').content.firstElementChild.cloneNode(true);
  panel.append(form);
  const {search:input,period,status,replay}=form.elements;
  input.value=params.get('search')||'';
  for(const select of [period,status,replay]){
    const value=params.get(select.name);
    if([...select.options].some(option=>option.value===value))select.value=value;
    select.onchange=()=>reload();
  }
  const notice=el('p');notice.className='muted';notice.hidden=true;panel.append(notice,$('status'));
  const [manage,signedIn]=await Promise.all([canManageSessions(),fetch('/api/me',{cache:'no-store'}).then(r=>r.ok).catch(()=>false)]);
  if(!signedIn){my.remove();mine=false;}
  let editing=false;
  const body=table(panel,[...fields.map(([,label])=>label),'Replay',...(manage?['Manage']:[])]);
  const manageHead=body.closest('table').tHead.rows[0].lastElementChild;
  const toggle=el('button','Manage records');
  if(manage){
    toggle.setAttribute('aria-pressed','false');controls.append(toggle);manageHead.hidden=true;
    toggle.onclick=()=>{editing=!editing;toggle.setAttribute('aria-pressed',String(editing));manageHead.hidden=!editing;
      for(const tr of body.rows)tr.lastElementChild.hidden=!editing;};
  }
  GCTables.controls(body.closest('table'),{keys:[...fields.map(([key])=>key),null,null],input,state:{sort,direction},
    change:q=>{sort=q.sort;direction=q.direction;reload();}});
  const clear=form.querySelector('[type=reset]');
  form.onreset=e=>{
    e.preventDefault();
    input.value=period.value=status.value=replay.value='';
    reload();input.focus();
  };
  const more=el('button','Show more');more.hidden=true;panel.append(more);
  const statusLabels={running:'In progress',completed:'Completed',idle:'Last seen empty',incomplete:'Incomplete',interrupted:'Interrupted',crashed:'Crashed',recorded:'Recorded'};
  const sessionRows=new Map(), deletedSessions=new Set();
  function updateCount(){
    const count=body.rows.length;
    $('status').textContent=count||cursor!=null?count+' play'+(count===1?'':'s')+(cursor!=null?' shown':''):
      (mine?'No matching plays for your linked game account.':'No matching plays.');
  }
  function removeSession(key){
    deletedSessions.add(key);
    const tr=sessionRows.get(key);
    if(!tr)return;
    const focused=tr.contains(document.activeElement);
    const next=tr.nextElementSibling||tr.previousElementSibling;
    tr.remove();sessionRows.delete(key);
    if(focused)(next?.querySelector('.delete-session')||toggle)?.focus({preventScroll:true});
    if(cursor!=null){
      cursor=body.rows.length;
      // An outstanding page used the offset from before this deletion.
      if(more.disabled){void load();return;}
    }
    updateCount();
  }
  function draw(s){
    const key=s.serverId+'/'+s.missionId;
    if(deletedSessions.has(key)||sessionRows.has(key))return;
    const m=s.metadata||{},name=s.missionName||m.missionName||'Untitled mission',ids=s.recordingIds||[];
    let play;
    if(ids.length===1)play=link('▶','/playback?'+new URLSearchParams({server:s.serverId,recording:ids[0]}));
    else if(ids.length>1)play=link('▶',sessionUrl({...s,sessionId:s.missionId})+'#playback');
    else {play=el('button','▶');play.disabled=true;}
    play.className='session-play';play.title=ids.length?'Play '+name:'No replay telemetry has been indexed for this play.';play.setAttribute('aria-label',play.title);
    const title=el('div');title.append(link(name,sessionUrl({...s,sessionId:s.missionId})));
    const details=el('small',statusLabels[s.status]||s.status);
    if(s.catalogId){
      if(details.textContent)details.append(' · ');
      details.append(link('Mission details',missionUrl(s.catalogId)));
    }
    if(details.textContent)title.append(details);
    let played='Date unrecorded';
    if(s.startedAt!=null){
      const start=new Date(s.startedAt*1000),today=start.toDateString()===new Date().toDateString();
      played=(today?'Today':start.toLocaleDateString(undefined,{month:'short',day:'numeric',year:'numeric'}))+' · '+start.toLocaleTimeString(undefined,{hour:'numeric',minute:'2-digit'});
    }
    const [outcomeLabel,outcomeValue]=sessionOutcome(m,s.status);
    const result=el('div');
    if(outcomeLabel==='Outcome')result.textContent=outcomeValue;
    else result.append(el('small',outcomeLabel),el('strong',outcomeValue));
    const tr=row(body,[title,played,s.map||'—',number(s.recordedPlayers),duration(m.observedSeconds),result,play]);
    sessionRows.set(key,tr);
    if(manage){const cell=tr.insertCell();cell.hidden=!editing;cell.append(link('Edit play record',sessionUrl({...s,sessionId:s.missionId})+'#edit'),' ',deleteControl(s.serverId,s.missionId,name,s.startedAt,()=>removeSession(key)));}
  }
  async function load(reset=false){
    const request=++version;
    if(reset){cursor=null;sessionRows.clear();body.replaceChildren();}
    more.disabled=true;more.hidden=true;$('status').textContent='Loading…';
    const address=new URLSearchParams();
    if(mine)address.set('mine','true');
    if(sort!=='time'||direction!=='desc'){address.set('sort',sort);address.set('direction',direction);}
    if(input.value.trim())address.set('search',input.value.trim());
    for(const select of [period,status,replay])if(select.value)address.set(select.name,select.value);
    clear.disabled=!(input.value||period.value||status.value||replay.value);
    history.replaceState(null,'','/sessions'+(address.size?'?'+address:''));
    const query=new URLSearchParams(address);
    query.delete('period');
    if(period.value){
      const start=new Date();start.setHours(0,0,0,0);
      const end=new Date(start);end.setDate(end.getDate()+1);
      start.setDate(start.getDate()-({today:0,week:6,month:29}[period.value]));
      query.set('since',start.getTime()/1000);query.set('before',end.getTime()/1000);
    }
    query.set('offset',cursor??0);
    all.setAttribute('aria-pressed',String(!mine));my.setAttribute('aria-pressed',String(mine));
    notice.hidden=true;
    try{
      const [data,steam]=await Promise.all([get(api+'/sessions?'+query),mine?get('/api/account/steam'):Promise.resolve(null)]);
      if(request!==version)return;
      data.sessions.forEach(draw);cursor=data.nextOffset==null?null:body.rows.length;more.hidden=cursor==null;
      updateCount();
      if(steam && steam.connection.status!=='matched'){
        const messages={not_linked:'Link your Steam account to find your plays.',awaiting_server:'Your Steam account is linked. Your plays will appear once a server confirms your game identity.',conflict:'Your game identity could not be matched uniquely. Check your linked account.'};
        notice.replaceChildren(document.createTextNode(messages[steam.connection.status]||'Your game identity is not matched yet.'),document.createTextNode(' '),link('Connected accounts','/account.html#connections'));notice.hidden=false;
      }
    }catch(error){if(request===version){$('status').textContent=error.message;more.hidden=cursor==null;}}
    finally{if(request===version)more.disabled=false;}
  }
  function reload(){void load(true);}
  all.onclick=()=>{mine=false;reload();};my.onclick=()=>{mine=true;reload();};
  more.onclick=()=>void load();await load(true);
}
function profileTable(parent,columns,label,keys){
  const panel=el('div');panel.className='mission-catalog-panel profile-table';parent.append(panel);
  const body=table(panel,columns),pager=$('playerPager').content.firstElementChild.cloneNode(true);
  pager.setAttribute('aria-label',label+' pages');
  pager.querySelector('label').firstChild.textContent='Rows per page ';
  panel.append(pager);
  const controls=GCTables.local(body.closest('table'),{label,keys,pager});
  return {body,panel,refresh:controls.refresh};
}

async function loadProfileRows(container,columns,label,load,render,empty,keys){
  const status=el('p','Loading…');status.setAttribute('role','status');container.append(status);
  const grid=profileTable(container,columns,label,keys);grid.panel.hidden=true;
  let cursor=null;
  do{
    const page=await load(cursor);
    for(const item of page.items)render(grid.body,item);
    cursor=page.next;
  }while(cursor!=null);
  status.textContent=grid.body.rows.length?'':empty;
  status.hidden=!!grid.body.rows.length;
  await grid.refresh();grid.panel.hidden=false;
}

async function showPlayer(identity){
  const p=await get(api+'/player?identity='+enc(identity));
  heading(p.name||identity,'');$('subtitle').hidden=true;
  record.classList.add('player-profile');
  if(!ownProfile)record.append(link('All player stats','/players'));
  if(p.accountName){const tags=el('div');tags.className='mission-tags';tags.append(el('span','Website account · '+p.accountName));record.append(tags);}
  const recent=el('div','Loading the last 30 days…');
  recent.className='recent-play';recent.setAttribute('role','group');recent.setAttribute('aria-label','Last 30 days');
  record.append(recent);
  const refreshRecent=recentPlay(identity,recent);
  const {kills,aiKills,deaths,playSeconds}=p.totals;
  const totalKills=kills==null && aiKills==null?null:(kills??0)+(aiKills??0);
  cards(record,[['Missions played',number(p.sessions)],['All-time playtime',duration(playSeconds)],['Kills',number(totalKills)],['Deaths',number(deaths)]]);
  const tabs=el('div');tabs.className='session-tabs';tabs.setAttribute('role','group');tabs.setAttribute('aria-label','Player profile');record.append(tabs);
  const panels=[];
  function panel(label){
    const button=el('button',label),content=section(label);
    content.firstChild.className='visually-hidden';
    panels.push([button,content]);tabs.append(button);
    button.onclick=()=>{for(const [tab,view] of panels){view.hidden=tab!==button;tab.setAttribute('aria-pressed',String(tab===button));}};
    return content;
  }
  const overall=panel('Overall stats'),history=panel('Missions played'),records=panel('Records');
  if(ownProfile){
    void get('/api/mission-launch/access').then(access=>{
      if(access.records)history.querySelector('h2').after(link('Browse my play history','/sessions?mine=true'));
    }).catch(()=>{});
  }
  const roles=panel('Discord roles'),roleList=el('p','Loading roles…'),changed=el('small');
  roles.append(roleList,changed);
  let loadingRoles=false,roleGrid=null,roleSnapshot=null;
  const roleTable=el('div');roles.append(roleTable);
  async function refreshRoles(){
    if(loadingRoles||roles.hidden||document.hidden)return;
    loadingRoles=true;
    try{
      const data=await get(api+'/player/roles?identity='+enc(identity));
      const statuses={unlinked:data.detail||'No linked Discord account.',not_member:'This player is outside the community Discord server.',unavailable:data.detail||'Discord roles are temporarily unavailable.'};
      const assigned=data.roles||[],message=statuses[data.status]??(assigned.length?'':'No assigned roles.');
      roleList.textContent=message;roleList.hidden=!message;roleTable.hidden=!!message;
      if(!message){
        roleGrid??=profileTable(roleTable,['Role'],'roles');
        const names=JSON.stringify(assigned.map(role=>role.name));
        if(names!==roleSnapshot){
          roleGrid.body.replaceChildren();
          for(const role of assigned)row(roleGrid.body,[role.name]);
          await roleGrid.refresh();roleSnapshot=names;
        }
      }
      changed.textContent=data.changedAt?'Last observed change · '+new Date(data.changedAt).toLocaleString():'';
    }catch(error){roleList.hidden=false;roleList.textContent=error.message;roleTable.hidden=true;changed.textContent='';}
    finally{loadingRoles=false;}
  }
  panels.at(-1)[0].addEventListener('click',refreshRoles);
  document.addEventListener('visibilitychange',refreshRoles);
  setInterval(refreshRoles,20000);
  const participation=panel('Participation'),participationTab=panels.at(-1)[0];
  const refreshParticipation=participationProfile(participation,identity);
  participationTab.addEventListener('click',refreshParticipation);
  const media=panel('Media'),mediaTab=panels.at(-1)[0];
  mediaTab.addEventListener('click',async()=>{
    if(media.dataset.ready)return;
    media.dataset.ready='true';
    const container=el('div');media.append(container);
    try{
      const {creatorId}=await get(api+'/player/media?identity='+enc(identity));
      if(!creatorId){container.textContent='No media';return;}
      const {preview}=await import('./media-gallery.mjs');
      await preview(container,{creator:creatorId},true);
    }catch{container.remove();delete media.dataset.ready;$('status').textContent='Media unavailable.';}
  });
  const lifetime=record.querySelector('.mission-stats');
  for(const [tab] of panels)tab.addEventListener('click',()=>{
    lifetime.hidden=tab===participationTab;
    recent.hidden=tab===participationTab;
    void refreshRecent();
  });
  document.addEventListener('visibilitychange',refreshRecent);
  setInterval(()=>{
    if(document.hidden)return;
    if(participation.hidden)void refreshRecent();
    else void refreshParticipation();
  },60000);
  const statsGrid=profileTable(overall,['Statistic','Category','Total'],'statistics');
  const totals=statsGrid.body;
  for(const [group,fields] of groups){
    for(const [key,label] of Object.entries(fields)){
      const value=p.totals[key];if(value==null)continue;
      const tr=row(totals,[label,group,key.includes('Seconds')?duration(value):number(value)+(key.endsWith('Metres')?' m':'')]);
      tr.cells[2].dataset.sort=value;
    }
  }
  await statsGrid.refresh();
  if(!totals.rows.length)overall.append(el('p','No recorded statistics.'));
  async function sessions(view){
    await loadProfileRows(view,['Played','Mission','Player kills','AI kills','Deaths','Play time','Performance'],'Missions played',
      async offset=>{const data=await get(api+'/player/sessions?'+new URLSearchParams({identity,offset:offset??0}));return {items:data.sessions,next:data.nextOffset};},
      (body,s)=>{
        const tr=row(body,[ownProfile?date(s.startedAt):link(date(s.startedAt),sessionUrl(s)),s.catalogId?link(s.missionName,missionUrl(s.catalogId)):s.missionName,number(s.counters.kills),number(s.counters.aiKills),number(s.counters.deaths),duration(s.counters.playSeconds),breakdown(s.counters,s.details)]);
        tr.cells[0].dataset.sort=s.startedAt??'';tr.cells[5].dataset.sort=s.counters.playSeconds??'';
      },'No missions played.',['date','mission','kills','aiKills','deaths','playSeconds',null]);
  }
  for(const [index,load] of [[1,sessions],[2,view=>playerRecords(view,identity)]]){
    const [button,view]=panels[index];let started=false;
    button.addEventListener('click',async()=>{
      if(started)return;
      started=true;
      const container=el('div');view.append(container);
      try{await load(container);}
      catch(error){container.remove();started=false;$('status').textContent=error.message;}
    });
  }
  if(location.hash==='#participation')participationTab.click();
  else if(location.hash==='#media')mediaTab.click();
  else panels[location.hash==='#sessions'?1:0][0].click();
}

async function playerRecords(panel,identity){
  const endpoint=api+'/player/records?identity='+enc(identity);
  const list=el('div');panel.append(list);
  async function refresh(){
    list.replaceChildren();
    await loadProfileRows(list,['Date','Type','Record','Added by'],'records',async cursor=>get(endpoint+(cursor?'&before='+cursor:'')),(body,item)=>{
      const stamp=new Date(item.createdAt);
      const labels={warning:'Warning',ban:'Ban record',note:'Note'};
      const tr=row(body,[stamp.toLocaleString(),item.adminOnly?'Staff-only note':labels[item.kind],item.message,item.author]);
      tr.cells[0].dataset.sort=stamp.getTime();
    },'No records.');
  }
  if(!ownProfile&&document.body.dataset.write==='true'){
    const editor=el('details');editor.className='record-editor';
    editor.append(el('summary','Add record'));panel.prepend(editor);
    const form=el('form');
    const kind=el('select');
    for(const [key,label] of [['warning','Warning'],['ban','Ban record'],['note','Note']])kind.add(new Option(label,key));
    const kindLabel=el('label','Type');kind.id='recordType';kindLabel.htmlFor=kind.id;
    const message=el('textarea');message.required=true;message.maxLength=2000;message.rows=3;
    const messageLabel=el('label','Details');messageLabel.append(message);
    const privacy=el('label'),check=el('input');check.type='checkbox';
    privacy.append(check,' Staff-only note');privacy.hidden=true;
    const visibility=el('small','Visible to the player.');
    function update(){privacy.hidden=kind.value!=='note';if(privacy.hidden)check.checked=false;
      visibility.textContent=check.checked?'Visible to staff only.':kind.value==='ban'?'Visible to the player. Records a ban without changing access.':'Visible to the player.';}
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
function canManageSessions(){
  return fetch('/api/session-management/access',{cache:'no-store'}).then(r=>r.status===204).catch(()=>false);
}
function deleteControl(server,id,name,startedAt,done){
  const button=el('button','Delete play record');
  button.type='button';button.className='delete-session';
  const session=name+' ('+date(startedAt)+')';
  let confirming=false;
  function reset(){
    confirming=false;
    button.textContent='Delete play record';
    button.setAttribute('aria-label','Delete play record '+session);
    button.title='';
  }
  reset();
  button.onblur=reset;
  button.onkeydown=e=>{if(e.key==='Escape')reset();};
  button.onclick=async()=>{
    if(button.disabled)return;
    if(!confirming){
      button.focus({preventScroll:true});
      confirming=true;
      button.textContent='Confirm delete';
      button.setAttribute('aria-label','Confirm delete '+session);
      button.title='Delete its timeline, player statistics and playback. The private source archive is retained.';
      return;
    }
    reset();
    button.disabled=true;
    try{
      const csrf=await get('/api/auth/csrf');
      const r=await fetch('/api/session-management/'+enc(server)+'/'+enc(id),{method:'DELETE',headers:{'X-CSRF-TOKEN':csrf.token}});
      if(!r.ok)throw Error(r.status===403?'You no longer have permission to delete play records.':'Could not delete the play record ('+r.status+').');
      done();
    }catch(error){$('status').textContent=error.message;}finally{button.disabled=false;}
  };
  return button;
}
function sessionInspector(){
  const dialog=el('dialog'),header=el('header'),title=el('h2'),close=el('button','Close'),content=el('div');
  title.id='session-dialog-title';dialog.setAttribute('aria-labelledby',title.id);
  close.onclick=()=>dialog.close();header.append(title,close);dialog.append(header,content);record.append(dialog);
  return (label,render)=>{title.textContent=label;content.replaceChildren();render(content);dialog.showModal();dialog.scrollTop=0;};
}
async function showSession(server,id){
  const path='/api/session-data/missions/'+enc(server)+'/'+enc(id);
  const access=canManageSessions();
  const s=await get(api+'/sessions/'+enc(server)+'/'+enc(id)),summary=s.summary||{},meta=s.metadata||summary.streams?.history?.metadata||{};
  const permissions=await get('/api/mission-launch/access').catch(()=>({}));
  const profiles=new Set(permissions.records?s.profileIdentities||[]:[]);
  if (!permissions.records && summary.eventTypes) delete summary.eventTypes.admin;
  const person=(identity,name)=>profiles.has(identity)?link(name||identity,playerUrl(identity)):(name||identity||'—');
  const name=s.missionName||meta.missionName||'Recorded mission';
  heading(name,[date(s.startedAt??meta.startedAt??summary.streams?.stats?.metadata?.startedAt),meta.serverName].filter(Boolean).join(' · '));
  record.classList.add('session-detail');
  const actions=el('div');actions.id='playback';record.append(actions);
  const recordings=summary.recordingIds||[];
  const replayUrl=id=>'/playback?'+new URLSearchParams({server,recording:id});
  if(recordings.length){
    const play=link('▶  Play recording',replayUrl(recordings[0]));play.className='primary-play';actions.append(play);
    if(recordings.length>1){
      const select=el('select');select.setAttribute('aria-label','Choose recording');
      recordings.forEach((id,i)=>select.add(new Option('Recording '+(i+1),id)));
      select.onchange=()=>{play.href=replayUrl(select.value);};actions.prepend(select);
    }
  }else actions.append(el('span','Playback unavailable'));
  if(s.catalogId)actions.append(link('View mission',missionUrl(s.catalogId)));
  const performanceLink=link('Performance','/admin?'+new URLSearchParams({view:'session',server,session:id}));
  function syncPerformance(){
    if(document.querySelector('.pages-panel a[href="/admin"]')){
      if(!performanceLink.isConnected)actions.append(performanceLink);
    }else performanceLink.remove();
  }
  document.addEventListener('gc-navigation',syncPerformance);
  syncPerformance();
  if(s.aarThreadUrl)actions.append(link('Open Discord AAR thread',s.aarThreadUrl));

  cards(record,[sessionOutcome(meta,s.status),['Players',number(s.recordedPlayers)],['Duration',duration(meta.observedSeconds)]]);
  const inspect=sessionInspector();
  void access.then(allowed=>{
    if(!allowed)return;
    const edit=el('button','Edit play record');
    edit.onclick=async()=>{
      try{
        const {sessionEditor}=await import('./session-editor.mjs?v=2');
        inspect('Edit play record',view=>sessionEditor(view,meta,s.editTag,{
          players:async()=>{
            const roster=[];let after=null;
            do{
              const page=await get(path+'/players'+(after?'?after='+enc(after):''));
              roster.push(...page.players);after=page.nextAfter;
            }while(after&&view.isConnected);
            return roster;
          },
          save:async change=>{
            const csrf=await get('/api/auth/csrf');
            const r=await fetch('/api/session-management/'+enc(server)+'/'+enc(id),{method:'PUT',
              headers:{'Content-Type':'application/json','X-CSRF-TOKEN':csrf.token},body:JSON.stringify(change)});
            if(!r.ok)throw Error((await r.json().catch(()=>null))?.error||
              (r.status===403?'You no longer have permission to edit this play record.':'Could not save the play record ('+r.status+').'));
          },
          done:()=>{history.replaceState(null,'',location.pathname+location.search);location.reload();}
        }));
      }catch(error){$('status').textContent=error.message;}
    };
    actions.append(edit,deleteControl(server,id,name,s.startedAt,()=>location.assign('/sessions')));
    if(location.hash==='#edit')edit.click();
  });
  const tabs=el('div');tabs.className='session-tabs';record.append(tabs);
  const panels=[];
  function panel(label,render){
    const button=el('button',label),view=section(label);view.hidden=true;
    button.setAttribute('aria-pressed','false');tabs.append(button);panels.push([button,view]);
    let started=false;
    button.onclick=async()=>{
      for(const [tab,pane] of panels){pane.hidden=tab!==button;tab.setAttribute('aria-pressed',String(tab===button));}
      if(started)return;
      started=true;
      try{await render(view);}catch(error){
        const retry=el('button','Retry');view.replaceChildren(el('h2',label),el('p',error.message),retry);
        retry.onclick=()=>{view.replaceChildren(el('h2',label));started=false;button.click();};
      }
    };
    return button;
  }
  function timeline(adminOnly){
    return async view=>{
      if(!(adminOnly?summary.eventTypes?.admin:summary.eventCount)){
        view.append(el('p',adminOnly?'No admin actions recorded.':'No events recorded.'));return;
      }
      const list=el('div');
      const search=el('input');search.type='search';search.placeholder='Player, action, weapon or event detail';
      const label=el('label','Search events');label.append(search);view.append(label);
      const type=el('select');
      if(!adminOnly){
        type.add(new Option('All event types',''));
        for(const key of Object.keys(summary.eventTypes||{}).sort())type.add(new Option(eventSummary({type:key}).label,key));
        const label=el('label','Event type');label.append(type);view.append(label);
      }
      const all=el('input');all.type='checkbox';
      if(summary.eventTypes?.admin){
        const label=el('label');label.append(all,' Show routine admin events');view.append(label);
      }
      view.append(list);
      const refresh=()=>{
        const page=el('div');list.replaceChildren(page);
        return renderEvents(page,adminOnly?'admin':type.value,all.checked,search);
      };
      type.onchange=all.onchange=()=>refresh().catch(error=>{$('status').textContent=error.message;});
      await refresh();
    };
  }
  async function renderEvents(view,type,showRoutine,search){
    const rows=table(view,['Elapsed','Event','Participants']);
    await paginate(view,async cursor=>{
      const query=new URLSearchParams({afterSequence:String(cursor??0)});
      if(type)query.set('type',type);
      if(!showRoutine)query.set('significantAdminOnly','true');
      const page=await get(path+'/events?'+query);
      return {items:page.events,next:page.nextAfterSequence};
    },event=>{
      const {label,context,observed}=eventSummary(event);
      const cell=el('div'),open=el('button',label);open.className='session-inspect';open.setAttribute('aria-haspopup','dialog');
      open.onclick=()=>inspect(label,p=>{
        const fields=el('dl');fields.className='event-fields';p.append(fields);
        for(const [key,value] of Object.entries(event)){
          if(value==null||value===''||(value===-1&&['distanceMetres','damageType'].includes(key)))continue;
          const label=key.replace(/([a-z])([A-Z])/g,'$1 $2');
          fields.append(el('dt',label),el('dd',typeof value==='object'?JSON.stringify(value):String(value)));
        }
      });
      cell.append(open);if(context)cell.append(el('small',context));
      const people=el('div');
      for(const [key,role] of [['actor',observed?'Recorded player':'Actor'],['target','Target']]){
        const identity=event[key],participant=event[key+'Name']||event[key+'Kind'];
        if(identity||participant){const line=el('div');line.append(role+' · ',person(identity,participant));people.append(line);}
      }
      const tr=row(rows,[elapsed(event.sessionSeconds),cell,people]);
      tr.cells[0].dataset.sort=event.sessionSeconds;
      tr.dataset.search=[elapsed(event.sessionSeconds),label,context,...Object.values(event)].join(' ').toLocaleLowerCase();
    },type==='admin'&&!showRoutine?'No significant admin actions recorded.':'No events recorded.',{input:search,
      matches:(tr,terms)=>terms.every(term=>tr.dataset.search.includes(term))});
  }
  const first=panel('Mission details',view=>{
    if(meta.description)view.append(el('p',meta.description));
    if(s.status||meta.status)view.append(el('p','Status · '+(s.status==='idle'?'Last seen empty':s.status||meta.status)));
    if(meta.commanders?.length){const leaders=el('p');leaders.append('Commanders · ');meta.commanders.forEach((c,i)=>{if(i)leaders.append(', ');leaders.append(person(c.identity,c.name),c.faction?' ('+factionName(c.factionName||meta.factions?.find(f=>f.key===c.faction)?.name,c.faction)+')':' (Mission CO)');});view.append(leaders);}
    view.append(el('h3','Mission totals'));stats(view,s.totals);
    if(meta.phases?.length){view.append(el('h3','Mission phases'));const rows=table(view,['Phase','Elapsed','Local time']);
      for(const phase of meta.phases)row(rows,[phase.phase,elapsed(phase.sessionSeconds),date(phase.at)]);
    }
    view.append(el('h3','Recording coverage'));
    for(const [key,v] of Object.entries(summary.streams||{}))view.append(el('p',key+' · '+(!v.available?'Not recorded':v.droppedRecords||v.allBatchesPresent===false||v.sourceComplete===false?'Partial data':v.closed?'Closed':'In progress')));
  });
  panel('Timeline',timeline(false));
  if(permissions.records)panel('Admin actions',timeline(true));
  panel('Players',async view=>{
    const body=table(view,['Player','Play time']);
    await paginate(view,async after=>{
      const page=await get(path+'/players'+(after?'?after='+enc(after):''));
      return {items:page.players,next:page.nextAfter};
    },player=>{
      const name=player.name||player.identity,button=el('button',name);button.className='session-inspect';
      button.setAttribute('aria-haspopup','dialog');
      button.onclick=()=>inspect(name,p=>{if(permissions.records)p.append(link('View player profile',playerUrl(player.identity)));playerStats(p,player.counters,player.details);});
      row(body,[button,duration(player.counters?.playSeconds)]).cells[1].dataset.sort=player.counters?.playSeconds??'';
    },'No players recorded.');
  });
  await first.onclick();
}
(async()=>{try{const path=location.pathname.replace(/\/$/,'');if(path==='/sessions'){await showSessions();return;}else if(path.startsWith('/sessions/')){const [, ,server,id]=path.split('/');await showSession(server,id);}else if(params.has('identity'))await showPlayer(params.get('identity'));else await showPlayers();$('status').textContent='';}catch(e){$('status').textContent=e.message;}})();
