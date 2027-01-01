import {el,button,compact,actions,title,surface,muted,search,select,get,query,table,num,empty,stack} from './admin-ui.mjs';
import {inspect,factList} from './player-panels.mjs';
import {elapsed,eventSummary} from './session-events.mjs';
import {eventLocation} from './hit-locations.mjs';

const detailName=key=>key.replace(/([a-z])([A-Z])/g,'$1 $2').replace(/^./,c=>c.toUpperCase());
function eventDetails(event,label,region){
  const rows=region?[['Hit location',region]]:[];
  for(const [key,value] of Object.entries(event)){
    if(key==='hitRegion'||value==null||value===''||(value===-1&&['distanceMetres','damageType'].includes(key)))continue;
    rows.push([detailName(key),typeof value==='object'?JSON.stringify(value):String(value)]);
  }
  inspect(label,el('div','event-detail',factList(rows)));
}

export function timeline({s,people,person},adminOnly,filters,signal){
  const types=s.summary?.eventTypes??{};
  const {input,wrap}=search('Find a player, weapon or event',filters.get('search')||'');
  input.maxLength=160;
  const options=Object.keys(types).filter(k=>k!=='admin'||s.adminEvents).sort().map(k=>[k,eventSummary({type:k}).label]);
  const type=select('Event type',[['','All events'],...options],filters.get('type'));
  const player=select('Participant',[['','All players'],...people.map(p=>[p.identity,p.name])],filters.get('identity'));
  const routine=compact('Include routine admin actions','tools',()=>{
    routine.setAttribute('aria-pressed',String(routine.getAttribute('aria-pressed')!=='true'));reset();
  });
  let sequence=adminOnly&&s.adminEvents?Number(filters.get('sequence')):0;
  if(!Number.isInteger(sequence)||sequence<1||sequence>2147483647)sequence=0;
  routine.setAttribute('aria-pressed',String(!!sequence||filters.get('routine')==='true'));
  const results=el('div','timeline-result');
  const controls=el('div','toolbar',wrap,adminOnly?null:type,player,s.adminEvents&&types.admin?routine:null);
  const more=button('Show more',()=>load(false),'small','plus');
  const count=muted('');count.setAttribute('role','status');more.hidden=true;
  const panel=surface(title(adminOnly?'Admin actions':'Timeline'),controls,results,el('div','pager',count,more));
  const selection=button('Selected event',reset,'time-filter','close');
  selection.setAttribute('aria-label','Clear selected event');
  if(sequence)panel.firstChild.append(selection);
  let from=Number(filters.get('fromSeconds')),before=Number(filters.get('beforeSeconds'));
  if(Number.isFinite(before)&&before>from&&from>=0){
    const clear=button(elapsed(from)+' – '+elapsed(before),()=>{from=before=0;clear.remove();reset();},'time-filter','close');
    clear.setAttribute('aria-label','Clear time filter '+clear.textContent);
    panel.firstChild.append(clear);
  }else from=before=0;
  const base='/api/session-data/missions/'+s.serverId+'/'+s.sessionId;
  const locations=adminOnly?{}:get(base+'/hit-locations',signal).catch(()=>({}));
  let index={};
  let request,timer,cursor=0,shown=0;
  const side=(event,key)=>{
    const id=event[key],name=event[key+'Name']||event[key+'Kind'];
    return id||name?person(id,name):null;
  };
  const cols=[
    {label:'Elapsed',cls:'event-time',cell:r=>elapsed(r.sessionSeconds)},
    {label:'Event',cell:r=>{
      const {label,context}=eventSummary(r);
      const region=eventLocation(r,index);
      const open=button(label,()=>eventDetails(r,label,region),'inline');
      open.setAttribute('aria-haspopup','dialog');
      return stack(open,[region,context].filter(Boolean).join(' · '));
    }},
    {label:'Participants',cell:r=>{
      const actor=side(r,'actor'),target=side(r,'target');
      return el('div','event-people',actor,actor&&target?muted(' → '):null,target);
    }}
  ];
  async function load(first){
    if(signal.aborted)return;
    request?.abort();request=new AbortController();
    const current=request.signal;
    const values={type:adminOnly?'admin':type.value,identity:player.value,search:input.value.trim(),
      fromSeconds:before?from:null,beforeSeconds:before||null};
    const routineOn=s.adminEvents&&routine.getAttribute('aria-pressed')==='true';
    const state=query({...values,routine:routineOn||null,sequence:sequence||null});
    history.replaceState(null,'','#'+(adminOnly?'admin':'timeline')+(state?'?'+state:''));
    if(first){cursor=sequence?sequence-1:0;shown=0;results.replaceChildren();}
    count.textContent='Loading…';more.disabled=true;
    panel.setAttribute('aria-busy','true');
    try{
      const [data,regions]=await Promise.all([get(base+'/events?'+query({...values,afterSequence:cursor,significantAdminOnly:!routineOn||null}),current),locations]);
      index=regions;
      if(current.aborted||signal.aborted)return;
      if(data.events.length){
        const chunk=table('Events',cols,data.events,{pageSize:100});
        if(first&&sequence&&data.events[0].sequence===sequence)
          chunk.querySelector('tbody tr').setAttribute('aria-current','true');
        results.append(chunk);
      }else if(first)results.append(empty('No matching events.'));
      shown+=data.events.length;cursor=data.nextAfterSequence;more.hidden=cursor==null;
      count.textContent=shown?num(shown)+(shown===1?' event':' events')+(cursor==null?'':' shown'):'';
    }catch(error){
      if(current.aborted||signal.aborted)return;
      count.replaceChildren(actions(error.message,button('Retry',()=>load(first),'small','refresh')));
      more.hidden=true;
    }finally{
      if(!current.aborted){panel.removeAttribute('aria-busy');more.disabled=false;}
    }
  }
  function reset(){clearTimeout(timer);sequence=0;selection.remove();void load(true);}
  input.oninput=()=>{request?.abort();clearTimeout(timer);timer=setTimeout(reset,250);};
  input.onkeydown=e=>{if(e.key==='Enter')reset();};
  type.onchange=player.onchange=reset;
  signal.addEventListener('abort',()=>{clearTimeout(timer);request?.abort();},{once:true});
  void load(true);
  return panel;
}
