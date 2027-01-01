import {num,dash} from './admin-ui.mjs';

export function duration(n){
  if(n==null)return dash;
  if(n>0&&n<1)return '<1s';
  const t=Math.floor(n),h=Math.floor(t/3600),m=Math.floor(t/60)%60;
  if(h)return num(h)+'h'+(m?' '+m+'m':'');
  return m?m+'m'+(t%60?' '+t%60+'s':''):t+'s';
}
export const metres=n=>n==null?dash:num(n,1)+' m';
export const distance=n=>n==null?dash:n>=1000?num(n/1000,2)+' km':metres(n);
export const date=n=>n==null?dash:new Date(n*1000).toLocaleDateString(undefined,{month:'short',day:'numeric',year:'numeric'});
export const sum=(...items)=>items.every(n=>n!=null)?items.reduce((a,b)=>a+b,0):null;
export function resource(value,fallback='Unknown'){
  const text=(value||'').replaceAll('\\','/').split('/').pop().replace(/^\{[0-9a-f]+\}/i,'')
    .replace(/\.(et|ent|conf)$/i,'').replace(/^(Rifle|Launcher|Pistol|SMG|MG|Projectile|Magazine|Character|Grenade)_/i,'')
    .replaceAll('_',' ').trim();
  return text||fallback;
}
export const mission=name=>name&&/\.(ent|conf)$/i.test(name)?resource(name):name||'Untitled mission';
export const aid=(s,prefix='friendly')=>sum(...['Bandages','Tourniquets','Saline','Morphine'].map(k=>s[prefix+k]));
export const percent=(part,all)=>part==null||!all?dash:num(100*part/all,1)+'%';
export const headings={overview:'Overview',combat:'Combat',weapons:'Weapons',medical:'Medical',mobility:'Movement',
  roles:'Roles',sessions:'Missions',participation:'Participation',discord:'Discord roles',gm:'GM events',media:'Media',records:'Records'};
export const symbols={overview:'overview',combat:'missions',weapons:'weapon',medical:'medical',mobility:'vehicle',roles:'shield',
  sessions:'calendar',participation:'clock',discord:'chat',gm:'tools',media:'media',records:'book'};

const ratio=n=>n==null?dash:n.toLocaleString(undefined,{minimumFractionDigits:2,maximumFractionDigits:2});
export function measurement(p,key){
  if(key==='sessions')return p.sessions;
  if(key.startsWith('total.'))return p.totals[key.slice(6)];
  if(key==='survival'||key.startsWith('end.')){
    const e=p.endings,seen=e.conscious+e.unconscious+e.dead;
    if(!seen)return null;
    return key==='survival'?(e.conscious+e.unconscious)/seen:e[key.slice(4)];
  }
  const r=p.ratios;
  if(key==='pairedMissions')return r?.missions;
  if(key==='deathlessMissions')return r?.missions?r.deathless:null;
  if(key==='deathlessRate')return r?.missions&&r.deathless!=null?r.deathless/r.missions:null;
  if(key==='kd')return r?.deaths?(r.players+r.ai)/r.deaths:null;
  if(key==='playerKd')return r?.playerDeaths?r.players/r.playerDeaths:null;
  if(key==='aiKd')return r?.aiDeaths?r.ai/r.aiDeaths:null;
  return p.service[key]??p.bests[key]?.value;
}

function definitions(){
  const all=[];
  function group(section,title,rows,hint){
    all.push({section,title,hint,rows:rows.map(([label,key,format=num,partial])=>({label,key,format,partial}))});
  }
  group('combat','Enemy players',[
    ['Kills','enemyPlayerKills'],['Kill assists','killAssists'],['Incapacitations caused','enemyIncapacitations'],
    ['Deaths to players','deathsToEnemyPlayers'],['Longest kill','longestPlayerKillMetres',metres],
    ['Longest shot','longestPlayerShotMetres',metres],['First player kills','firstPlayerKill']
  ],'First player kills count missions where you were first to kill an enemy player.');
  group('combat','Enemy AI',[
    ['Kills','enemyAIKills'],['Kill assists','aiKillAssists'],['Incapacitations caused','enemyAIIncapacitations'],
    ['Deaths to AI','deathsToEnemyAI'],['Longest kill','longestAIKillMetres',metres],
    ['Longest shot','longestAIShotMetres',metres]
  ]);
  group('combat','Kill details',[
    ['Headshot kills','headshotKills'],['Explosive kills','explosiveKills'],['Melee kills','meleeKills'],
    ['Close range · under 10 m','closeQuartersKills'],['Long range · over 300 m','longRangeKills'],
    ['First kill of the mission','firstKill'],['Longest kill streak','longestKillStreak']
  ],'Player and AI kills. Headshots require a confirmed lethal head hit. First kill counts missions where you scored the opening enemy kill. Streaks span one life.');
  group('combat','Kill ratios',[
    ['K/D','kd',ratio],['Player K/D','playerKd',ratio],['AI K/D','aiKd',ratio],['Missions counted','pairedMissions']
  ],'K/D counts enemy player and AI kills per match death. Player and AI ratios count only deaths to that enemy type. Only finished missions with both measurements count. No deaths means no ratio.');
  group('combat','Explosives',[
    ['Frag grenades thrown','fragThrows'],['Smoke grenades thrown','smokeThrows'],['Other throws','otherThrows'],
    ['Grenade launcher shots','grenadeLauncherShots'],['Rockets fired','rocketLauncherShots'],
    ['Mines placed','minesPlaced'],['Charges placed','chargesPlaced']
  ],'Launcher rounds count toward match shots. Throws are separate. Placements count completed actions.');
  group('combat','Damage & losses',[
    ['Damage dealt','damageDealt',n=>num(n,1)],['Damage received','damageReceived',n=>num(n,1)],
    ['Match deaths','matchDeaths'],['Vehicles destroyed','vehicleKills'],['Vehicle destruction assists','vehicleAssists'],
    ['Shots fired','matchShots'],['Aiming down sights','adsSeconds',duration]
  ],'Damage includes overkill, multiple hit zones and friendly damage. Deaths include all causes during the match.');
  group('combat','Friendly fire',[
    ['Player kills','friendlyPlayerKills'],['AI kills','friendlyAIKills'],['Friendly vehicles destroyed','friendlyVehiclesDestroyed'],
    ['Damage dealt','friendlyDamageDealt',n=>num(n,1)],['Damage received','friendlyDamageReceived',n=>num(n,1)],
    ['Deaths to players','deathsToFriendlyPlayers'],['Deaths to AI','deathsToFriendlyAI']
  ]);
  group('combat','Session totals',[
    ['Player kills','total.kills'],['AI kills','total.aiKills'],['Team kills','total.teamKills'],['Deaths','total.deaths'],
    ['Deaths to players','total.deathsByPlayers'],['Deaths to AI','total.deathsByAI'],['Shots fired','total.shots'],['Grenades thrown','total.grenades']
  ],'Original counters across recorded phases. Kills include friendly targets. These overlap the match breakdowns.');
  group('medical','Teammates',[
    ['Confirmed revives','confirmedRevives'],['Distinct patients','patients',num,'patientsIncomplete'],['Bandages','friendlyBandages'],
    ['Tourniquets','friendlyTourniquets'],['Saline','friendlySaline'],['Morphine','friendlyMorphine'],
    ['Treatments while unconscious','unconsciousTreatments'],['Casualties loaded','casualtiesLoaded',num,'supportIncomplete']
  ],'Revives require explicit game credit. Repeat treatments on one player count as one distinct patient across the selected missions.');
  group('medical','Self-care',[
    ['Bandages','selfBandages'],['Tourniquets','selfTourniquets'],['Saline','selfSaline'],['Morphine','selfMorphine']
  ]);
  group('medical','Condition',[
    ['Alive','aliveSeconds',duration],['Unconscious','unconsciousSeconds',duration],['Incapacitations','incapacitations'],
    ['Recoveries','recoveries'],['Bandages on others · session','total.bandagesOthers']
  ],'Alive time includes unconscious time. Recoveries are changes in your own condition.');
  group('medical','Mission endings',[
    ['Conscious','end.conscious'],['Unconscious','end.unconscious'],['Dead','end.dead'],
    ['Survival rate','survival',n=>percent(n,1)],['Deathless missions','deathlessMissions'],['Deathless rate','deathlessRate',n=>percent(n,1)]
  ],'Survival counts conscious and unconscious endings when the end state is known. Deathless counts finished missions with no recorded match death, using the same missions as K/D. A player can die, respawn and survive.');
  group('mobility','Distance',[
    ['On foot','total.walkMetres',distance],['Sprint distance','sprintMetres',distance],['Driving','total.driveMetres',distance],
    ['Piloting','total.pilotMetres',distance],['As a passenger','passengerMetres',distance]
  ],'Sampled distances. Sprinting is part of distance on foot.');
  group('mobility','Vehicle time',[
    ['Driver','driverSeconds',duration],['Pilot','pilotSeconds',duration],['Gunner','gunnerSeconds',duration],
    ['Passenger','passengerSeconds',duration]
  ],'Pilot time includes time on the ground. Passenger time excludes gunner seats.');
  group('mobility','Logistics',[
    ['Passenger-kilometres','transportedPlayerMetres',n=>n==null?dash:num(n/1000,2)],
    ['Vehicles repaired','vehiclesRepaired',num,'supportIncomplete'],
    ['Vehicles refueled','vehiclesRefueled',num,'supportIncomplete'],
    ['Casualties loaded','casualtiesLoaded',num,'supportIncomplete']
  ],'Passenger-kilometres multiply distance by the number of players carried. Repair, refuel and loading count each target once per mission.');
  group('roles','Command & comms',[
    ['Missions played','sessions'],['Time played','total.playSeconds',duration],['Group leader','total.leaderMissions'],
    ['Mission commander','total.commanderMissions'],['Radio time','total.radioSecondsClientReported',duration]
  ],'Leadership counts once per mission. Radio time is reported by the client.');
  return all;
}

// One field list and one measurement rule for profiles, player breakdowns and standings.
export const statCatalog=definitions();
export function formatStat(definition,n,coverage){
  if(n==null)return dash;
  const prefix=definition.partial&&coverage?.[definition.partial]?'≥ ':'';
  return prefix+definition.format(n);
}
export function statGroups(p,onlyTitle){
  return statCatalog.filter(g=>(!onlyTitle||g.title===onlyTitle)&&(g.title!=='Kill ratios'||p.ratios)).map(group=>({
    ...group,rows:group.rows.map(def=>{
      const amount=measurement(p,def.key);
      return {label:def.label,value:formatStat(def,amount,p.coverage),amount,match:p.bests[def.key]?.match};
    })
  }));
}
