import {$,el,link,button,compact,select,actions,field,metrics,title,surface,empty,muted,num,query,get,write,table} from './admin-ui.mjs';
import {date,duration,headings,mission,symbols} from './player-stats.mjs';
import {coverage,factList,findStat,focusStat,help,iconLink,statsView} from './player-panels.mjs';
import {directory,historyGrid,roleColor,roleLabel,statusBadge} from './player-tables.mjs';
import {combatActivity} from './combat-activity.mjs';

const params=new URLSearchParams(location.search),identity=params.get('identity');
const own=location.pathname==='/account/player',publicProfile=!own&&document.body.dataset.public==='true';
const api=own?'/api/account/game':publicProfile?'/api/session-data/game':'/api/admin/game';
const ranked=!own&&params.get('view')==='leaderboard';
const server=params.get('server'),session=params.get('session'),single=!!(server&&session);
const personal=!!identity,workspace=$('workspace'),notice=$('notice'),controls=$('controls');
const mayWrite=!own&&!single&&!publicProfile&&document.body.dataset.write==='true';
const available=Object.keys(headings).filter(k=>
  (!single||k!=='sessions')&&(!(single||publicProfile)||!['participation','records','discord','media'].includes(k)));
const optional={gm:'gmEvents',records:'records',media:'mediaCreator'};
let views=[];
const current=()=>{
  const section=location.hash.slice(1).split(/[/?]/)[0];
  return views.includes(section)||(mayWrite&&section==='records')?section:'overview';
};
const mobile=select('Profile section',[]);
mobile.id='section-picker';
mobile.onchange=()=>{location.hash=mobile.value;};
const refresh=compact('Refresh','refresh',()=>render(true));
const addRecord=compact('Add record','plus',()=>{location.hash='records';});
addRecord.hidden=true;
const finder=compact('Find a stat','search',()=>{if(data)findStat(data,openMatch);});
const period=select('Period',[['all','All time'],['7','Last 7 days'],['30','Last 30 days'],['90','Last 90 days'],
  ['year','This year'],['custom','Custom dates']],params.get('period'));
const localDate=d=>[d.getFullYear(),String(d.getMonth()+1).padStart(2,'0'),String(d.getDate()).padStart(2,'0')].join('-');
const from=el('input'),to=el('input');
from.type=to.type='date';
from.value=params.get('from')||localDate(new Date(Date.now()-29*86400000));
to.value=params.get('through')||localDate(new Date());
const dates=actions(field('From',from),field('Through',to));
dates.classList.add('dates');
let range={},data,active,profile,profileRequest,community,communityBadge,communityAt=0,communityRequest;
const setTitle=name=>{$('title').textContent=name;document.title=name+' · Global Conflicts';};
function setRange(){
  dates.hidden=period.value!=='custom';
  to.min=from.value;from.max=to.value;
  range={};
  if(period.value==='custom'){
    if(!from.value||!to.value||from.value>to.value)return false;
    const end=new Date(to.value+'T00:00:00');end.setDate(end.getDate()+1);
    range={since:new Date(from.value+'T00:00:00').getTime()/1000,before:end.getTime()/1000};
  }else if(period.value==='year')range.since=new Date(new Date().getFullYear(),0,1).getTime()/1000;
  else if(period.value!=='all')range.since=Math.floor(Date.now()/1000)-Number(period.value)*86400;
  if(ranked&&!personal&&range.since&&period.value!=='custom')range.since-=range.since%60;
  return true;
}
function hubUrl(board){
  const url=new URL('/players',location.origin);
  if(board)url.searchParams.set('view','leaderboard');
  for(const key of ['period','from','through']){
    const value=new URL(location.href).searchParams.get(key);
    if(value)url.searchParams.set(key,value);
  }
  return url.pathname+url.search;
}
function rankLink(){
  const url=new URL(hubUrl(true),location.origin);
  url.searchParams.set('compare',identity);
  url.searchParams.set('focus',identity);
  return iconLink('View on leaderboard','bars',url.pathname+url.search);
}
function hubLinks(){
  const nav=el('nav','player-hub');
  nav.setAttribute('aria-label','Players');
  for(const [name,board,symbol] of [['Directory',false,'players'],['Leaderboard',true,'bars']]){
    const a=link(name,hubUrl(board),'admin-button',symbol);
    if(board===ranked)a.setAttribute('aria-current','page');
    nav.append(a);
  }
  return nav;
}
function changeDates(){
  if(!setRange()){notice.textContent='Choose valid dates.';return;}
  const url=new URL(location.href);
  for(const key of ['from','through','offset','missionOffset','period'])url.searchParams.delete(key);
  if(period.value!=='all')url.searchParams.set('period',period.value);
  if(period.value==='custom'){url.searchParams.set('from',from.value);url.searchParams.set('through',to.value);}
  history.replaceState(null,'',url);
  if(!personal)controls.querySelector('.player-hub')?.replaceWith(hubLinks());
  else controls.querySelector('[aria-label="View on leaderboard"]')?.replaceWith(rankLink());
  render(true,false);
}
period.onchange=from.onchange=to.onchange=changeDates;
function openMatch(m,content){
  const url=new URL(location.href);
  url.searchParams.set('server',m.server);url.searchParams.set('session',m.session);
  url.hash='overview';
  if(single)return link(content,'/sessions/'+encodeURIComponent(m.server)+'/'+encodeURIComponent(m.session),'record-link');
  return link(content,url.pathname+url.search+url.hash,'record-link');
}

function syncViews(sections){
  const next=available.filter(k=>!optional[k]||sections?.[optional[k]]);
  const nav=$('sections');
  if(next.join()!==views.join()){
    views=next;
    nav.replaceChildren(...views.map(key=>{
      const a=link(headings[key],'#'+key,'',symbols[key]);
      a.dataset.section=key;return a;
    }));
    mobile.replaceChildren(...views.map(k=>new Option(headings[k],k)));
    nav.hidden=false;
  }
  const section=current();
  addRecord.hidden=!mayWrite||!!sections?.records||section==='records';
  mobile.value=section;
  for(const a of nav.children){
    if(a.dataset.section===section)a.setAttribute('aria-current','page');else a.removeAttribute('aria-current');
  }
  period.hidden=['records','discord','media'].includes(section);
  dates.hidden=period.hidden||period.value!=='custom';
  return section;
}

function setup(){
  if(personal){
    $('layout').className='admin-layout';
    syncViews();
    controls.append(mobile,finder);
    if(mayWrite)controls.append(addRecord);
    if(!single&&!ranked)controls.append(rankLink());
    finder.disabled=true;
  }else if(!own){
    setTitle(ranked?'Leaderboard':'Player directory');
    controls.append(hubLinks());
  }
  if(!single)controls.append(period,dates);
  controls.append(refresh);
  if(!setRange()){period.value='all';setRange();}
}

async function discordRoles(signal){
  const data=await get(api+'/player/roles?'+query({identity}),signal);
  const labels={unlinked:data.detail||'No linked Discord account.',not_member:'Not on the community server.',
    unavailable:data.detail||'Discord roles unavailable.'};
  return surface(title('Discord roles',data.changedAt?muted('Updated '+new Date(data.changedAt).toLocaleString()):null),
    data.roles?.length?table('Discord roles',[{key:'name',label:'Role',asc:true,cell:r=>roleLabel(r.name,r.color)}],data.roles):
      empty(labels[data.status]||'No assigned roles.'));
}
async function records(signal){
  const path=api+'/player/records?'+query({identity}),panel=surface(title('Records')),list=el('div');
  const feedback=el('p','feedback');
  feedback.setAttribute('role','alert');
  const rows=[];
  const more=button('More',()=>load(cursor).catch(e=>feedback.textContent=e.message),'small','plus');
  let cursor;
  const kinds={warning:'Warning',ban:'Ban record',note:'Note'};
  async function load(before){
    more.disabled=true;
    try{
      const result=await get(path+(before?'&before='+before:''),signal);
      if(!before)rows.length=0;
      rows.push(...result.items);
      cursor=result.next;more.hidden=cursor==null;
      list.replaceChildren(table('Player records',[
        {key:'createdAt',label:'Date',cell:r=>new Date(r.createdAt).toLocaleString()},
        {key:'kind',label:'Type',cell:r=>r.adminOnly?'Staff-only note':kinds[r.kind]},
        {key:'message',label:'Details'},{key:'author',label:'Author'}
      ],rows,{noRows:'No records.',pageSize:rows.length||50}));
    }finally{more.disabled=false;}
  }
  if(mayWrite){
    const edit=el('details','record-editor',el('summary','','Add record'));
    edit.open=!data.sections?.records;
    const form=el('form'),kind=select('Type',Object.entries(kinds)),message=el('textarea');
    message.required=true;message.maxLength=2000;
    const check=el('input');check.type='checkbox';
    const privacy=el('label','',check,' Staff only'),visibility=muted('');
    function sync(){
      privacy.hidden=kind.value!=='note';if(privacy.hidden)check.checked=false;
      visibility.textContent=check.checked?'Staff only':kind.value==='ban'?'Visible to player · no access change':'Visible to player';
    }
    kind.onchange=check.onchange=sync;sync();
    const submit=button('Add record',null,'accent','plus');submit.type='submit';
    form.append(actions(kind,privacy,visibility),field('Details',message),submit);
    form.onsubmit=async e=>{
      e.preventDefault();if(submit.disabled||!message.value.trim())return;
      submit.disabled=true;feedback.textContent='';
      try{
        await write(path,{kind:kind.value,message:message.value,adminOnly:check.checked});
        if(signal.aborted)return;
        data.sections={...data.sections,records:true};
        syncViews(data.sections);
        form.reset();sync();edit.open=false;
        await load();
      }catch(error){feedback.textContent=error.message;}
      finally{submit.disabled=false;}
    };
    edit.append(form);panel.append(edit);
  }
  panel.append(feedback,list,more);await load();
  return panel;
}
function participation(p,colors){
  if(!p)return surface(empty('No recorded playtime.'));
  const role=name=>roleLabel(name,colors?.[name]);
  function progress(name,amount,goal,description){
    const value=duration(amount),target=duration(goal);
    const meter=el('progress');
    meter.max=goal;meter.value=Math.min(amount,goal);
    meter.style.setProperty('--role-color',roleColor(name,colors?.[name]));
    meter.setAttribute('aria-label',name);
    meter.setAttribute('aria-valuetext',value+' of '+target);
    return el('div','progress-track',
      el('div','spread',role(name),el('strong','',value,muted(' / '+target))),meter,muted(description));
  }
  const membership=p.status==='New Guy',memberGoal=20*3600,voterGoal=3*3600;
  const heading=title('Community',help('Participation',[
    role('Member'),' requires 20 lifetime hours of eligible gameplay. ',role('Voter'),' requires ',
    role('Member'),' and 3 eligible hours in the last 30 days, including briefing and post-game. ',
    'Both require an assignment on a dedicated server with at least three connected players.'
  ]),statusBadge(p,colors));
  heading.classList.add('community-title');
  const facts=[['Last played',date(p.lastSeen)]];
  if(!membership)facts.unshift(['Lifetime eligible',duration(p.lifetimeEligible)]);
  return el('div','participation',metrics([
    ['Play time',duration(p.playSeconds)],['Missions',num(p.sessions)],[[role('Member'),' time'],duration(p.eligibleSeconds)],
    ['Current mission',duration(p.currentSeconds)]
  ]),surface(heading,
    membership?progress('Member',p.lifetimeEligible,memberGoal,p.lifetimeEligible<memberGoal?
      'Lifetime eligible · '+duration(memberGoal-p.lifetimeEligible)+' left':'Lifetime eligible'):null,
    membership&&!p.linked?(own?link('Link Steam and Discord','/account.html#connections','text-link','external'):muted('Unlinked account')):null,
    progress('Voter',p.votingSeconds,voterGoal,['Last 30 days · requires ',role('Member')]),
    factList(facts)));
}
async function media(signal){
  const creatorId=data.sections.mediaCreator;
  const {preview}=await import('./media-gallery.mjs');
  const box=el('div');
  if(!signal.aborted)await preview(box,{creator:creatorId},true);
  return box;
}
async function recent(force=false){
  if(!personal||publicProfile||single||document.hidden||(!force&&Date.now()-communityAt<60000))return;
  communityAt=Date.now();
  communityRequest?.abort();
  const {signal}=communityRequest=new AbortController();
  try{
    const since=Math.floor(Date.now()/1000)-30*86400;
    const response=await get(api+'/participation?'+query({identity,since}),signal);
    if(signal.aborted)return;
    community=response.players[0];
    if(community){communityBadge=statusBadge(community,response.roleColors);byline();}
  }catch{if(!signal.aborted)communityAt=0;}
}
function byline(){
  const nodes=[];
  if(communityBadge)nodes.push(communityBadge);
  if(data?.accountName&&data.accountName!==data.name)nodes.push(muted(data.accountName));
  if(data?.sessions)nodes.push(coverage(data));
  if(single&&data?.recent.length)nodes.push(muted(mission(data.recent[0].match.name)));
  $('byline').replaceChildren(...nodes);
  const recentLink=$('recent-link');
  if(recentLink&&community)recentLink.replaceChildren(...recentContent());
}
function recentContent(){
  return [el('strong','','Last 30 days'),el('span','',duration(community.playSeconds)+' played'),
    el('span','',duration(community.votingSeconds)+' eligible'),el('span','',num(community.sessions)+' missions')];
}
async function render(force=false,refreshRecent=force){
  active?.abort();active=new AbortController();
  const {signal}=active;
  let section=current();
  notice.textContent='';
  if(!personal){
    if(own){location.replace('/players');return;}
    workspace.setAttribute('aria-busy','true');
    try{
      if(ranked){
        workspace.replaceChildren(el('div','skeleton'));
        const {leaderboard}=await import('./leaderboard.mjs');
        if(signal.aborted)return;
        const page=await leaderboard(range,signal);
        if(!signal.aborted){
          workspace.replaceChildren(page);
          page.querySelector('[data-focus] a')?.focus();
        }
      }else workspace.replaceChildren(directory(range,signal,()=>render(),publicProfile));
    }catch(error){
      if(!signal.aborted)workspace.replaceChildren(surface(actions(error.message,button('Retry',()=>render(true),'small','refresh'))));
    }finally{if(!signal.aborted)workspace.removeAttribute('aria-busy');}
    return;
  }
  const scoped=single?{identity,server,session}:{identity,...range};
  if(force){profileRequest?.abort();profile=null;data=null;finder.disabled=true;byline();}
  workspace.setAttribute('aria-busy','true');
  if(!data)workspace.replaceChildren(el('div','skeleton'));
  const view=[];
  try{
    if(!profile){
      profileRequest=new AbortController();
      profile=get(api+'/player?'+query(scoped),profileRequest.signal);
    }
    const player=await profile;
    if(signal.aborted)return;
    data=player;finder.disabled=false;
    section=syncViews(player.sections);
    if(player.name)setTitle(player.name);
    byline();
    if(section==='sessions'){
      const heading=title('Missions');
      if(own)heading.append(link('My play history','/sessions?mine=true','text-link','external'));
      view.push(heading,historyGrid(api,scoped,signal,openMatch));
    }else if(section==='gm'){
      const {gmEvents}=await import('./player-gm.mjs');
      if(signal.aborted)return;
      view.push(await gmEvents(api,scoped,signal));
    }else if(section==='records')view.push(await records(signal));
    else if(section==='discord')view.push(await discordRoles(signal));
    else if(section==='media')view.push(await media(signal));
    else if(section==='participation'){
      const response=await get(api+'/participation?'+query(scoped),signal);
      if(signal.aborted)return;
      const row=response.players[0];
      if(row){
        if(period.value==='30'){community=row;communityAt=Date.now();}
        communityBadge=statusBadge(row,response.roleColors);byline();
      }
      view.push(participation(row,response.roleColors));
    }else{
      view.push(...statsView(player,section,openMatch,single,null,publicProfile));
      if(section==='combat'&&player.sessions)view.push(combatActivity(api,scoped,signal));
      if(section==='overview'&&!single&&!publicProfile){
        const entry=link('','#participation','recent-strip');entry.id='recent-link';entry.setAttribute('aria-label','Participation in the last 30 days');
        if(community)entry.append(...recentContent());
        view.push(entry);
      }
    }
    if(!signal.aborted){
      workspace.replaceChildren(...view.filter(Boolean));
      focusStat();
    }
  }catch(error){
    if(signal.aborted)return;
    if(!data)profile=null;
    workspace.replaceChildren();
    notice.append(actions(error.message,button('Retry',()=>render(true),'small','refresh')));
  }finally{if(!signal.aborted)workspace.removeAttribute('aria-busy');}
  if(!signal.aborted&&section==='overview'&&data)void recent(refreshRecent);
}
setup();
window.addEventListener('hashchange',()=>render());
function updateVisible(){
  if(document.hidden||!personal||active?.signal.aborted)return;
  if(current()==='discord'&&!workspace.querySelector(':focus'))void render();
  else if(current()==='overview')void recent();
}
document.addEventListener('visibilitychange',updateVisible);
if(personal&&!publicProfile)setInterval(()=>{if(current()==='discord')updateVisible();},20000);
void render();
