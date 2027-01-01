import {el,actions,button,empty,get,link,metrics,muted,note,num,query,recordUrl,search,select,stack,surface,table,title} from './admin-ui.mjs';
import {date,mission} from './player-stats.mjs';
import {help,iconLink} from './player-panels.mjs';
import {elapsed} from './session-events.mjs';

// Name the operation independently of the result. A denied spawn is still a spawn attempt.
const names={
  'gm-enter':'Enter Game Master','game-master':'Request Game Master','gm-take-control':'Take control',
  'gm-spawn':'Spawn','gm-resupply':'Resupply','gm-delete':'Delete','gm-move':'Move','gm-teleport':'Teleport',
  'gm-heal':'Heal or repair','gear-spawn':'Spawn gear','gear-spawn-batch':'Spawn gear batch',
  'vehicle-spawn':'Spawn vehicle','gear-create-crate':'Create crate','session-log':'Mission log',
  'admin-tools':'Admin tools','admin-login':'Admin login','mission-launch':'Change mission',
  'player-ban':'Ban player','player-kick':'Kick player','player-warn':'Warn player','player-unban':'Unban player',
  'advance-phase':'Advance mission phase','apply-parameters':'Change scenario settings','mission-ending':'End mission',
  'mission-freeze':'Change mission freeze','telemetry':'Change recording','lottery-start':'Start slot lottery',
  'teleport':'Teleport player','teleport-result':'Player teleport result','teleport-group':'Teleport group',
  'teleport-group-result':'Group teleport result','unstuck':'Free stuck player','unstuck-result':'Unstuck result',
  'heal':'Heal or respawn','control-freeze':'Freeze controls','control-unfreeze':'Restore controls',
  'clothing-lock':'Lock clothing','clothing-allow':'Unlock clothing','voice-mute':'Change voice mute',
  'voice-priority':'Change voice priority','faction-unlock':'Unlock faction','faction-rules':'Change faction rules',
  'slot-make-playable':'Make unit playable','slot-create':'Create slot','slot-assign':'Assign player to slot',
  'slot-lock':'Lock slot','slot-unlock':'Unlock slot','slot-group-lock':'Change group slot locks',
  'slot-faction-lock':'Change faction slot locks','slot-scope-purge':'Clear slots','slot-free':'Vacate slot',
  'slot-remove':'Remove slot','slot-force-entry':'Force slot entry','slot-heal-respawn':'Heal or respawn slot',
  'slot-reservation':'Change reservation','slot-respawn-original':'Respawn original unit','slot-respawn-current':'Respawn current unit',
  'boundary-enable':'Enable boundaries','boundary-disable':'Disable boundaries','boundary-end':'End boundary',
  'boundary-extend':'Extend boundary','boundary-panic':'Emergency boundary override',
  'boundary-ending-set':'Set end timer','boundary-ending-extend':'Extend end timer','boundary-ending-cancel':'Cancel end timer',
  'boundary-ending-force':'Force mission end','boundary-announce-start':'Start announcement','boundary-announce-stop':'Stop announcement'
};
const actionName=code=>Object.hasOwn(names,code)?names[code]:code.replace(/^gm-/,'').replaceAll('-',' ').replace(/^./,c=>c.toUpperCase());
const outcomes={applied:'Applied',requested:'Requested',blocked:'Blocked',failed:'Failed',viewed:'Viewed',recorded:'Recorded'};
function eventTime(row){
  const at=new Date(row.occurredAt);
  const stamp=el('time','',at.toLocaleTimeString(undefined,{hour12:false}));
  stamp.dateTime=at.toISOString();
  stamp.title=at.toLocaleString(undefined,{timeZoneName:'short'});
  return stack(date(row.occurredAt/1000),stamp);
}
function eventMission(row,audit){
  const url=recordUrl(row)+(audit?'#admin?sequence='+row.sequence:'');
  const name=link(mission(row.mission),url);
  const time=el('span','gm-elapsed',elapsed(row.seconds));
  time.title='Elapsed mission time';
  return stack(name,time);
}
function eventOutcome(row){
  const style=row.outcome==='applied'?'ok':['blocked','failed'].includes(row.outcome)?'bad':'';
  const result=note(outcomes[row.outcome]||outcomes.recorded,style);
  if(!/^https:\/\/discord\.com\/channels\/\d{15,20}\/\d{15,20}\/\d{15,20}$/.test(row.discord))return result;
  return actions(result,iconLink('Open Discord log','chat',row.discord));
}

export function gmEvents(api,scope,signal){
  const saved=new URLSearchParams(location.hash.split('?')[1]);
  const {wrap,input}=search('Find a mission',(saved.get('search')||'').slice(0,120));
  input.maxLength=120;
  const action=select('GM action',[['','All actions']]);
  let selected=saved.get('action')||'';
  if(selected!=='gm-*'&&!/^[a-z][a-z0-9-]{0,63}$/.test(selected))selected='';
  const outcome=select('Result',[['','All results'],...Object.entries(outcomes)],saved.get('outcome'));
  const totals=el('div'),results=el('div','gm-results');
  const count=muted('');count.setAttribute('role','status');
  const more=button('Show more',()=>load(false),'small','plus');more.hidden=true;
  const panel=surface(title('GM events',help('GM events',
    'Times are local. The clock below each mission shows elapsed time. Choose Game Master only for editor actions. Requested means the game received a request. Recorded means the log did not confirm the result.')),
    el('div','toolbar',wrap,action,outcome),results,el('div','pager',count,more));
  const view=el('div','gm-history',totals,panel);
  let cursor,request,timer,shown=0;
  function choices(counts){
    const entries=Object.entries(counts).sort(([a,x],[b,y])=>y-x||actionName(a).localeCompare(actionName(b)));
    const native=entries.filter(([key])=>key==='game-master'||key.startsWith('gm-'));
    const gmCount=native.reduce((sum,[,n])=>sum+n,0);
    const options=[new Option('All actions','')];
    if(selected==='gm-*'||(native.length&&native.length<entries.length))
      options.push(new Option('Game Master only · '+num(gmCount),'gm-*'));
    const types=selected==='gm-*'?native.length:selected?Number(!!counts[selected]):entries.length;
    if(selected&&selected!=='gm-*'&&!Object.hasOwn(counts,selected))entries.push([selected,0]);
    action.replaceChildren(...options,...entries.map(([key,n])=>new Option(actionName(key)+' · '+num(n),key)));
    action.value=selected;
    return types;
  }
  async function load(first){
    if(signal.aborted)return;
    request?.abort();request=new AbortController();
    const current=request.signal;
    const filters={action:selected,outcome:outcome.value,search:input.value.trim()};
    const state=query(filters);
    history.replaceState(null,'','#gm'+(state?'?'+state:''));
    if(first){shown=0;cursor=null;results.replaceChildren();totals.replaceChildren();more.hidden=true;}
    panel.setAttribute('aria-busy','true');count.textContent='Loading…';more.disabled=true;
    try{
      const data=await get(api+'/player/gm-events?'+query({...scope,...filters,cursor}),current);
      if(signal.aborted||current.aborted)return;
      const types=choices(data.actions);
      totals.replaceChildren(metrics([['Events',num(data.total)],['Missions',num(data.missions)],
        ['Action types',num(types)],['Blocked',num(data.blocked)]]));
      if(data.events.length)results.append(table('GM events',[
        {label:'When',cls:'gm-when',cell:eventTime},
        {label:'Mission',cell:r=>eventMission(r,data.audit)},
        {label:'Action',cell:r=>actionName(r.action)},
        {label:'Target',cell:r=>r.target},
        {label:'Result',cell:eventOutcome}
      ],data.events));
      else if(first)results.append(empty('No matching events.'));
      shown+=data.events.length;
      cursor=data.next;more.hidden=!cursor;
      count.textContent=cursor?num(shown)+' of '+num(data.total):'';
    }catch(error){
      if(current.aborted||signal.aborted)return;
      more.hidden=true;
      count.replaceChildren(actions(error.message,button('Retry',()=>load(first),'small','refresh')));
    }finally{
      if(!current.aborted){more.disabled=false;panel.removeAttribute('aria-busy');}
    }
  }
  function reset(){clearTimeout(timer);void load(true);}
  input.oninput=()=>{request?.abort();more.disabled=true;clearTimeout(timer);timer=setTimeout(reset,250);};
  input.onkeydown=e=>{if(e.key==='Enter')reset();};
  action.onchange=()=>{selected=action.value;reset();};
  outcome.onchange=reset;
  signal.addEventListener('abort',()=>{clearTimeout(timer);request?.abort();},{once:true});
  void load(true);
  return view;
}
