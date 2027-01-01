import {$,el,link,button,select,actions,surface,muted,note,get,query,playerUrl,dash} from './admin-ui.mjs';
import {coverage,iconLink,statsView} from './player-panels.mjs';
import {headings,symbols,mission} from './player-stats.mjs';
import {statusLabels,participant,playersFor,combine} from './mission-stats.mjs';
import {reportActions} from './session-actions.mjs';
import {combatActivity} from './combat-activity.mjs';

const workspace=$('workspace'),dialog=$('inspector');
const sections=['overview','combat','weapons','medical','mobility','roles'];
const [,,server,id]=location.pathname.split('/');
dialog.addEventListener('click',e=>{
  if(e.target===dialog||e.target.closest('a[href^="#"]'))dialog.close();
});

function failure(error,retry){
  workspace.removeAttribute('aria-busy');
  workspace.replaceChildren(surface(actions(error.message,button('Retry',retry,'small','refresh'))));
}
function playerHeader({people,s},selected,section,p){
  const at=people.indexOf(selected),url=key=>participant(selected.identity,key);
  const controls=actions(),who=select('Selected player',people.map(row=>[row.identity,row.name]),selected.identity);
  who.onchange=()=>{location.hash=participant(who.value,section);};
  if(people.length>1)controls.append(iconLink('Previous player','earlier',participant(people.at(at-1).identity,section)));
  controls.append(who);
  if(people.length>1)controls.append(iconLink('Next player','later',participant(people[(at+1)%people.length].identity,section)));
  controls.append(iconLink('Player events','sessions','#timeline?'+query({identity:selected.identity})));
  if(s.profiles)controls.append(iconLink('Player profile','external',playerUrl(selected.identity)));
  const tabs=el('nav','player-tabs');
  tabs.setAttribute('aria-label','Player statistics');
  for(const key of sections){
    const tab=link(headings[key],url(key),'',symbols[key]);
    if(section===key)tab.setAttribute('aria-current','page');
    tabs.append(tab);
  }
  const back=link('Players','#players','text-link','back');
  const details=[selected.job,selected.unit].filter(Boolean).join(' · ');
  const name=el('div','player-name',back,el('h2','',selected.name),actions(details?muted(details):null,coverage(p)));
  return el('div','player-context',el('div','player-heading',name,controls),tabs);
}

async function report(){
  const base='/api/session-data/game/sessions/'+encodeURIComponent(server)+'/'+encodeURIComponent(id);
  const [s,panels]=await Promise.all([get(base+'?report=true'),import('./mission-panels.mjs')]);
  const streams=s.summary?.streams??{};
  const meta=s.metadata||streams.history?.metadata||{};
  const people=playersFor(s.scoreboard,meta).sort((a,b)=>a.name.localeCompare(b.name));
  const byId=new Map(people.map(p=>[p.identity,p])),profiles=new Set(s.profileIdentities);
  const person=(identity,fallback)=>{
    const row=byId.get(identity),name=row?.name||fallback||identity||dash;
    if(row)return link(name,participant(identity),'text-link');
    if(s.profiles&&profiles.has(identity))return link(name,playerUrl(identity),'text-link');
    return name;
  };
  const total=combine(people,s.totals??{},s.scoreboard);
  const ctx={s,meta,people,person,total,rosterState:{}};
  const name=mission(s.missionName||meta.missionName||'Recorded mission');
  const at=s.startedAt??meta.startedAt??streams.stats?.metadata?.startedAt;
  const when=at==null?null:new Date(at*1000).toLocaleString(undefined,{dateStyle:'medium',timeStyle:'short'});
  $('title').textContent=name;
  $('context').replaceChildren(link('Play history','/sessions','text-link','back'));
  const status=s.status||meta.status;
  const incomplete=total.coverage.partial||Object.values(streams).some(v=>v.available&&(v.droppedRecords||v.allBatchesPresent===false||v.sourceComplete===false));
  $('byline').replaceChildren(...[status?note(statusLabels[status]||status):null,
    [when,meta.serverName].filter(Boolean).join(' · '),incomplete?link('Partial data','#details','text-link','warning'):null].filter(Boolean));
  const views=[
    ['overview','Overview','overview'],['players','Players','players'],['combat','Combat','missions'],
    ['weapons','Weapons','weapon'],['medical','Medical','medical'],['mobility','Movement','vehicle'],
    ['timeline','Timeline','sessions'],['details','Mission details','book']
  ];
  if(s.adminEvents)views.push(['admin','Admin actions','tools']);
  const nav=$('sections'),mobile=select('Mission section',views);
  mobile.id='section-picker';mobile.onchange=()=>{location.hash=mobile.value;};
  $('controls').replaceChildren(mobile,reportActions(s,meta));
  $('layout').className='admin-layout';
  nav.hidden=false;
  for(const [key,label,symbol] of views){
    const a=link(label,'#'+key,'',symbol);a.dataset.section=key;nav.append(a);
  }
  let active,cached;
  async function render(){
    active?.abort();active=new AbortController();
    const signal=active.signal;
    if(dialog.open)dialog.close();
    const [path,filters]=location.hash.slice(1).split('?');
    const [key,encoded,sub]=path.split('/');
    let selected;
    if(key==='player'&&encoded){
      try{selected=byId.get(decodeURIComponent(encoded));}catch{/* Invalid links return to the roster. */}
    }
    const view=key==='player'?'players':views.some(([k])=>k===key)?key:'overview';
    const section=sections.includes(sub)?sub:'overview';
    mobile.value=view;
    for(const a of nav.children){
      if(a.dataset.section===view)a.setAttribute('aria-current','page');
      else a.removeAttribute('aria-current');
    }
    document.title=[selected?.name,view==='overview'?null:views.find(([k])=>k===view)[1],name,'Global Conflicts'].filter(Boolean).join(' · ');
    workspace.setAttribute('aria-busy','true');
    $('notice').replaceChildren();
    let parts;
    try{
      if(selected){
        const identity=selected.identity;
        if(cached?.identity!==identity){
          workspace.replaceChildren(el('div','skeleton'));
          const data=await get(base+'/player?'+query({identity}),signal);
          if(signal.aborted)return;
          cached={identity,data};
        }
        const p=cached.data;
        const url=key=>participant(identity,key);
        const open=(_,content)=>link(content,section==='combat'?'#timeline?'+query({identity}):url('combat'),'record-link');
        parts=[playerHeader(ctx,selected,section,p),...statsView(p,section,open,true,url).filter(Boolean)];
        if(section==='overview'||section==='combat'){
          const feed=combatActivity(base,{identity},signal,person);
          parts.splice(section==='overview'?1:2,0,feed);
        }
      }else if(view==='overview')parts=panels.overview(ctx);
      else if(view==='players')parts=[panels.roster(ctx)];
      else if(view==='weapons')parts=[panels.weapons(ctx)];
      else if(view==='details')parts=panels.details(ctx);
      else if(view==='timeline'||view==='admin'){
        const {timeline}=await import('./mission-timeline.mjs');
        if(signal.aborted)return;
        parts=[timeline(ctx,view==='admin',new URLSearchParams(filters),signal)];
      }else parts=panels.totals(ctx,view);
      workspace.replaceChildren(...parts.filter(Boolean));
      workspace.removeAttribute('aria-busy');
      if(key==='playback')$('playback').querySelector('select,a')?.focus();
      if(workspace.getBoundingClientRect().top<0)workspace.scrollIntoView({block:'start'});
    }catch(error){if(!signal.aborted)failure(error,render);}
  }
  window.addEventListener('hashchange',render);
  await render();
}

async function start(){
  try{
    if(server&&id)await report();
    else await (await import('./play-history.mjs')).playHistory();
  }catch(error){failure(error,start);}
}
await start();
