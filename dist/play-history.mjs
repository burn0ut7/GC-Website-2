import {$,el,link,button,compact,actions,select,surface,search,get,query,num,dash,stack,muted,recordUrl,missionUrl,playbackUrl} from './admin-ui.mjs';
import {duration} from './player-stats.mjs';
import {iconLink} from './player-panels.mjs';
import {canManage,deleteControl} from './session-actions.mjs';
import {statusLabels,sessionOutcome} from './mission-stats.mjs';

const columns=[['mission','Mission'],['time','Played'],['map','Map'],['players','Players'],['duration','Duration'],['outcome','Outcome']];
export function playHistory(){
  const params=new URLSearchParams(location.search);
  let sort=columns.some(([key])=>key===params.get('sort'))?params.get('sort'):'time';
  let direction=params.get('direction')==='asc'?'asc':'desc',mine=params.get('mine')==='true',cursor=0,active,timer;
  let manage=false,editing=false;
  const all=button('All plays',()=>{mine=false;reload();},'','sessions');
  const my=button('My plays',()=>{mine=true;reload();},'','players');
  const scope=actions(all,my);scope.className='segmented';scope.setAttribute('role','group');scope.setAttribute('aria-label','Play history scope');
  const toggle=compact('Manage records','edit',()=>{
    editing=!editing;
    toggle.setAttribute('aria-pressed',String(editing));
    manageHead.hidden=!editing;
    for(const tr of body.rows)tr.lastElementChild.hidden=!editing;
  });
  toggle.hidden=my.hidden=true;toggle.setAttribute('aria-pressed','false');
  $('controls').append(scope,toggle,compact('Refresh','refresh',()=>reload()));
  const {input,wrap}=search('Find a mission, map or outcome',params.get('search')||'');
  const period=select('Played',[['','Any time'],['today','Today'],['week','Last 7 days'],['month','Last 30 days']],params.get('period'));
  const status=select('Mission status',[['','All statuses'],...Object.entries(statusLabels).filter(([key])=>key!=='pregame')],params.get('status'));
  const replay=select('Playback',[['','All plays'],['true','Has replay']],params.get('replay'));
  const clear=compact('Clear filters','close',()=>{input.value=period.value=status.value=replay.value='';reload();input.focus();});
  const mobile=select('Sort plays',columns.flatMap(([key,label])=>[[key+':desc',label+' ↓'],[key+':asc',label+' ↑']]));
  mobile.className='mobile-sort';
  const heads=el('tr'),body=el('tbody'),grid=el('table','',el('thead','',heads),body);
  grid.setAttribute('aria-label','Play history');
  const list=new Map(),removed=new Set();
  for(const [key,label] of columns){
    const th=el('th',['players','duration'].includes(key)?'numeric':'');
    th.scope='col';
    th.append(button(label,()=>{
      direction=sort===key?(direction==='desc'?'asc':'desc'):(['mission','map','outcome'].includes(key)?'asc':'desc');
      sort=key;reload();
    },'order'));
    heads.append(th);
  }
  const manageHead=el('th','end','Manage');manageHead.hidden=true;
  heads.append(el('th','end','Replay'),manageHead);
  const count=muted(''),more=button('Show more',()=>load(false),'small','plus');
  const empty=el('p','empty'),notice=$('notice');
  count.setAttribute('role','status');empty.hidden=more.hidden=true;
  const panel=surface(el('div','toolbar history-filters',wrap,period,status,replay,clear),mobile,
    el('div','grid-scroll',grid),empty,el('div','pager',count,more));
  panel.classList.add('play-catalog');
  $('workspace').replaceChildren(panel);$('workspace').removeAttribute('aria-busy');
  function remove(key){
    const tr=list.get(key);if(!tr)return;
    const next=tr.nextElementSibling||tr.previousElementSibling;
    removed.add(key);list.delete(key);tr.remove();
    (next?.querySelector('.delete-session')||toggle).focus();
    if(cursor!=null){cursor=list.size;if(panel.hasAttribute('aria-busy')){void load(false);return;}}
    footer();
  }
  function row(s){
    const key=s.serverId+'/'+s.missionId;
    if(removed.has(key)||list.has(key))return;
    const m=s.metadata||{},name=s.missionName||m.missionName||'Untitled mission';
    const target=recordUrl({server:s.serverId,session:s.missionId});
    const ids=s.recordingIds||[];
    let play;
    if(ids.length)play=iconLink('Play '+name,'play',ids.length>1?target+'#playback':playbackUrl({server:s.serverId,recording:ids[0]}));
    else{play=compact('Playback unavailable','play',null);play.disabled=true;}
    const team=sessionOutcome(m,s.status);
    const date=s.startedAt!=null?new Date(s.startedAt*1000):null;
    const cells=[
      stack(link(name,target,'strong'),statusLabels[s.status]||s.status),
      date?stack(date.toLocaleDateString(undefined,{month:'short',day:'numeric',year:'numeric'}),
        date.toLocaleTimeString(undefined,{hour:'numeric',minute:'2-digit'})):dash,
      s.map||dash,num(s.recordedPlayers),duration(m.observedSeconds),team[1]
    ];
    const tr=el('tr');
    cells.forEach((value,i)=>{
      const td=el('td',i===3||i===4?'numeric':'',value);
      td.dataset.label=columns[i][1];tr.append(td);
    });
    tr.append(el('td','end',actions(s.catalogId?iconLink('Mission details · '+name,'map',missionUrl(s.catalogId)):null,play)));
    if(manage){
      const admin=el('td','end',actions(iconLink('Edit '+name,'edit',target+'#edit'),
        deleteControl(s.serverId,s.missionId,name,s.startedAt,()=>remove(key))));
      admin.hidden=!editing;tr.append(admin);
    }
    list.set(key,tr);body.append(tr);
  }
  function footer(){
    const n=list.size;
    count.textContent=n?num(n)+' play'+(n===1?'':'s')+(cursor==null?'':' shown'):'';
    empty.hidden=!!n;grid.hidden=!n;
    empty.textContent=mine?'No matching plays for your linked account.':'No matching plays.';
    more.hidden=cursor==null;
  }
  function reload(){clearTimeout(timer);void load(true);}
  async function load(reset){
    active?.abort();active=new AbortController();
    const {signal}=active;
    if(reset){cursor=0;list.clear();body.replaceChildren();empty.hidden=true;grid.hidden=false;}
    panel.setAttribute('aria-busy','true');
    more.disabled=true;notice.replaceChildren();count.textContent='Loading…';
    all.setAttribute('aria-pressed',String(!mine));my.setAttribute('aria-pressed',String(mine));
    mobile.value=sort+':'+direction;
    columns.forEach(([key],i)=>{
      if(key===sort)heads.cells[i].setAttribute('aria-sort',direction==='asc'?'ascending':'descending');
      else heads.cells[i].removeAttribute('aria-sort');
    });
    clear.disabled=!(input.value||period.value||status.value||replay.value);
    const address=query({mine:mine||null,search:input.value.trim(),period:period.value,status:status.value,replay:replay.value,
      sort:sort==='time'?'':sort,direction:direction==='desc'?'':direction});
    history.replaceState(null,'','/sessions'+(address?'?'+address:''));
    const filters=new URLSearchParams(address);
    filters.delete('period');filters.set('offset',cursor??0);
    if(period.value){
      const start=new Date();start.setHours(0,0,0,0);
      const end=new Date(start);end.setDate(end.getDate()+1);
      start.setDate(start.getDate()-({today:0,week:6,month:29}[period.value]));
      filters.set('since',start.getTime()/1000);filters.set('before',end.getTime()/1000);
    }
    try{
      const [data,steam]=await Promise.all([get('/api/session-data/game/sessions?'+filters,signal),
        mine?get('/api/account/steam',signal):null]);
      if(signal.aborted)return;
      data.sessions.forEach(row);cursor=data.nextOffset==null?null:list.size;footer();
      if(steam&&steam.connection.status!=='matched'){
        const messages={not_linked:'Link Steam to find your plays.',awaiting_server:'Waiting for your first verified game session.',conflict:'Your game identity could not be matched uniquely.'};
        notice.append(messages[steam.connection.status]||'Game identity unavailable.',' ',link('Connected accounts','/account.html#connections'));
      }
    }catch(e){
      if(signal.aborted)return;
      count.textContent='';notice.replaceChildren(actions(e.message,button('Retry',()=>load(reset),'small','refresh')));
    }finally{if(!signal.aborted){panel.removeAttribute('aria-busy');more.disabled=false;}}
  }
  mobile.onchange=()=>{[sort,direction]=mobile.value.split(':');reload();};
  for(const node of [status,replay,period])node.onchange=reload;
  input.oninput=()=>{active?.abort();clearTimeout(timer);timer=setTimeout(reload,230);};
  input.onkeydown=e=>{if(e.key==='Enter')reload();};
  return Promise.all([canManage(),fetch('/api/me',{cache:'no-store'}).then(r=>r.ok).catch(()=>false)]).then(([can,signedIn])=>{
    manage=can;toggle.hidden=!can;my.hidden=!signedIn;if(!signedIn)mine=false;
    return load(true);
  });
}
