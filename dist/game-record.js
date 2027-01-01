import {eventSummary, elapsed} from './session-events.mjs?v=admin-player-names';
import {factionName} from './faction-name.mjs';
import {slotLabel, leadershipStatLabels} from './mission-presentation.mjs?v=metadata-7';

const $ = id => document.getElementById(id);
const record = $('record');
const api = '/api/session-data/game';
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
  const controls=GCTables.local(table,{...options,label:parent.closest('section')?.querySelector('h2')?.textContent.toLowerCase() || 'players',
    prepare:async()=>{while(!finished && table.isConnected)await page();}});
  await page();
  if(options.input?.value && table.isConnected)await controls.refresh();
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
      button.onclick=()=>inspect(name,p=>{if(permissions.records)p.append(link('Player profile',playerUrl(player.identity)),' · ',link('Mission stats',playerUrl(player.identity)+'&'+new URLSearchParams({server,session:id})));playerStats(p,player.counters,player.details);});
      row(body,[button,duration(player.counters?.playSeconds)]).cells[1].dataset.sort=player.counters?.playSeconds??'';
    },'No players recorded.');
  });
  await first.onclick();
}
(async()=>{try{const path=location.pathname.replace(/\/$/,'');if(path==='/sessions'){await showSessions();return;}else if(path.startsWith('/sessions/')){const [, ,server,id]=path.split('/');await showSession(server,id);}$('status').textContent='';}catch(e){$('status').textContent=e.message;}})();
