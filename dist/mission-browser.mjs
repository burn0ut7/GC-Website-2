const normalize=value=>(value ?? '').trim().toLowerCase();
const collator=new Intl.Collator(undefined,{sensitivity:'base'});
const sortFields={name:'displayName',type:'type',map:'map',author:'author',players:'maxPlayers',plays:'playCount',
  duration:'averageSeconds',last:'lastPlayedAt'};

export function createMissionBrowser({missions,modNames}) {
  const modIds=new Map(modNames.map((name,id)=>[normalize(name),id]));
  const rows=missions.map(mission=>({
    mission,name:normalize(mission.displayName),map:normalize(mission.map),author:normalize(mission.author),
    tags:new Set(mission.tags.map(normalize))
  }));

  function find(fields,order) {
    const name=normalize(fields.name),map=normalize(fields.map),author=normalize(fields.author);
    const tag=normalize(fields.label),mod=modIds.get(normalize(fields.mod)),players=Number(fields.players);
    const matches=rows.filter(row=>{
      const m=row.mission;
      return (!name || row.name.includes(name)) &&
        (!fields.type || m.type===fields.type) && (!map || row.map===map) && (!author || row.author===author) &&
        (!tag || row.tags.has(tag)) && (!fields.mod || m.mods.includes(mod)) &&
        (!players || (players<=(m.maxPlayers ?? 0) && players>=(m.minPlayers ?? 1)));
    }).map(row=>row.mission);
    const sortField=sortFields[order.sort];
    if(sortField)matches.sort((a,b)=>{
      const x=a[sortField],y=b[sortField];
      if(x==null)return y==null?0:1;
      if(y==null)return -1;
      const comparison=typeof x==='number'?x-y:collator.compare(x,y);
      return order.direction==='desc'?-comparison:comparison;
    });
    return matches;
  }

  return {find,options:{
    map:missions.map(mission=>mission.map),
    author:missions.map(mission=>mission.author),
    label:missions.flatMap(mission=>mission.tags),
    mod:modNames
  }};
}

export function missionPage(missions,page,size) {
  const pageCount=Math.max(1,Math.ceil(missions.length/size));
  page=Math.max(1,Math.min(page,pageCount));
  const offset=(page-1)*size;
  return {page,pageCount,rows:missions.slice(offset,offset+size)};
}

