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
  roles:'Roles',sessions:'Missions',participation:'Participation',discord:'Discord roles',media:'Media',records:'Records'};
export const symbols={overview:'overview',combat:'missions',weapons:'weapon',medical:'medical',mobility:'vehicle',roles:'shield',
  sessions:'calendar',participation:'clock',discord:'chat',media:'media',records:'book'};

export function statGroups(p,onlyTitle){
  const {service:s,totals:t,endings:e,coverage:c,bests}=p;
  const flag=(n,partial)=>n==null?dash:(partial?'≥ ':'')+num(n);
  const best=key=>[bests[key]?.value,metres,bests[key]?.match];
  const seen=e.conscious+e.unconscious+e.dead;
  const all=[];
  function group(section,title,rows,hint){
    if(onlyTitle&&title!==onlyTitle)return;
    all.push({section,title,hint,rows:rows.map(([label,n,format=num,match])=>({label,value:format(n),amount:n,match}))});
  }
  group('combat','Enemy players',[
    ['Kills',s.enemyPlayerKills],['Kill assists',s.killAssists],['Incapacitations caused',s.enemyIncapacitations],
    ['Deaths to players',s.deathsToEnemyPlayers],['Longest kill',...best('longestPlayerKillMetres')],
    ['Longest shot',...best('longestPlayerShotMetres')],['First player kills',s.firstPlayerKill]
  ],'First player kills count missions where you were first to kill an enemy player.');
  group('combat','Enemy AI',[
    ['Kills',s.enemyAIKills],['Kill assists',s.aiKillAssists],['Incapacitations caused',s.enemyAIIncapacitations],
    ['Deaths to AI',s.deathsToEnemyAI],['Longest kill',...best('longestAIKillMetres')],
    ['Longest shot',...best('longestAIShotMetres')]
  ]);
  group('combat','Kill details',[
    ['Headshot kills',s.headshotKills],['Explosive kills',s.explosiveKills],['Melee kills',s.meleeKills],
    ['Close range · under 10 m',s.closeQuartersKills],['Long range · over 300 m',s.longRangeKills],
    ['First kill of the mission',s.firstKill],['Longest kill streak',s.longestKillStreak,num,bests.longestKillStreak?.match]
  ],'Player and AI kills. Headshots require a confirmed lethal head hit. First kill counts missions where you scored the opening enemy kill. Streaks span one life.');
  group('combat','Explosives',[
    ['Frag grenades thrown',s.fragThrows],['Smoke grenades thrown',s.smokeThrows],['Other throws',s.otherThrows],
    ['Grenade launcher shots',s.grenadeLauncherShots],['Rockets fired',s.rocketLauncherShots],
    ['Mines placed',s.minesPlaced],['Charges placed',s.chargesPlaced]
  ],'Launcher rounds count toward match shots. Throws are separate. Placements count completed actions.');
  group('combat','Damage & losses',[
    ['Damage dealt',s.damageDealt,n=>num(n,1)],['Damage received',s.damageReceived,n=>num(n,1)],
    ['Match deaths',s.matchDeaths],['Vehicles destroyed',s.vehicleKills],['Vehicle destruction assists',s.vehicleAssists],
    ['Shots fired',s.matchShots],['Aiming down sights',s.adsSeconds,duration]
  ],'Damage includes overkill, multiple hit zones and friendly damage. Deaths include all causes during the match.');
  group('combat','Friendly fire',[
    ['Player kills',s.friendlyPlayerKills],['AI kills',s.friendlyAIKills],['Friendly vehicles destroyed',s.friendlyVehiclesDestroyed],
    ['Damage dealt',s.friendlyDamageDealt,n=>num(n,1)],['Damage received',s.friendlyDamageReceived,n=>num(n,1)],
    ['Deaths to players',s.deathsToFriendlyPlayers],['Deaths to AI',s.deathsToFriendlyAI]
  ]);
  group('combat','Session totals',[
    ['Player kills',t.kills],['AI kills',t.aiKills],['Team kills',t.teamKills],['Deaths',t.deaths],
    ['Deaths to players',t.deathsByPlayers],['Deaths to AI',t.deathsByAI],['Shots fired',t.shots],['Grenades thrown',t.grenades]
  ],'Original counters across recorded phases. Kills include friendly targets. These overlap the match breakdowns.');
  group('medical','Teammates',[
    ['Confirmed revives',s.confirmedRevives],['Distinct patients',s.patients,n=>flag(n,c.patientsIncomplete)],['Bandages',s.friendlyBandages],
    ['Tourniquets',s.friendlyTourniquets],['Saline',s.friendlySaline],['Morphine',s.friendlyMorphine],
    ['Treatments while unconscious',s.unconsciousTreatments],['Casualties loaded',s.casualtiesLoaded,n=>flag(n,c.supportIncomplete)]
  ],'Revives require explicit game credit. Repeat treatments on one player count as one distinct patient across the selected missions.');
  group('medical','Self-care',[
    ['Bandages',s.selfBandages],['Tourniquets',s.selfTourniquets],['Saline',s.selfSaline],['Morphine',s.selfMorphine]
  ]);
  group('medical','Condition',[
    ['Alive',s.aliveSeconds,duration],['Unconscious',s.unconsciousSeconds,duration],['Incapacitations',s.incapacitations],
    ['Recoveries',s.recoveries],['Bandages on others · session',t.bandagesOthers]
  ],'Alive time includes unconscious time. Recoveries are changes in your own condition.');
  group('medical','Mission endings',[
    ['Conscious',seen?e.conscious:null],['Unconscious',seen?e.unconscious:null],['Dead',seen?e.dead:null],
    ['Survival rate',e.conscious+e.unconscious,n=>percent(n,seen)]
  ],'Only complete final snapshots with a known end state count. Both conscious and unconscious players survived.');
  group('mobility','Distance',[
    ['On foot',t.walkMetres,distance],['Sprint distance',s.sprintMetres,distance],['Driving',t.driveMetres,distance],
    ['Piloting',t.pilotMetres,distance],['As a passenger',s.passengerMetres,distance]
  ],'Sampled distances. Sprinting is part of distance on foot.');
  group('mobility','Vehicle time',[
    ['Driver',s.driverSeconds,duration],['Pilot',s.pilotSeconds,duration],['Gunner',s.gunnerSeconds,duration],
    ['Passenger',s.passengerSeconds,duration]
  ],'Pilot time includes time on the ground. Passenger time excludes gunner seats.');
  group('mobility','Logistics',[
    ['Passenger-kilometres',s.transportedPlayerMetres,n=>n==null?dash:num(n/1000,2)],
    ['Vehicles repaired',s.vehiclesRepaired,n=>flag(n,c.supportIncomplete)],
    ['Vehicles refueled',s.vehiclesRefueled,n=>flag(n,c.supportIncomplete)],
    ['Casualties loaded',s.casualtiesLoaded,n=>flag(n,c.supportIncomplete)]
  ],'Passenger-kilometres multiply distance by the number of players carried. Repair, refuel and loading count each target once per mission.');
  group('roles','Command & comms',[
    ['Missions played',p.sessions],['Time played',t.playSeconds,duration],['Group leader',t.leaderMissions],
    ['Mission commander',t.commanderMissions],['Radio time',t.radioSecondsClientReported,duration]
  ],'Leadership counts once per mission. Radio time is reported by the client.');
  return all;
}
