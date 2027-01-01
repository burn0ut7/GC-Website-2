import {factionName} from './faction-name.mjs';
import {slotLabel} from './mission-presentation.mjs';
import {sum} from './player-stats.mjs';

export const statusLabels={running:'In progress',completed:'Completed',idle:'Last seen empty',incomplete:'Incomplete',
  interrupted:'Interrupted',crashed:'Crashed',recorded:'Recorded',pregame:'Lobby'};
export const faction=(meta,key)=>key?factionName(meta.factions?.find(f=>f.key===key)?.name,key):'';
export const participant=(id,section='overview')=>'#player/'+encodeURIComponent(id)+'/'+section;
export const phaseName=phase=>({PREGAME:'Lobby',SLOTTING:'Role selection',BRIEFING:'Briefing',GAME:'Match',POSTGAME:'After action'})[phase]||phase;
export function periods(meta){
  const phases=meta.phases||[];
  return phases.map((phase,i)=>{
    const end=phases[i+1]?.sessionSeconds??meta.observedSeconds;
    const measured=end!=null&&phase.sessionSeconds!=null&&end>=phase.sessionSeconds;
    return {...phase,seconds:measured?end-phase.sessionSeconds:null};
  });
}
export function matchLength(meta){
  const playing=periods(meta).filter(p=>p.phase==='GAME');
  return playing.length?sum(...playing.map(p=>p.seconds)):null;
}
export function sessionOutcome(meta,status){
  const winners=(meta.winningFactions||[]).map(key=>{
    const name=meta.factions?.find(faction=>faction.key===key)?.name;
    return factionName(name,key);
  });
  if(meta.outcomeLabel){
    if(!winners.length)return ['Outcome',meta.outcomeLabel];
    return ['Outcome',winners.join(' & ')+' · '+meta.outcomeLabel];
  }
  if(winners.length)return [winners.length===1?'Winning team':'Winning teams',winners.join(' & ')];
  if(status==='idle' && (!meta.outcome||meta.outcome==='unknown'))return ['Outcome','Unrecorded'];
  if(status==='incomplete' && (!meta.outcome||meta.outcome==='unknown'))return ['Outcome','Incomplete'];
  if((!meta.outcome||meta.outcome==='unknown')&&(status==='running'||meta.status==='running'||meta.status==='pregame'))return ['Outcome','Pending'];
  const labels={draw:'Draw',failed:'Mission failed',failure:'Mission failed',defeat:'Defeat',complete:'Mission complete',victory:'Victory (winner unrecorded)',unknown:'Outcome unrecorded'};
  return ['Outcome',labels[meta.outcome]||meta.outcome||'Outcome unrecorded'];
}

export function range(p){
  return Math.max(p.bests.longestPlayerKillMetres?.value||0,p.bests.longestAIKillMetres?.value||0)||null;
}
export const kills=p=>sum(p.service.enemyPlayerKills,p.service.enemyAIKills);
export const assists=p=>sum(p.service.killAssists,p.service.aiKillAssists);
export function playersFor(report,meta){
  return (report.players??[]).map(p=>({...p,name:p.name||p.identity,sessions:1,
    team:faction(meta,p.faction),job:p.role?slotLabel({prefab:p.role}):'',
    unit:[faction(meta,p.faction),p.group].filter(Boolean).join(' · ')}));
}

export function combine(players,totals,report){
  const service={},bests={},coverage={},endings={conscious:0,unconscious:0,dead:0};
  const weaponRows=new Map();
  for(const p of players){
    for(const [key,n] of Object.entries(p.service)){
      if(n==null || key==='patients')continue;
      if(key==='longestKillStreak')service[key]=Math.max(service[key]??0,n);
      else service[key]=(service[key]??0)+n;
    }
    for(const [key,best] of Object.entries(p.bests)){
      if(best.value>(bests[key]?.value??0))bests[key]=best;
    }
    for(const key of Object.keys(endings))endings[key]+=p.endings[key]??0;
    for(const key of ['patientsIncomplete','supportIncomplete','weaponKillsIncomplete','partial'])
      coverage[key]||=!!p.coverage[key];
    for(const w of p.weapons??[]){
      const group=weaponRows.get(w.weapon)??{weapon:w.weapon,users:[]};
      group.users.push({player:p,...w});
      for(const key of ['rounds','players','ai'])if(w[key]!=null)group[key]=(group[key]??0)+w[key];
      weaponRows.set(w.weapon,group);
    }
  }
  // A patient seen by two medics counts once. Only the server can deduplicate safely.
  if(report.patients!=null)service.patients=report.patients;
  return {totals,service,bests,coverage,endings,sessions:players.length,regions:report.regions??{},weapons:[...weaponRows.values()]};
}

export function activityBins(activity,type,seconds){
  // Aggregate whole minutes so every plotted bar opens exactly the same event range.
  const minutes=activity.filter(a=>a.type===type);
  const end=minutes.reduce((last,a)=>Math.max(last,a.minute+1),Math.max(1,Math.ceil((seconds||0)/60)));
  const step=Math.max(1,Math.ceil(end/40));
  const bins=Array.from({length:Math.ceil(end/step)},(_,i)=>({start:i*step*60,end:(i+1)*step*60,value:0}));
  for(const a of minutes)bins[Math.floor(a.minute/step)].value+=a.count;
  return bins;
}
