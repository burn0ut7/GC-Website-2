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

// Midnight comes from the viewer's calendar. Adding 86,400 seconds would
// put a mission on the wrong day during a daylight-saving transition.
export function playerBuckets(days,until){
  if(days===1)return Array.from({length:12},(_,i)=>({start:until-(12-i)*7200,end:until-(11-i)*7200}));
  const now=new Date(until*1000),step=days===90?6:1;
  const boundary=i=>new Date(now.getFullYear(),now.getMonth(),now.getDate()+1-days+i*step).getTime()/1000;
  return Array.from({length:days/step},(_,i)=>({start:boundary(i),end:boundary(i+1)}));
}

export function playerTrends(players,days,until=players[0]?.until??Math.floor(Date.now()/1000),bounds=playerBuckets(days,until)){
  const bins=bounds.map(b=>({...b,active:0,first:0}));
  const from=bins[0].start;
  const index=at=>at<from||at>until?-1:at===until?bins.length-1:bins.findIndex(b=>at<b.end);
  let fresh=0,repeat=0;
  const rows=players.map(p=>{
    const periodsBySession=p.periods??(p.appearances??[p.last_seen]).map(at=>[[null,at,at]]);
    const periods=periodsBySession.flat();
    const seen=new Set();
    for(const [,start,end] of periods){
      if(!Number.isFinite(start)||end<from||start>until)continue;
      const first=index(Math.max(from,start));
      for(let i=first;i>=0&&i<bins.length&&(bins[i].start<end||start===end&&i===first);i++)seen.add(i);
    }
    const activity=[...seen];
    const isNew=p.first_seen>=from && p.first_seen<=until;
    const multiple=p.sessions>1;
    if(isNew)fresh++;
    if(multiple)repeat++;
    for(const i of activity){
      bins[i].active++;
      if(isNew && index(p.first_seen)===i)bins[i].first++;
    }
    return {...p,isNew,multiple,activity,periodsBySession,periods};
  });
  return {from,until,bins,rows,fresh,returning:rows.length-fresh,repeat};
}

// Session counters are cumulative. For a selected day we can measure presence
// from recorded intervals, including a session carried across midnight.
export function bucketPlayers({bins,rows,until},bucket){
  const {start,end}=bins[bucket],stop=Math.min(end,until);
  const inside=at=>at>=start&&(at<end||at===end&&end===until);
  return rows.filter(r=>r.activity.includes(bucket)).map(r=>{
    const periods=[];
    let sessions=0;
    for(const group of r.periodsBySession){
      const before=periods.length;
      for(const [server,a,b] of group){
        if(a===b?inside(a):b>start&&a<end&&a<=until)
          periods.push([server,Math.max(start,a),Math.min(stop,b)]);
      }
      if(periods.length>before)sessions++;
    }
    periods.sort((a,b)=>a[1]-b[1]);
    let last=start,seconds=0;
    for(const [,a,b] of periods){
      seconds+=Math.max(0,b-Math.max(a,last));
      last=Math.max(last,b);
    }
    return {...r,periods,isNew:r.isNew&&inside(r.first_seen),multiple:sessions>1,sessions,
      seconds:seconds||null,first_seen:periods[0]?.[1],last_seen:last};
  });
}

// Platform-specific activity is based on known assignment intervals. Never
// apportion the server-wide total by a platform percentage or join by name.
export function platformSegments(rows,server,from,until){
  const changes=new Map();
  const add=(at,delta)=>changes.set(at,(changes.get(at)??0)+delta);
  for(const player of rows){
    const intervals=player.periods.filter(([id,a,b])=>id===server&&b>a&&b>from&&a<until).sort((a,b)=>a[1]-b[1]);
    let last=from;
    for(const [,a,b] of intervals){
      if(b<=last)continue;
      add(Math.max(last,a),1);
      last=Math.min(b,until);add(last,-1);
    }
  }
  const spans=[];
  let count=0,start;
  for(const [at,delta] of [...changes].sort(([a],[b])=>a-b)){
    if(!delta)continue;
    if(count>0)spans.push({from:start,until:at,players:count});
    count+=delta;start=at;
  }
  return spans;
}
