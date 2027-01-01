import {el,link,button,actions,icon,metrics,title,surface,table,search,select,stack,muted,empty,num,dash,query} from './admin-ui.mjs';
import {duration,distance,metres,aid,statGroups,resource,sum} from './player-stats.mjs';
import {inspect,help,iconLink,factList,hitRegions} from './player-panels.mjs';
import {elapsed} from './session-events.mjs';
import {statusLabels,participant,periods,phaseName,faction,sessionOutcome,matchLength,range,kills,assists,activityBins} from './mission-stats.mjs';

const numberColumn=(key,label,value,format=num)=>({key,label,value,cls:'numeric',cell:r=>format(value(r))});
const playerColumn=(section='overview')=>({key:'name',label:'Player',asc:true,
  cell:p=>stack(link(p.name,participant(p.identity,section),'text-link'),p.unit)});
const fieldTime=n=>n==null?dash:new Date(n*1000).toLocaleTimeString(undefined,{hour:'2-digit',minute:'2-digit'});
const modeRows=[['overview','Summary'],['combat','Combat'],['medical','Medical'],['mobility','Movement'],['roles','Roles']];

export function roster({people,total,rosterState:state}){
  const {input,wrap}=search('Find a player, role or group',state.search);
  const teams=[...new Map(people.filter(p=>p.faction).map(p=>[p.faction,p.team])).entries()];
  const factionFilter=select('Team',[['','All teams'],...teams],state.team);
  const mode=select('Player statistics',modeRows,state.mode);
  const list=el('div'),count=muted('');
  const panel=surface(title('Players',count),el('div','toolbar',wrap,teams.length>1?factionFilter:null,mode),list);
  const n=numberColumn;
  const modern=total.service.enemyPlayerKills!=null||total.service.enemyAIKills!=null;
  const played=n('time','Play time',p=>p.totals.playSeconds,duration);
  const walk=n('walk','On foot',p=>p.totals.walkMetres,distance);
  const role={key:'job',label:'Role',asc:true,cell:p=>p.job||dash};
  const combat=modern?[
    n('players','Player kills',p=>p.service.enemyPlayerKills),n('ai','AI kills',p=>p.service.enemyAIKills),
    n('assists','Assists',assists),n('deaths','Deaths',p=>p.service.matchDeaths)
  ]:[n('players','Player kills · session',p=>p.totals.kills),n('ai','AI kills · session',p=>p.totals.aiKills),
    n('deaths','Deaths · session',p=>p.totals.deaths)];
  const columns={
    overview:[role,played,...combat,walk],
    combat:[...combat,n('distance','Longest kill',range,metres),n('hs','Headshots',p=>p.service.headshotKills),
      n('damage','Damage dealt',p=>p.service.damageDealt,v=>num(v,1)),n('shots','Shots · session',p=>p.totals.shots)],
    medical:[role,n('patients','Patients',p=>p.service.patients),n('aid','Treatments',p=>aid(p.service)),
      n('bandages','Bandages · session',p=>p.totals.bandagesOthers),n('loaded','Loaded',p=>p.service.casualtiesLoaded),
      n('recoveries','Recoveries',p=>p.service.recoveries)],
    mobility:[walk,n('sprint','Sprint',p=>p.service.sprintMetres,distance),n('drive','Driving',p=>p.totals.driveMetres,distance),
      n('pilot','Piloting',p=>p.totals.pilotMetres,distance),n('riding','Passenger',p=>p.service.passengerMetres,distance)],
    roles:[role,played,n('leader','Group leader',p=>p.totals.leaderMissions),n('commander','Commander',p=>p.totals.commanderMissions),
      n('radio','Radio time',p=>p.totals.radioSecondsClientReported,duration)]
  };
  function redraw(){
    state.search=input.value;state.team=factionFilter.value;state.mode=mode.value;
    const q=state.search.trim().toLowerCase();
    const rows=people.filter(p=>(!state.team||state.team===p.faction)&&(!q||[p.name,p.unit,p.job].some(v=>v.toLowerCase().includes(q))));
    count.textContent=rows.length===people.length?num(rows.length):num(rows.length)+' / '+num(people.length);
    list.replaceChildren(table('Mission players',[playerColumn(state.mode),...columns[state.mode]],rows,
      {noRows:people.length?'No matching players.':'No player statistics recorded.'}));
  }
  mode.onchange=factionFilter.onchange=input.oninput=redraw;
  redraw();return panel;
}

function contributors(label,section,rows){
  const name=playerColumn(section);
  inspect(label,table(label,[{...name,value:r=>r.player.name,cell:r=>name.cell(r.player)},
    {key:'value',label:'Value',value:r=>r.amount,cls:'numeric',cell:r=>r.value}],rows,
    {sort:'value',pageSize:12,noRows:'No player breakdown recorded.'}));
}
function openFact(label,value,show){
  const b=button(value,show,'inline report-value');
  b.setAttribute('aria-label',label+' · '+value+' · Show players');
  b.setAttribute('aria-haspopup','dialog');
  b.append(icon('later'));return b;
}
function highlights({people,total}){
  const isMatch=kills(total)!=null;
  const choices=[
    ['Longest kill',range,metres,'combat','range'],
    [isMatch?'Enemy kills':'Kills · session',isMatch?kills:p=>sum(p.totals.kills,p.totals.aiKills),num,'combat','missions'],
    ['Kill assists',assists,num,'combat','players'],
    ['Friendly treatments',p=>aid(p.service),num,'medical','medical'],
    ['Distance on foot',p=>p.totals.walkMetres,distance,'mobility','vehicle'],
    ['Damage dealt',p=>p.service.damageDealt,v=>num(v,1),'combat','weapon'],
    ['Bandages on others',p=>p.totals.bandagesOthers,num,'medical','medical'],
    ['Shots fired · session',p=>p.totals.shots,num,'combat','weapon'],
    ['Time played',p=>p.totals.playSeconds,duration,'overview','clock']
  ];
  const rows=el('div','standouts');
  for(const [label,get,format,section,symbol] of choices){
    if(rows.children.length>=5)break;
    if(label==='Bandages on others'&&aid(total.service)!=null)continue;
    const high=people.reduce((v,p)=>Math.max(v,get(p)??0),0);
    if(!high)continue;
    const tied=people.filter(p=>get(p)===high),winner=tied[0];
    const who=link(winner.name,participant(winner.identity,section),'text-link');
    const others=tied.length>1?button('+'+(tied.length-1),()=>contributors(label,section,
      tied.map(player=>({player,amount:high,value:format(high)}))),'inline tied'):null;
    if(others)others.setAttribute('aria-label','All '+tied.length+' tied for '+label.toLowerCase());
    rows.append(el('div','standout',icon(symbol),el('span','',label),actions(who,others),el('strong','',format(high))));
  }
  return surface(title('Highlights',link('Players','#players','text-link','players')),rows.children.length?rows:empty('No player highlights recorded.'));
}

function activity({s,meta}){
  const bins=s.summary?.activity??[];
  const kinds=[['shot','Shots fired'],['damage','Damage events'],['aiKill','AI kills'],['kill','Player kills'],['teamKill','Team kills'],['death','Deaths']]
    .filter(([type])=>bins.some(a=>a.type===type));
  const more=iconLink('Open timeline','later','#timeline');
  if(!kinds.length)return surface(title('Combat activity',more),empty('No timed combat events recorded.'));
  const mode=select('Combat activity',kinds),chart=el('div','activity-chart');
  const panel=surface(title('Combat activity',actions(mode,more)),chart);
  const finish=meta.phases?.find(p=>p.phase==='POSTGAME')?.sessionSeconds??meta.observedSeconds;
  const start=s.summary?.streams?.session?.metadata?.startedAt;
  const offset=start!=null&&meta.startedAt!=null?meta.startedAt-start:0;
  const end=finish==null?null:Math.max(0,finish+offset);
  function draw(){
    const data=activityBins(bins,mode.value,end);
    const maximum=Math.max(...data.map(b=>b.value),1);
    const count=el('strong'),stamp=muted(''),bars=el('div','activity-bars');
    const summary=el('div','activity-caption',count,stamp);
    const sum=data.reduce((n,b)=>n+b.value,0);
    const reset=()=>{count.textContent=num(sum);stamp.textContent='Session total';};
    reset();
    for(const b of data){
      const span=elapsed(b.start)+' – '+elapsed(b.end);
      const bar=el('i');
      bar.style.height=100*b.value/maximum+'%';
      if(!b.value){bars.append(el('span','',bar));continue;}
      const href='#timeline?'+query({type:mode.value,fromSeconds:b.start,beforeSeconds:b.end});
      const a=link(bar,href);a.title=span+' · '+num(b.value)+' '+mode.selectedOptions[0].text.toLowerCase();
      a.setAttribute('aria-label',a.title);
      a.onmouseenter=a.onfocus=()=>{count.textContent=num(b.value);stamp.textContent=span;};
      a.onmouseleave=a.onblur=reset;
      bars.append(a);
    }
    const ticks=el('div','activity-scale',elapsed(0),el('span','','Elapsed'),elapsed(data.at(-1).end));
    chart.replaceChildren(summary,bars,ticks);
  }
  mode.onchange=draw;draw();return panel;
}

function missionBrief({meta,person},overview){
  const commanders=(meta.commanders??[]).map(c=>[faction(meta,c.faction)||'Commander',person(c.identity,c.name)]);
  const brief=surface(title('Mission',overview?link('Details','#details','text-link','later'):null));
  const results=Object.entries(meta.factionResults||{}).filter(([,label])=>typeof label==='string');
  if(results.length)brief.append(el('h3','','Faction results'),factList(results.map(([key,label])=>[faction(meta,key),label])));
  else if(meta.endTitle)brief.append(el('strong','result-title',meta.endTitle));
  if(meta.endMessage)brief.append(el('p','',meta.endMessage));
  if(meta.description)brief.append(el('p','synopsis',meta.description));
  if(commanders.length)brief.append(el('h3','','Commanders'),factList(commanders));
  if(brief.children.length===1)brief.append(empty('No mission notes recorded.'));
  return brief;
}

export function overview(ctx){
  const {s,meta,total}=ctx,t=total.totals,v=total.service;
  const match=matchLength(meta),modern=kills(total)!=null;
  const head=metrics([
    [...sessionOutcome(meta,s.status),'#details'],['Players',num(s.recordedPlayers),'#players'],
    [match!=null?'Match time':'Session time',duration(match??meta.observedSeconds),'#details'],
    [modern?'Enemy kills':'Shots fired · session',num(modern?kills(total):t.shots),'#combat']
  ]);
  const facts=[
    [modern?'Enemy players killed':'Player kills · session',num(v.enemyPlayerKills??t.kills),'combat'],
    [modern?'Enemy AI killed':'AI kills · session',num(v.enemyAIKills??t.aiKills),'combat'],
    [v.matchDeaths!=null?'Deaths':'Deaths · session',num(v.matchDeaths??t.deaths),'combat'],
    [v.matchShots!=null?'Shots fired':'Shots fired · session',num(v.matchShots??t.shots),'combat'],
    [aid(v)!=null?'Friendly treatments':'Bandages on others · session',num(aid(v)??t.bandagesOthers),'medical'],
    ['Distance on foot',distance(t.walkMetres),'mobility']
  ];
  const field=surface(title('In the field',link('Combat','#combat','text-link','missions')),
    factList(facts.map(([k,value,section])=>[k,value===dash?dash:link(value,'#'+section,'text-link')])));
  return [head,el('div','profile-split',missionBrief(ctx,true),highlights(ctx),field,activity(ctx))];
}

export function totals({people,total},section){
  const groups=statGroups(total).filter(g=>g.section===section);
  // Only prepare a per-player breakdown when somebody opens a measured number.
  function show(group,index){
    const items=[];
    for(const player of people){
      const row=statGroups(player,group.title)[0].rows[index];
      if(row.value!==dash)items.push({player,...row});
    }
    contributors(group.title+' · '+group.rows[index].label,section,items);
  }
  const panels=groups.map(g=>{
    const facts=g.rows.map((row,i)=>[row.label,row.value===dash||!people.length?row.value:
      openFact(g.title+' · '+row.label,row.value,()=>show(g,i))]);
    return surface(title(g.title,g.hint?help(g.title,g.hint):null),factList(facts));
  });
  const result=[el('div','stat-grid',panels)];
  if(section==='combat'){
    result.unshift(metrics([['Enemy kills',num(kills(total))],['Kill assists',num(assists(total))],
      ['Headshot kills',num(total.service.headshotKills)],['Longest kill',metres(range(total))]]));
    result.push(hitRegions(total.regions,null,(label,key,field,format)=>{
      const rows=people.filter(p=>p.regions?.[key]?.[field]>0).map(player=>{
        const amount=player.regions[key][field];
        return {player,amount,value:format(amount)};
      });
      contributors(label,'combat',rows);
    }));
  }
  return result;
}

export function weapons({total}){
  const {input,wrap}=search('Find a weapon'),body=el('div','armory');
  const rows=total.weapons.map(w=>({...w,label:resource(w.weapon,'Unknown weapon')}));
  const counts=[
    numberColumn('players','Player kills',w=>w.players),numberColumn('ai','AI kills',w=>w.ai),
    numberColumn('kills','Enemy kills',w=>sum(w.players,w.ai)),numberColumn('rounds','Rounds',w=>w.rounds)
  ];
  function show(w){
    const name=playerColumn('weapons');
    inspect(w.label,table('Weapon users',[{...name,value:r=>r.player.name,cell:r=>name.cell(r.player)},...counts],
      w.users,{sort:'kills',pageSize:12}),el('small','resource',w.weapon));
  }
  const panel=surface(title('Weapons',actions(wrap,help('Weapons','Enemy kills with known weapons. Rounds count recorded ammunition across the session. Open a weapon to see its users.'))),body);
  input.oninput=()=>{
    const q=input.value.trim().toLowerCase();
    const filtered=rows.filter(w=>!q||[w.label,w.weapon].some(v=>v.toLowerCase().includes(q)));
    body.replaceChildren(table('Mission weapons',[
      {key:'label',label:'Weapon',asc:true,cell:w=>button(w.label,()=>show(w),'inline','weapon')},
      numberColumn('users','Players',w=>w.users.length),...counts
    ],filtered,{sort:'kills',noRows:q?'No matching weapons.':'No weapons recorded.'}));
  };
  input.oninput();return panel;
}

export function details(ctx){
  const {s,meta,total}=ctx,summary=s.summary??{};
  const rows=periods(meta);
  const facts=surface(title('Session'),factList([
    ['Status',statusLabels[s.status]||statusLabels[meta.status]||s.status||meta.status||dash],
    ['Server',meta.serverName],['Author',meta.author],['World',meta.world?resource(meta.world):dash],
    ['Match time',duration(matchLength(meta))],['Total time',duration(meta.observedSeconds)],
    ['Recordings',num(summary.recordingIds?.length??0)]
  ]));
  const streams=Object.entries(summary.streams??{}).map(([name,value])=>{
    const label=({stats:'Player statistics',history:'Mission history',session:'Event log'})[name]||name;
    const partial=value.droppedRecords||value.allBatchesPresent===false||value.sourceComplete===false;
    return [label,!value.available?'Not recorded':partial?'Partial':'Recorded'];
  });
  const coverage=surface(title('Data coverage',help('Data coverage','A dash means the value was not recorded. Zero is a measured value. Match counters cover gameplay. Session counters and the timeline can include other phases.')),
    factList([...streams,['Players with statistics',num(s.recordedPlayers)],['Events',num(summary.eventCount)]]));
  const session=statGroups(total,'Command & comms')[0].rows.slice(1);
  const roles=surface(title('Teamwork',link('Players','#players','text-link','players')),
    factList(session.map(r=>[r.label,r.value])));
  const view=[el('div','profile-split',missionBrief(ctx,false),facts)];
  if(rows.length)view.push(surface(title('Mission phases'),table('Mission phases',[
    {label:'Phase',cell:r=>phaseName(r.phase)},{label:'Elapsed',cell:r=>elapsed(r.sessionSeconds)},
    {label:'Duration',cell:r=>duration(r.seconds)},{label:'Local time',cell:r=>fieldTime(r.at)}
  ],rows)));
  view.push(el('div','stat-grid',roles,coverage));return view;
}
