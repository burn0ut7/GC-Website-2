export const platformNames={steam:'PC (Steam)',xbox:'Xbox',psn:'PlayStation',unknown:'Unknown'};
export function platformBreakdown(players,selection){
  const choices={'':'All',steam:platformNames.steam,console:'Console',xbox:'Xbox',psn:'PlayStation',unknown:'Unknown'};
  const current=Object.hasOwn(choices,selection)?selection:'';
  const counts=Object.fromEntries(Object.keys(choices).map(key=>[key,0]));
  const rows=[];
  for(const player of players){
    const platform=Object.hasOwn(platformNames,player.platform)?player.platform:'unknown';
    const consolePlayer=platform==='xbox'||platform==='psn';
    counts['']++;counts[platform]++;
    if(consolePlayer)counts.console++;
    if(!current||current===platform||current==='console'&&consolePlayer)rows.push({...player,platform});
  }
  return {choices,counts,current,rows};
}

// Distinct game identities per interval. Multiple missions and reconnects in a
// single interval count once. New means first recorded in that interval.
export function playerTrends(players,days,until=players[0]?.until??Math.floor(Date.now()/1000)){
  const step=days===1?7200:days===90?6*86400:86400;
  const from=until-days*86400;
  const bins=Array.from({length:days*86400/step},(_,i)=>({
    start:from+i*step,end:from+(i+1)*step,active:0,first:0
  }));
  const index=at=>Math.min(bins.length-1,Math.floor((at-from)/step));
  let fresh=0,repeat=0;
  const rows=players.map(p=>{
    const seen=(p.appearances??[p.last_seen]).filter(at=>at>=from && at<=until);
    const activity=[...new Set(seen.map(index))];
    const isNew=p.first_seen>=from && p.first_seen<=until;
    const multiple=p.sessions>1;
    if(isNew)fresh++;
    if(multiple)repeat++;
    for(const i of activity){
      bins[i].active++;
      if(isNew && index(p.first_seen)===i)bins[i].first++;
    }
    return {...p,isNew,multiple,activity};
  });
  return {from,until,bins,rows,fresh,returning:rows.length-fresh,repeat};
}
