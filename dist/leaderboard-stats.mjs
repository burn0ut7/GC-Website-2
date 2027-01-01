import {num} from './admin-ui.mjs';
import {statCatalog,measurement,aid,sum,metres,duration,resource,headings} from './player-stats.mjs';
import {slotLabel} from './mission-presentation.mjs';
import {factionName} from './faction-name.mjs';
import {regionKeys,regionName} from './hit-locations.mjs';

export const presets={
  overview:['Overview','enemyKills','matchDeaths','kd','assists','longestKill','sessions','total.playSeconds'],
  players:['Player combat','enemyPlayerKills','deathsToEnemyPlayers','playerKd','killAssists','longestPlayerKillMetres','firstPlayerKill'],
  ai:['AI combat','enemyAIKills','deathsToEnemyAI','aiKd','aiKillAssists','longestAIKillMetres','enemyAIIncapacitations'],
  records:['Combat records','longestKill','longestShot','longestKillStreak','firstKill','headshotKills','longRangeKills'],
  damage:['Damage','damageDealt','damageReceived','enemyIncapacitations','friendlyDamageDealt','friendlyDamageReceived'],
  friendly:['Friendly fire','friendlyPlayerKills','friendlyAIKills','friendlyDamageDealt','friendlyDamageReceived','deathsToFriendlyPlayers','deathsToFriendlyAI','friendlyVehiclesDestroyed'],
  explosives:['Explosives','explosiveKills','total.grenades','fragThrows','smokeThrows','grenadeLauncherShots','rocketLauncherShots','minesPlaced'],
  weapons:['Weapons','enemyKills','enemyPlayerKills','enemyAIKills','total.shots','matchShots','adsSeconds'],
  ammunition:['Ammunition','total.shots','matchShots','grenadeLauncherShots','rocketLauncherShots'],
  aid:['Medical','treatments','total.bandagesOthers','patients','friendlyBandages','friendlySaline','friendlyMorphine','friendlyTourniquets','casualtiesLoaded'],
  survival:['Survival','survival','deathlessRate','deathlessMissions','end.conscious','end.unconscious','end.dead','recoveries','aliveSeconds'],
  mobility:['Movement','total.walkMetres','sprintMetres','total.driveMetres','total.pilotMetres','passengerMetres','transportedPlayerMetres'],
  vehicles:['Vehicles','vehicleKills','vehicleAssists','total.driveMetres','total.pilotMetres','vehiclesRepaired','vehiclesRefueled','driverSeconds','pilotSeconds'],
  roles:['Roles','total.leaderMissions','total.commanderMissions','total.radioSecondsClientReported','sessions','total.playSeconds'],
  locations:['Hit locations','hits','received','headshotKills','damageDealt','damageReceived'],
  session:['Session totals','total.kills','total.aiKills','total.deaths','total.teamKills','total.shots','total.grenades']
};
export const maxColumns=8,maxSorts=3;
const labels={
  sessions:'Missions','total.playSeconds':'Play time',matchDeaths:'Deaths',killAssists:'Player assists',aiKillAssists:'AI assists',
  enemyPlayerKills:'Player kills',enemyAIKills:'AI kills',deathsToEnemyPlayers:'Deaths to players',deathsToEnemyAI:'Deaths to AI',
  enemyIncapacitations:'Players downed',enemyAIIncapacitations:'AI downed',firstKill:'First kills',firstPlayerKill:'First PvP kills',
  longestPlayerKillMetres:'Player kill range',longestAIKillMetres:'AI kill range',longestPlayerShotMetres:'Player shot range',
  longestAIShotMetres:'AI shot range',longestKillStreak:'Kill streak',longRangeKills:'Kills over 300 m',closeQuartersKills:'Kills under 10 m',
  headshotKills:'Headshot kills',vehicleKills:'Vehicles destroyed',vehicleAssists:'Vehicle assists',
  friendlyDamageDealt:'Friendly damage dealt',friendlyDamageReceived:'Friendly damage taken',friendlyPlayerKills:'Friendly player kills',
  friendlyAIKills:'Friendly AI kills',deathsToFriendlyPlayers:'Killed by teammates',deathsToFriendlyAI:'Killed by friendly AI',
  friendlyVehiclesDestroyed:'Friendly vehicles lost',friendlyBandages:'Bandages given',friendlyTourniquets:'Tourniquets given',
  friendlySaline:'Saline given',friendlyMorphine:'Morphine given',selfBandages:'Self bandages',selfTourniquets:'Self tourniquets',
  selfSaline:'Self saline',selfMorphine:'Self morphine',patients:'Patients',unconsciousTreatments:'Unconscious treatments',
  'total.kills':'Player kills · session','total.aiKills':'AI kills · session','total.deaths':'Deaths · session',
  'total.shots':'Shots · session','total.deathsByPlayers':'Deaths to players · session','total.deathsByAI':'Deaths to AI · session',
  'total.grenades':'Grenades thrown','total.bandagesOthers':'Bandages given · session',matchShots:'Match shots',adsSeconds:'ADS time',transportedPlayerMetres:'Passenger-km',
  grenadeLauncherShots:'Launcher shots',fragThrows:'Frags thrown',smokeThrows:'Smokes thrown','end.unconscious':'Ended unconscious',
  'end.conscious':'Ended conscious','end.dead':'Ended dead',unconsciousSeconds:'Time unconscious',pairedMissions:'K/D missions'
};
const ratioKeys=new Set(['kd','playerKd','aiKd']);
const collator=new Intl.Collator(undefined,{sensitivity:'base',numeric:true});
const clean=s=>String(s).toLowerCase().normalize('NFKD').replace(/\p{M}/gu,'').replace(/[^\p{L}\p{N}]+/gu,' ').trim();
const big=(a,b)=>a==null?b:b==null?a:Math.max(a,b);
function sumRegions(player,field){
  const rows=Object.values(player.regions??{});
  return rows.length?rows.reduce((n,r)=>n+(r[field]??0),0):null;
}

// Keep share links within the server's query limit even with eight long prefab
// paths and three sorts. Use the full resource identity for grouping and search.
function resourceKey(id){
  if(/^[\w.-]{1,38}$/.test(id))return id;
  let a=0,b=0;
  for(let i=0;i<id.length;i++){
    a=Math.imul(a,31)+id.charCodeAt(i);
    b=Math.imul(b,131)+id.charCodeAt(i);
  }
  return '~'+(a>>>0).toString(36)+'-'+(b>>>0).toString(36);
}

// A resource may move between folders across mod versions. When present, its
// Reforger GUID identifies the same equipment independent of its historic path.
const prefabId=path=>path?.match(/^\{[0-9a-f]{16}\}/i)?.[0].toLowerCase()??path?.toLowerCase()??'';

export function catalog(players){
  const fields=new Map(),subjects={weapons:new Map(),ammunition:new Map(),roles:new Map(),locations:new Map()};
  function add(key,label,group,read,format=num,extra={}){
    const aliases=ratioKeys.has(key)?'kd kill death ratio':key==='adsSeconds'?'aiming down sights':key==='survival'?'survived':'';
    const terms=clean([label,group,extra.original,headings[extra.section],aliases].filter(Boolean).join(' '));
    fields.set(key,{key,label,group,read,format,terms,...extra});
  }
  add('enemyKills','Enemy kills','Overview',p=>sum(p.service.enemyPlayerKills,p.service.enemyAIKills));
  add('assists','Kill assists','Overview',p=>sum(p.service.killAssists,p.service.aiKillAssists));
  add('longestKill','Longest kill','Overview',p=>big(p.bests.longestPlayerKillMetres?.value,p.bests.longestAIKillMetres?.value),metres);
  add('longestShot','Longest shot','Overview',p=>big(p.bests.longestPlayerShotMetres?.value,p.bests.longestAIShotMetres?.value),metres);
  add('treatments','Treatments given','Medical',p=>aid(p.service));
  add('hits','Hits dealt','Hit locations',p=>sumRegions(p,'dealt'));
  add('received','Hits received','Hit locations',p=>sumRegions(p,'received'));
  for(const group of statCatalog){
    for(const def of group.rows){
      const key=def.key;
      if(fields.has(key))continue;
      add(key,labels[key]??def.label,group.title,p=>measurement(p,key),def.format,
        {section:group.section,original:def.label,partial:def.partial,hint:group.hint});
    }
  }
  for(const region of regionKeys){
    const title=regionName(region),keys=[];
    for(const [key,label] of [['dealt','Hits dealt'],['received','Hits received'],['damageDealt','Damage dealt'],
      ['damageReceived','Damage received'],['kills','Kills'],['deaths','Deaths']]){
      const id='region.'+region+'.'+key;
      add(id,title+' · '+label,'Hit locations',p=>Object.keys(p.regions??{}).length?p.regions[region]?.[key]??0:null,
        key.startsWith('damage')?n=>num(n,1):num,{section:'combat'});
      keys.push(id);
    }
    subjects.locations.set(region,{title,keys});
  }
  function resources(kind,list,idOf,labelOf,metrics){
    const choices=new Map();
    for(const player of players){
      for(const item of player[list]??[]){
        const id=idOf(item);
        if(!id)continue;
        if(!choices.has(id))choices.set(id,{title:labelOf(item),rows:new Map()});
        const rows=choices.get(id).rows,previous=rows.get(player.identity);
        if(!previous)rows.set(player.identity,item);
        else{
          const row={...previous};
          for(const [field] of metrics)if(item[field]!=null)row[field]=(row[field]??0)+item[field];
          rows.set(player.identity,row);
        }
      }
    }
    const ordered=[...choices].sort((a,b)=>collator.compare(a[1].title,b[1].title));
    for(const [id,{title,rows}] of ordered){
      const keys=[];
      let prefix=list+'.'+resourceKey(id);
      if(subjects[kind].has(prefix))prefix=list+'.'+id;
      for(const [field,label,format] of metrics){
        const key=prefix+'.'+field;
        const read=p=>{
          const row=rows.get(p.identity);
          if(!row)return null;
          if(field!=='kills')return row[field];
          return row.players==null&&row.ai==null?null:(row.players??0)+(row.ai??0);
        };
        add(key,title+' · '+label,list==='factions'?'Factions':presets[kind][0],read,format,
          {section:kind,subject:title,short:label,original:id,partial:list==='weapons'&&field!=='rounds'?'weaponKillsIncomplete':null});
        keys.push(key);
      }
      subjects[kind].set(prefix,{title:list==='factions'?'Faction · '+title:title,keys});
    }
  }
  resources('weapons','weapons',w=>prefabId(w.weapon),w=>resource(w.weapon),
    [['kills','Kills'],['players','Player kills'],['ai','AI kills'],['rounds','Rounds']]);
  resources('ammunition','ammunition',a=>JSON.stringify([prefabId(a.projectile),prefabId(a.magazine)]),
    a=>[resource(a.projectile,'Projectile'),resource(a.magazine,'Magazine')].join(' · '),[['rounds','Rounds']]);
  // Compare the same role across factions and loadouts, e.g. one Medic column.
  resources('roles','roles',r=>slotLabel(r).trim().toLowerCase(),slotLabel,[['seconds','Time',duration],['selections','Selections']]);
  resources('roles','factions',r=>r.faction,r=>factionName(r.faction)||r.faction,[['seconds','Time',duration]]);
  return {fields,subjects};
}

export function searchFields(fields,input){
  const words=clean(input).split(' ');
  return [...fields.values()].filter(f=>words.every(w=>f.terms.includes(w)));
}

export function readValue(field,p){
  const n=field.read(p);
  if(!Number.isFinite(n))return null;
  // Sort and tie on the precision actually shown for ratios.
  if(ratioKeys.has(field.key))return Math.round(n*100)/100;
  if(field.key==='survival'||field.key==='deathlessRate')return Math.round(n*1000)/1000;
  return n;
}

export function changeOrder(previous,key,extend){
  const current=previous.find(x=>x.key===key);
  const next={key,asc:current?!current.asc:false};
  if(!extend)return [next];
  if(current)return previous.map(s=>s.key===key?next:s);
  return [...previous.slice(0,maxSorts-1),next];
}

// The ranking population includes every qualifying player, before text search
// or pagination. A missing value always follows a measured zero in both directions.
export function standings(players,fields,order,minMissions=1,limits=new Map()){
  const sorted=players.filter(p=>{
    if(p.sessions<minMissions)return false;
    for(const [key,{min,max}] of limits){
      const field=fields.get(key),n=readValue(field,p);
      if(n==null||min!=null&&n<min*unit(field).scale||max!=null&&n>max*unit(field).scale)return false;
    }
    return true;
  }).map(player=>({
    player,values:order.map(s=>readValue(fields.get(s.key),player)),rank:null
  }));
  function compare(a,b){
    for(let i=0;i<order.length;i++){
      const x=a.values[i],y=b.values[i];
      if(x===y)continue;
      if(x==null||y==null)return x==null?1:-1;
      return order[i].asc?x-y:y-x;
    }
    return 0;
  }
  sorted.sort((a,b)=>compare(a,b)||collator.compare(a.player.name,b.player.name)||
    a.player.identity.localeCompare(b.player.identity));
  sorted.forEach((row,i)=>{
    if(row.values[0]!=null)row.rank=i&&!compare(row,sorted[i-1])?sorted[i-1].rank:i+1;
  });
  return sorted;
}

export function findPlayers(sorted,term){
  const q=clean(term);
  if(!q)return sorted;
  return sorted.filter(({player})=>clean(player.name).includes(q)||clean(player.identity).includes(q));
}

export function unit(field){
  if(field.format===duration)return {name:'h',scale:3600};
  if(field.key==='survival'||field.key==='deathlessRate')return {name:'%',scale:0.01};
  if(field.key==='transportedPlayerMetres')return {name:'km',scale:1000};
  if(field.format===metres||field.key.endsWith('Metres'))return {name:'m',scale:1};
  return {name:'',scale:1};
}

export function readLimits(params,columns){
  const limits=new Map();
  const parse=value=>value?.trim()&&Number.isFinite(+value)&&+value>=0&&+value<=1e20?+value:null;
  columns.forEach((key,i)=>{
    const min=parse(params.get('min'+i)),max=parse(params.get('max'+i));
    if((min!=null||max!=null)&&!(min!=null&&max!=null&&min>max))limits.set(key,{min,max});
  });
  return limits;
}
