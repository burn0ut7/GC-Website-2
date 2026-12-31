import {isMissionSpecificMod} from './mission-addons.mjs?v=mod-api-2';

const normalize=value=>(value ?? '').trim().toLowerCase();
const collator=new Intl.Collator(undefined,{sensitivity:'base'});
const sortFields={name:'displayName',type:'type',map:'map',author:'author',players:'maxPlayers',plays:'playCount',
  duration:'averageSeconds',last:'lastPlayedAt',added:'catalogSince',updated:'lastUpdated',modpack:'modpackSize',extra:'beyondCore'};
const maxPlayers=mission=>mission.rangeMaxPlayers ?? mission.maxPlayers;

export function packSize(size) {
  if(size?.bytes==null)return {text:'—',title:'Modpack size unavailable'};
  const gb=size.bytes/1e9;
  const amount=size.complete||size.estimated?gb:Math.floor(gb*100)/100;
  const label=amount>0&&amount<0.01?'<0.01':amount.toLocaleString(undefined,{maximumFractionDigits:2});
  const text=(size.complete?'':size.estimated?'≈ ':'≥ ')+label+' GB';
  const title=size.complete?'Workshop download size including dependencies':size.estimated?
    'Estimate from the last Workshop check':'Known download size. Some Workshop dependencies could not be verified.';
  return {text,title};
}

function matchesPlayerCount(mission,players,mode) {
  if(!players)return true;
  const max=maxPlayers(mission);
  if(!(max>0))return false;
  if(mode==='below')return max<=players;
  if(mode==='above')return max>players;
  return (mission.minPlayers ?? 1)<=players;
}

function comparePlayerCount(a,b,players,mode) {
  const left=maxPlayers(a),right=maxPlayers(b);
  if(mode==='below')return right-left;
  if(mode==='above')return left-right;
  return Math.abs(left-players)-Math.abs(right-players) || right-left;
}

export function createMissionBrowser({missions,modNames},installation=new Map(),serverNames=[]) {
  const options=new Set();
  function visibleMods(mission){
    const p=installation.get(mission.id);
    const names=p?.mods ? p.mods.map(i=>serverNames[i]) : mission.mods.map(i=>modNames[i]);
    const visible=names.filter(name=>name && (p?.beyondCore || isMissionSpecificMod({name})));
    for(const name of visible)options.add(name);
    return new Set(visible.map(normalize));
  }
  const rows=missions.map(mission=>({
    mission,name:normalize(mission.displayName),map:normalize(mission.map),author:normalize(mission.author),
    tags:new Set(mission.tags.map(normalize)),
    mods:visibleMods(mission),
    recent:new Set((installation.get(mission.id)?.newMods ?? []).map(i=>normalize(serverNames[i]))),
    missing:new Set((installation.get(mission.id)?.missingAddons ?? []).map(normalize))
  }));

  function find(fields,order) {
    const name=normalize(fields.name),players=Number(fields.players),mode=fields.playerMode;
    const types=new Set(fields.type),maps=new Set(fields.map.map(normalize)),authors=new Set(fields.author.map(normalize));
    const tags=fields.label.map(normalize),mods=fields.mod.map(normalize);
    const excluded=fields.excluded ?? {};
    const excludedTypes=new Set(excluded.type),excludedMaps=new Set(excluded.map?.map(normalize)),
      excludedAuthors=new Set(excluded.author?.map(normalize));
    const excludedTags=excluded.label?.map(normalize) ?? [];
    const excludedMods=excluded.mod?.map(normalize) ?? [];
    const matches=rows.filter(row=>{
      const m=row.mission,matchingMods=fields.server==='missing-mods'?row.missing:fields.server==='new'?row.recent:row.mods;
      return (!name || row.name.includes(name)) &&
        (!types.size || types.has(m.type)) && (!maps.size || maps.has(row.map)) && (!authors.size || authors.has(row.author)) &&
        (!tags.length || tags.some(tag=>row.tags.has(tag))) && (!mods.length || mods.some(mod=>matchingMods.has(mod))) &&
        !excludedTypes.has(m.type) && !excludedMaps.has(row.map) && !excludedAuthors.has(row.author) &&
        !excludedTags.some(tag=>row.tags.has(tag)) && !excludedMods.some(mod=>matchingMods.has(mod)) &&
        matchesPlayerCount(m,players,mode);
    }).map(row=>row.mission);
    const sortField=sortFields[order.sort];
    const value=order.sort==='players'?maxPlayers:order.sort==='modpack'?m=>m.modpackSize?.bytes:
      order.sort==='extra'?m=>(m.modpackSize?.beyondCore ?? installation.get(m.id)?.beyondCore)?.bytes:
      ['added','updated'].includes(order.sort)?m=>m[sortField]?Date.parse(m[sortField]):null:m=>m[sortField];
    if(sortField)matches.sort((a,b)=>{
      const x=value(a),y=value(b);
      if(x==null)return y==null?0:1;
      if(y==null)return -1;
      const comparison=typeof x==='number'?x-y:collator.compare(x,y);
      return order.direction==='desc'?-comparison:comparison;
    });
    else if(players)matches.sort((a,b)=>comparePlayerCount(a,b,players,mode));
    return matches;
  }

  return {find,options:{
    map:missions.map(mission=>mission.map),
    author:missions.map(mission=>mission.author),
    label:missions.flatMap(mission=>mission.tags),
    mod:[...options]
  }};
}

export function missionPage(missions,page,size) {
  const pageCount=Math.max(1,Math.ceil(missions.length/size));
  page=Math.max(1,Math.min(page,pageCount));
  const offset=(page-1)*size;
  return {page,pageCount,rows:missions.slice(offset,offset+size)};
}

