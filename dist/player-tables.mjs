import {el,link,button,compact,select,actions,surface,stack,num,search,query,playerUrl,recordUrl,missionUrl,playbackUrl,get} from './admin-ui.mjs';
import {duration,distance,metres,mission,date} from './player-stats.mjs';
import {help,iconLink} from './player-panels.mjs';

const fallbackColors=new Map([['New Guy','#e5c522'],['Member','#78b4f6'],['Voter','#b378df']]);
export function roleColor(name,color){
  return Number.isInteger(color)&&color>0&&color<=0xffffff?
    '#'+color.toString(16).padStart(6,'0'):fallbackColors.get(name);
}
function tintRole(node,name,color){
  const tone=roleColor(name,color);
  node.classList.toggle('discord-role',!!tone);
  if(tone)node.style.setProperty('--role-color',tone);
  else node.style.removeProperty('--role-color');
  return node;
}
export function roleLabel(name,color){
  return tintRole(el('bdi','',name),name,color);
}
export function statusBadge(player,colors){
  const badge=el('span','tag',roleLabel(player.status,player.statusColor??colors?.[player.status]));
  if(player.status==='New Guy'&&player.linked!=null)badge.title=player.linked?'No Member, Voter or Arma GM role':'No verified Discord link';
  return badge;
}

function remoteGrid({label,url,prefix,columns,extra,filters,signal,initial,scope,onPage}){
  const params=new URLSearchParams(location.search);
  const {wrap,input}=search(prefix?'Find a mission, map or outcome':'Find a player');
  const param=name=>prefix?prefix+name[0].toUpperCase()+name.slice(1):name;
  input.value=params.get(param('search'))||'';
  let sort=params.get(param('sort'))||initial;
  if(!columns.some(c=>c.key===sort))sort=initial;
  let direction=params.get(param('direction'))==='asc'?'asc':'desc';
  const size=select('Rows per page',[[50,'50 rows'],[100,'100 rows'],[200,'200 rows']],prefix?'50':params.get('size')||'50');
  const mobile=select('Sort '+label,columns.filter(c=>c.key).flatMap(c=>[
    [c.key+':desc',c.label+' ↓'],[c.key+':asc',c.label+' ↑']
  ]));
  mobile.className='mobile-sort';
  const head=el('tr'),body=el('tbody');
  const grid=el('table','',el('thead','',head),body);
  grid.setAttribute('aria-label',label);
  const toolbar=el('div','toolbar',wrap,...extra);
  const message=el('span','muted');
  message.setAttribute('role','status');
  const prev=compact('Previous page','earlier',()=>load(Math.max(0,offset-Number(size.value))));
  const next=compact('Next page','later',()=>load(more));
  const retry=compact('Retry','refresh',()=>load(offset));
  const pager=el('div','pager',message,actions(retry,prefix?null:size,prev,next));
  const panel=surface(toolbar,mobile,el('div','grid-scroll',grid),pager);
  let active,timer,more,offset=0;
  for(const c of columns){
    const th=el('th',c.cls||'');th.scope='col';
    if(!c.key)th.textContent=c.label;
    else th.append(button(c.label,()=>{
      direction=sort===c.key?(direction==='asc'?'desc':'asc'):c.asc?'asc':'desc';
      sort=c.key;load(0);
    },'order'));
    head.append(th);
  }
  function sync(start){
    const address=new URL(location.href);
    for(const [key,v] of Object.entries({search:input.value.trim(),sort:sort===initial?'':sort,
        direction:direction==='desc'?'':direction,offset:start||'',...filters()})){
      if(v)address.searchParams.set(param(key),v);else address.searchParams.delete(param(key));
    }
    if(!prefix){
      if(size.value!=='50')address.searchParams.set('size',size.value);else address.searchParams.delete('size');
    }
    history.replaceState(null,'',address);
  }
  async function load(start){
    clearTimeout(timer);active?.abort();
    if(signal.aborted)return;
    const request=active=new AbortController();
    offset=start;prev.disabled=next.disabled=true;retry.hidden=true;
    panel.setAttribute('aria-busy','true');
    message.textContent='Loading…';
    mobile.value=sort+':'+direction;
    columns.forEach((c,i)=>{
      if(c.key===sort)head.cells[i].setAttribute('aria-sort',direction==='asc'?'ascending':'descending');
      else head.cells[i].removeAttribute('aria-sort');
    });
    try{
      const args={...scope,...filters(),search:input.value.trim(),sort,direction,offset,...(prefix?{compact:true}:{pageSize:size.value})};
      sync(start);
      const page=await get(url+'?'+query(args),request.signal);
      if(request.signal.aborted)return;
      const rows=page.sessions||page.players;
      if(!rows.length&&start)return load(0);
      onPage?.(page);
      body.replaceChildren();
      for(const row of rows){
        const tr=el('tr');
        for(const c of columns){
          const td=el('td',c.cls||'',c.cell?c.cell(row):num(row[c.key]));
          if(c.label)td.dataset.label=c.label;
          tr.append(td);
        }
        body.append(tr);
      }
      if(!rows.length){
        const td=el('td','empty','No matching '+label+'.');td.colSpan=columns.length;
        body.append(el('tr','',td));
      }
      more=page.nextOffset;
      prev.disabled=!start;next.disabled=more==null;
      message.textContent=(rows.length?num(start+1)+'–'+num(start+rows.length):'0')+(page.total!=null?' of '+num(page.total):'');
    }catch(error){
      if(request.signal.aborted)return;
      body.replaceChildren();message.textContent=error.message;retry.hidden=false;
    }finally{if(request===active)panel.removeAttribute('aria-busy');}
  }
  mobile.onchange=()=>{[sort,direction]=mobile.value.split(':');load(0);};
  input.oninput=()=>{active?.abort();clearTimeout(timer);timer=setTimeout(()=>load(0),240);};
  input.onkeydown=e=>{if(e.key==='Enter')load(0);};
  for(const c of extra)if(c.tagName==='SELECT')c.onchange=()=>load(0);
  size.onchange=()=>load(0);
  signal.addEventListener('abort',()=>{clearTimeout(timer);active?.abort();},{once:true});
  const start=Number(params.get(param('offset')));
  void load(Number.isInteger(start)&&start>=0&&start<=100000?start:0);
  return panel;
}

export function directory(scope,signal,refresh,community=false){
  const params=new URLSearchParams(location.search);
  const status=select('Community status',[['','All statuses'],...['New Guy','Member','Voter','Arma GM','Unknown'].map(v=>[v,v])],params.get('status'));
  const profileUrl=p=>{
    const url=new URL(playerUrl(p.identity),location.origin);
    const current=new URLSearchParams(location.search);
    for(const key of ['period','from','through','search','status','columns','sort','direction','size','offset']){
      if(current.has(key))url.searchParams.set(key,current.get(key));
    }
    return url.pathname+url.search;
  };
  const sections={
    overview:['name','status','playSeconds',...(community?[]:['votingSeconds']),'sessions','lastSeen'],
    combat:['name','sessions','kills','deaths','shots','grenades','longestKillMetres'],
    field:['name','sessions','leaderMissions','bandagesOthers','walkMetres','driveMetres']
  };
  const mode=select('Player columns',[['overview','Overview'],['combat','Combat'],['field','Fieldwork']],params.get('columns'));
  let colors;
  const columns=[
    {key:'name',label:'Player',asc:true,cell:p=>link(p.name||p.identity,profileUrl(p),'strong')},
    {key:'status',label:'Status',asc:true,cell:p=>statusBadge(p,colors)},
    {key:'playSeconds',label:'Play time',cell:p=>duration(p.playSeconds)},
    {key:'votingSeconds',label:'Eligible · 30d',cell:p=>duration(p.votingSeconds)},
    {key:'sessions',label:'Missions'},{key:'leaderMissions',label:'Led'},
    {key:'kills',label:'Kills'},{key:'deaths',label:'Deaths'},{key:'shots',label:'Shots'},
    {key:'grenades',label:'Grenades'},{key:'bandagesOthers',label:'Bandages'},
    {key:'walkMetres',label:'On foot',cell:p=>distance(p.walkMetres)},
    {key:'driveMetres',label:'Driven',cell:p=>distance(p.driveMetres)},
    {key:'longestKillMetres',label:'Longest kill',cell:p=>p.longestKillMetres==null?metres(null):
      link(metres(p.longestKillMetres),profileUrl(p)+'#combat','text-link')},
    {key:'lastSeen',label:'Last played',cell:p=>date(p.lastSeen)}
  ];
  for(const c of columns.slice(2))c.cls='numeric';
  const info=help('Player directory',community?
    'Status is current. Play time follows the selected dates. Session kills include AI and friendly targets. Longest kill uses enemy impacts only.':
    'Current status and 30-day voting eligibility stay fixed. Play time follows the selected dates. Session kills include AI and friendly targets. Longest kill uses enemy impacts only.');
  const visible=sections[mode.value]||sections.overview;
  const panel=remoteGrid({label:'players',url:community?'/api/session-data/game/players':'/api/admin/game/players',
    initial:mode.value==='combat'?'kills':mode.value==='field'?'sessions':'playSeconds',
    columns:columns.filter(c=>visible.includes(c.key)),extra:[mode,status,info],
    filters:()=>({status:status.value}),signal,scope,onPage:page=>{
      colors=page.roleColors;
      for(const node of [status,...status.options])tintRole(node,node.value,colors?.[node.value]);
    }});
  mode.onchange=()=>{
    const url=new URL(location.href);
    for(const key of ['sort','direction','offset','columns'])url.searchParams.delete(key);
    if(mode.value!=='overview')url.searchParams.set('columns',mode.value);
    const term=panel.querySelector('input[type=search]').value.trim();
    if(term)url.searchParams.set('search',term);else url.searchParams.delete('search');
    history.replaceState(null,'',url);refresh();
  };
  return panel;
}

export function historyGrid(api,scope,signal,open){
  const columns=[
    {key:'date',label:'Played',cell:r=>stack(date(r.startedAt),new Date(r.startedAt*1000).toLocaleTimeString(undefined,{hour:'2-digit',minute:'2-digit'}))},
    {key:'mission',label:'Mission',asc:true,cell:r=>stack(open({server:r.serverId,session:r.sessionId},mission(r.missionName)),r.outcome||r.map)},
    ...[['kills','Player kills'],['aiKills','AI kills'],['deaths','Deaths'],['playSeconds','Play time']].map(([key,label])=>({
      key,label,cls:'numeric',cell:r=>key==='playSeconds'?duration(r.counters[key]):num(r.counters[key])
    })),
    {key:'longestKillMetres',label:'Longest kill',cls:'numeric',cell:r=>metres(r.longestKillMetres)},
    {label:'',cls:'end',cell:r=>{
      const record=recordUrl({server:r.serverId,session:r.sessionId});
      return actions(r.catalogId?iconLink('Mission page','map',missionUrl(r.catalogId)):null,
        iconLink('Play record','book',record),
        r.recordings.length?iconLink('Playback','play',r.recordings.length>1?record+'#playback':
          playbackUrl({server:r.serverId,recording:r.recordings[0]})):null);
    }}
  ];
  const info=help('Mission history','Select a mission for your complete breakdown. Kill totals include friendly targets. Longest kill uses enemy impacts only. The play icon appears when playback is available.');
  return remoteGrid({label:'missions',url:api+'/player/sessions',prefix:'mission',columns,extra:[info],
    filters:()=>({}),signal,initial:'date',scope});
}
