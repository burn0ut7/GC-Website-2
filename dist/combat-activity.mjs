import {el,link,button,actions,surface,title,empty,stack,muted,select,search,table,query,get,recordUrl,dash,num} from './admin-ui.mjs';
import {date,mission,metres,resource} from './player-stats.mjs';
import {help,inspect,factList} from './player-panels.mjs';
import {elapsed} from './session-events.mjs';
import {regionName} from './hit-locations.mjs';

const filters=[['outcomes','Kills & deaths'],['kills','Kills'],['deaths','Deaths'],
  ['dealt','Hits dealt'],['received','Hits received'],['all','All combat']];
function eventLabel(r){
  if(r.type==='damage'){
    if(r.kinetic===false)return r.incoming?'Damage from':'Damage to';
    return r.incoming?'Hit by':'Hit';
  }
  if(r.incoming)return r.other?'Killed by':'Died';
  return r.type==='teamKill'||r.friendly?'Team kill':'Killed';
}
function opponent(r){
  if(r.kind==='ai'||r.other?.startsWith('ai:')){
    const name=r.name&&r.name!=='AI'?r.name:resource(r.unit,'AI');
    if(!r.other?.startsWith('ai:'))return name;
    const id='AI '+r.other.slice(3);
    return name==='AI'?id:name+' · '+id;
  }
  return r.name||r.other||r.kind||dash;
}
function inspectImpact(r,focus){
  const label=eventLabel(r);
  const delayed=['lastDamage','lastPlayerDamage'].includes(r.credit);
  const facts=[['Elapsed',elapsed(r.seconds)],['Hit location',regionName(r.region)??dash],
    [r.incoming?'Source':'Target',opponent(r)],['Weapon',resource(r.weapon,dash)]];
  if(r.damage!=null)facts.push(['Damage',num(r.damage,1)]);
  if(r.distance!=null)facts.push([r.type==='damage'?'Distance at impact':'Distance at death',metres(r.distance)]);
  if(r.friendly||r.type==='teamKill')facts.push(['Friendly fire','Yes']);
  if(delayed)facts.push(['Credit','Earlier damage']);
  const controls=actions(link(mission(r.match.name),recordUrl(r.match),'text-link','external'));
  if(r.other&&focus)controls.append(button('All exchanges',()=>{
    document.getElementById('inspector').close();focus(r);
  },'small','filter'));
  inspect(label,factList(facts),controls);
}

// A narrow, cancellable feed. A player kill and the victim's death are two
// perspectives on one event, so both read the same recorded body region.
export function combatActivity(api,scope,signal,person){
  const single=!!(person||scope.session);
  const mode=select('Combat events',filters,'outcomes');
  const {input,wrap}=search('Find a player, unit or weapon');
  input.maxLength=100;
  const results=el('div','combat-results');
  let contact;
  const contactName=el('span');
  const clear=button(contactName,()=>{contact=null;clear.hidden=true;wrap.hidden=false;reset();input.focus();},'small','close');
  clear.hidden=true;clear.setAttribute('aria-label','Clear opponent filter');
  function focus(r){
    contact=r;
    input.value='';mode.value='all';wrap.hidden=true;
    contactName.textContent=opponent(r);
    clear.setAttribute('aria-label','Clear opponent filter · '+opponent(r));clear.hidden=false;
    reset();clear.focus();
  }
  const count=muted('');count.setAttribute('role','status');
  const more=button('Show more',()=>load(false),'small','plus');more.hidden=true;
  const panel=surface(title('Activity',help('Activity',
    'Hits show the body part recorded for that impact. Kills and deaths show the body part of the hit credited by the game. An earlier wound can receive credit later. A dash means there was no recorded location. Times are elapsed from the session start.')),
    el('div','toolbar',clear,wrap,mode),results,el('div','pager',count,more));
  panel.classList.add('combat-activity');
  const columns=[
    ...(single?[]:[{label:'Mission',cell:r=>stack(link(mission(r.match.name),recordUrl(r.match),'strong'),date(r.match.startedAt))}]),
    {label:'Elapsed',cls:'event-time',cell:r=>elapsed(r.seconds)},
    {label:'Event',cell:r=>{
      const b=button(eventLabel(r),()=>inspectImpact(r,contact?null:focus),'inline');
      b.setAttribute('aria-haspopup','dialog');
      b.setAttribute('aria-label',[eventLabel(r),opponent(r),regionName(r.region),elapsed(r.seconds)].filter(Boolean).join(' · '));
      return b;
    }},
    {label:'Player or unit',cell:r=>person&&r.kind==='player'?person(r.other,opponent(r)):opponent(r)},
    {label:'Hit location',cls:'hit-location',cell:r=>regionName(r.region)??dash},
    {label:'Weapon',cell:r=>resource(r.weapon,dash)}
  ];
  let request,timer,next,shown=0;
  async function load(reset){
    if(signal.aborted)return;
    request?.abort();request=new AbortController();
    const current=request.signal;
    if(reset){shown=0;next=null;results.replaceChildren();more.hidden=true;}
    more.disabled=true;count.textContent='Loading…';panel.setAttribute('aria-busy','true');
    try{
      const currentScope=contact&&!single?{identity:scope.identity,server:contact.match.server,session:contact.match.session}:scope;
      const params=query({...currentScope,kind:mode.value,search:input.value.trim(),cursor:next,opponent:contact?.other});
      const page=await get(api+'/player/activity?'+params,current);
      if(current.aborted||signal.aborted)return;
      if(page.events.length){
        const cells=[...columns];
        if(['dealt','received','all'].includes(mode.value))
          cells.push({label:'Damage',cls:'numeric',cell:r=>num(r.damage,1)});
        results.append(table('Combat activity',cells,page.events));
      }else if(reset)results.append(empty('No matching events.'));
      shown+=page.events.length;next=page.next;
      count.textContent=shown?num(shown)+(shown===1?' event':' events')+(next?' shown':''):'';
      more.hidden=!next;
    }catch(error){
      if(signal.aborted||current.aborted)return;
      count.replaceChildren(actions(error.message,button('Retry',()=>load(reset),'small','refresh')));
      more.hidden=true;
    }finally{
      if(!current.aborted){panel.removeAttribute('aria-busy');more.disabled=false;}
    }
  }
  function reset(){clearTimeout(timer);void load(true);}
  mode.onchange=reset;
  input.oninput=()=>{request?.abort();clearTimeout(timer);timer=setTimeout(reset,250);};
  input.onkeydown=e=>{if(e.key==='Enter')reset();};
  signal.addEventListener('abort',()=>{request?.abort();clearTimeout(timer);},{once:true});
  void load(true);
  return panel;
}
