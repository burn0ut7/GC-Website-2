import {memberView,canWrite,$,el,icon,link,button,query,actions,title,surface,muted,empty,note,stack,num,time,hours,seconds,
  metrics,table,search,select,root,admin,runUrl,recordUrl,missionUrl,playerUrl,accountUrl,issue,get,updateAddress,dash} from './admin-ui.mjs';

import {playerTrends,playerBuckets,bucketPlayers,platformBreakdown,platformNames} from './admin-player-trends.mjs';
import {outcome,logActions,auditFilters,matchesAudit,allDates} from './admin-logs.mjs';
const work=$('workspace'),days=$('days'),notice=$('notice'),refresh=$('refresh');
if(!canWrite())$('adminNav').querySelector('[data-view="tools"]')?.remove();
if(!canWrite())$('missionTools').content.querySelector('a[href*="add="]')?.remove();
const tabs=[...$('adminNav').querySelectorAll('a')];
let active,lastSummary,lastPlayers;
for(const a of tabs){
  $('adminView').add(new Option(a.textContent,a.dataset.view));
  a.prepend(icon(a.dataset.view));
}
$('adminView').onchange=()=>navigate(admin($('adminView').value));
refresh.append(icon('refresh'));

function pageName(view){
  return ({session:'sessions',server:'overview',issues:'tools'})[view]||view;
}
function sessionName(s){
  return stack(link(s.name,runUrl(s),'strong'),s.map);
}
const ms=n=>n==null?dash:num(n,1)+' ms';
const sessionColumns=[
  {key:'start',label:'Started',cell:s=>link(time(s.start),runUrl(s),'subtle'),export:s=>new Date(s.start*1000).toISOString()},
  {key:'name',label:'Session',asc:true,cell:sessionName},
  {key:'status',label:'Status',cell:s=>note(s.status,['crashed','incomplete','interrupted'].includes(s.status)?'bad':s.status==='running'?'ok':'')},
  {key:'counted',label:'Stats',value:s=>Number(s.counted),export:s=>s.weekendOverride?'Weekend exception':s.counted?'Counted':'Excluded',cell:outcome},
  {key:'players',label:'Players',cls:'numeric',cell:s=>num(s.players)},
  {key:'fps',label:'Mean FPS',cls:'numeric',cell:s=>num(s.fps,1)},
  {key:'min',label:'Min FPS',cls:'numeric',cell:s=>el('span',s.min!=null&&s.min<15?'hot':'',num(s.min,1))},
  {key:'frame',label:'Max frame',exportLabel:'Max frame (ms)',cls:'numeric',cell:s=>el('span',s.frame>=100?'hot':'',ms(s.frame))},
  {label:'',cls:'end',cell:s=>el('div','actions log-links',logActions(s),link('Inspect',runUrl(s),'text-link','sessions'))}
];
function overview(data){
  const runs=data.sessions,host=data.host;
  const online=host?.started && Date.now()-Date.parse(host.at)<90000;
  const live=el('div','live-row');
  const status=online?host.mission||'Server online':host && Date.now()-Date.parse(host.at)<90000?'Server offline':'Server status unavailable';
  const summary=el('div','live-label',el('i',online?'on':''),el('strong','',status));
  if(online&&host.phase)summary.append(note(host.phase.toLowerCase(),'ok'));
  live.append(summary);
  if(online){
    const sample=host.sample && Date.now()-Date.parse(host.sample)<90000;
    const recent=host.measured && Date.now()-Date.parse(host.measured)<90000;
    const liveStats=el('div','live-stats');
    const labels=[host.players==null?null:host.players+(host.limit?'/'+host.limit:'')+' players',
      sample?num(host.fps,1)+' FPS':null,sample&&host.maxMs!=null?ms(host.maxMs)+' max':null,sample&&host.ai!=null?host.ai+' AI':null,
      recent&&host.cpu!=null?num(host.cpu,1)+'% CPU':null,recent&&host.bytes!=null?num(host.bytes/1e9,2)+' GB RAM':null,
      recent&&host.receiveMbps!=null&&host.sendMbps!=null?'Host ↓ '+num(host.receiveMbps,2)+' ↑ '+num(host.sendMbps,2)+' Mbps':null];
    for(const text of labels.filter(Boolean))liveStats.append(el('span','',text));
    const sensor=host.sampling;
    if(sensor&&!sample){
      const status=!sensor.identified?'Server ID unavailable':!sensor.attached?'Engine log unavailable':
        !sensor.caughtUp?'Reading engine log':sensor.logStats===false&&!sensor.candidates?'Frame logging off':
        sensor.candidates&&!sensor.parsed?'Unreadable frame samples':'No recent frames';
      liveStats.append(muted(status));
    }
    live.append(liveStats);
  }
  if(!memberView()&&host?.server)live.append(link('Server log',admin('server',{server:host.server}),'text-link','activity'));
  else if(host?.at)live.append(muted(time(host.at)));
  const flagged=runs.filter(issue);
  const played=runs.filter(s=>s.counted!==false && s.seconds!=null);
  const hoursPlayed=played.length?num(played.reduce((sum,s)=>sum+s.seconds,0)/3600,1):dash;
  const strip=metrics([
    ['Counted sessions',num(runs.filter(s=>s.counted!==false).length),admin('sessions',{filter:'counted'})],['Unique players',num(data.uniquePlayers),admin('players')],
    ['Player hours',hoursPlayed,admin('players')],['Review',num(flagged.length),admin('sessions',{filter:'review'}),flagged.length>0]
  ]);
  if(data.newPlayers!=null)strip.children[1].lastChild.append(el('small','new-count',num(data.newPlayers)+' new'));
  const group=el('div','overview-split');
  const activity=surface(title('Session activity',link('All sessions',admin('sessions'),'text-link','next')));
  const n=Number(days.value),slices=n===1?12:n>30?15:n;
  const span=(data.until-data.from)/slices;
  const periods=Array.from({length:slices},(_,i)=>({start:data.from+i*span,end:data.from+(i+1)*span,total:0,review:0}));
  for(const s of runs){
    const bucket=periods[Math.min(slices-1,Math.max(0,Math.floor((s.start-data.from)/span)))];
    bucket.total++;if(issue(s))bucket.review++;
  }
  if(runs.length){
    const bars=el('div','activity-bars');
    const max=Math.max(...periods.map(b=>b.total),1);
    for(const b of periods){
      const name=time(b.start,n===1)+' – '+time(b.end,n===1)+' · '+b.total+' sessions · '+b.review+' for review';
      const bar=link('',admin('sessions',{from:b.start,until:b.end}),'bucket');
      bar.setAttribute('aria-label',name);bar.title=name;
      const level=el('i','bar');level.style.height=100*b.total/max+'%';
      const red=el('i','flag');red.style.height=(b.total?100*b.review/b.total:0)+'%';level.append(red);
      bar.append(el('span','bar-count',b.total||''),level);bars.append(bar);
    }
    activity.append(bars,el('div','scale',el('span','',time(data.from,n===1)),
      el('span','',n===1?'2-hour intervals':n===90?'6-day intervals':'24-hour intervals'),el('span','',time(data.until,n===1))));
  }else activity.append(empty('No sessions in this period.'));
  const review=surface(title('Review'));
  const signals=[
    ['Sessions with frames ≥ 100 ms','frame',runs.filter(s=>s.frame>=100).length],
    ['Sessions below 15 FPS','low',runs.filter(s=>s.low>0).length],
    ['Interrupted or incomplete','stopped',runs.filter(s=>['interrupted','crashed','incomplete'].includes(s.status)).length],
    ['Flagged disconnects','flagged',runs.filter(s=>s.logs?.flagged>0).length],
    ['Crash logs','crash',runs.filter(s=>s.logs?.crash).length]
  ];
  for(const [label,filter,count] of signals){
    const row=link(label,admin('sessions',{filter}),'review-line');
    row.append(el('strong',count?'hot':'',num(count)),icon('next'));review.append(row);
  }
  if(canWrite()){
    const issues=link('Rejected or failed batches',admin('issues'),'review-line');
    issues.append(el('strong',data.intake.issues?'hot':'',num(data.intake.issues)),icon('next'));review.append(issues);
  }
  group.append(activity,review);
  const recent=surface(title('Recent sessions',link('View all',admin('sessions'),'text-link','next')),
    table('Recent sessions',sessionColumns,runs.slice(0,6),{sort:'start',noRows:'No sessions in this period.'}));
  work.replaceChildren(live,strip,group,recent);
}

function list(view,rows,p,controls,columns,options){
  const {wrap,input}=search(options.placeholder,p.get('q')||'');
  const filter=select('Filter '+view,options.filters,p.get('filter'));
  const count=muted(''),output=el('div','results');
  const header=title(options.heading,controls);
  const toolbar=el('div','toolbar',wrap,filter,options.category,count);
  const section=surface(toolbar,output);
  const download=button('CSV',()=>{
    const keys=columns.filter(c=>c.key);
    const quote=v=>{
      const text=String(v??'').replaceAll('"','""');
      return '"'+(typeof v==='string' && /^[\s\u0000-\u001f]*[=+@-]/.test(v)?"'":"")+text+'"';
    };
    const rows=[keys.map(c=>c.exportLabel||c.label),...visible.map(r=>keys.map(c=>c.export?c.export(r):r[c.key]))];
    const blob=new Blob(['\ufeff',rows.map(row=>row.map(quote).join(',')).join('\r\n')],{type:'text/csv;charset=utf-8'});
    const url=URL.createObjectURL(blob),a=link('',url);
    a.download=view+'-'+days.value+'d.csv';a.click();setTimeout(()=>URL.revokeObjectURL(url),5000);
  },'small','download');
  if(canWrite())toolbar.append(download);
  let visible=[];
  function render(){
    const key=input.value.trim().toLowerCase();
    const found=rows.filter(r=>(!key||options.label(r).toLowerCase().includes(key))&&options.match(r,filter.value));
    visible=found;download.disabled=!visible.length;
    count.textContent=num(found.length)+' of '+num(rows.length);
    output.replaceChildren(table(options.heading,columns,found,{sort:options.sort,ascending:options.asc,noRows:options.none||'No results.'}));
  }
  input.oninput=filter.onchange=()=>{updateAddress({q:input.value.trim(),filter:filter.value});render();};
  work.replaceChildren(header);
  if(options.scope)work.append(options.scope);
  work.append(section);render();
}
function sessions(data,p){
  const mission=p.get('mission'),from=Number(p.get('from')),until=Number(p.get('until'));
  let runs=data.sessions;
  if(mission)runs=runs.filter(r=>r.mission===mission && r.counted!==false);
  if(from&&until)runs=runs.filter(r=>r.start>=from && r.start<until);
  const scope=mission||from?actions(muted(mission?runs[0]?.name||'Selected mission':time(from)+' – '+time(until)),link('Clear',admin('sessions'))):null;
  list('sessions',runs,p,actions(link('Play records','/sessions','text-link','external')),sessionColumns,{
    placeholder:'Search session, map or ID',heading:'Sessions',sort:'start',scope,
    filters:[...auditFilters,['review','For review'],['frame','Frames ≥ 100 ms'],['low','Below 15 FPS'],
      ['stopped','Interrupted or incomplete'],['no-link','No mission link'],['running','Running'],['completed','Completed'],['replay','With replay']],
    label:r=>[r.name,r.map,r.status,r.session,r.server,r.outcome,r.launch].join(' '),
    match:(r,v)=>!v||({review:issue(r),frame:r.frame>=100,low:r.low>0,stopped:['interrupted','incomplete','crashed'].includes(r.status),
      'no-link':!r.mission,replay:!!r.recording}[v]??matchesAudit(r,v)??r.status===v)
  });
}
function missions(data,catalog,p,canEdit,packSize){
  const index=new Map();
  for(const m of catalog.missions)index.set(m.id,{...m,name:m.displayName,sessions:0,review:0,players:0,known:0,total:0,samples:0,last:null});
  for(const s of data.sessions){
    const m=index.get(s.mission);if(!m||s.counted===false)continue;
    m.sessions++;m.last=Math.max(m.last||0,s.start);
    if(issue(s))m.review++;
    if(s.players!=null){m.players+=s.players;m.known++;}
    if(s.fps!=null && s.samples>0){m.total+=s.fps*s.samples;m.samples+=s.samples;}
  }
  const rows=[...index.values()].map(m=>({...m,fps:m.samples?m.total/m.samples:null,avg:m.known?m.players/m.known:null,
    bytes:m.modpackSize?.bytes,pack:packSize(m.modpackSize)}));
  const sorted=[
    {label:'Mission',key:'name',asc:true,cell:m=>stack(link(m.name,missionUrl(m.id),'strong'),m.author)},
    {label:'Map',key:'map',asc:true},{label:'Sessions',key:'sessions',cls:'numeric',cell:m=>m.sessions?link(num(m.sessions),admin('sessions',{mission:m.id})):0},
    {label:'Avg players',key:'avg',cls:'numeric',cell:m=>num(m.avg,1)},
    {label:'Mean FPS',key:'fps',cls:'numeric',cell:m=>num(m.fps,1)},
    {label:'Modpack',key:'bytes',cls:'numeric',export:m=>m.pack.text,cell:m=>{
      const a=link(m.bytes==null?'Unknown':m.pack.text,missionUrl(m.id)+'#missionAddons',m.modpackSize?.complete?'':'hot');
      a.title=m.pack.title;return a;
    }},
    {label:'Review',key:'review',cls:'numeric',cell:m=>m.review?link(num(m.review),admin('sessions',{mission:m.id,filter:'review'}),'hot'):0},
    {label:'Last session',key:'last',cell:m=>time(m.last),export:m=>m.last?new Date(m.last*1000).toISOString():null},
    {label:'',cls:'end',cell:m=>canEdit?link('Edit',missionUrl(m.id)+'&edit=1','text-link','edit'):link('Open',missionUrl(m.id),'text-link','next')}
  ];
  list('missions',rows,p,$('missionTools').content.cloneNode(true),sorted,{
    placeholder:'Search mission, author or map',heading:'Missions',sort:'sessions',
    filters:[['','All missions'],['played','Played'],['none','No sessions'],['review','For review'],
      ['unknown','Unknown pack size'],['partial','Partial pack size'],['estimate','Estimated pack size']],
    label:m=>[m.name,m.author,m.map,m.type,m.id].join(' '),
    match:(m,v)=>!v||({played:m.sessions>0,none:!m.sessions,review:m.review>0,unknown:m.bytes==null,
      partial:m.bytes!=null&&!m.modpackSize.complete&&!m.modpackSize.estimated,estimate:m.modpackSize?.estimated}[v])
  });
}
function playerActivity(trend,category,bucket,platforms,context,p){
  const platform=platforms.current;
  const {rows,fresh,returning,repeat,bins,from,until}=trend;
  const stats=category.value,detail=bins[bucket];
  const url=changes=>admin('players',{stats,platform,bucket:detail?bucket:null,q:p.get('q'),filter:p.get('filter'),...changes});
  const tabs=el('nav','platforms');
  tabs.setAttribute('aria-label','Player platform');
  for(const [key,label] of Object.entries(platforms.choices)){
    const tab=link(label,url({platform:key}),'',key==='console'?'gamepad':key==='steam'?'desktop':null);
    tab.append(el('strong','',num(platforms.counts[key])));
    if(key===platform)tab.setAttribute('aria-current','true');
    if(key==='steam')tab.title='Steam reports PC without the operating system';
    if(key==='unknown')tab.title='No verified platform available';
    if(key==='console')tab.title='Xbox and PlayStation';
    tabs.append(tab);
  }
  const scope=el('div','player-activity',tabs,metrics([
    ['Unique players',num(rows.length),url({filter:null,q:null})],
    ['New players',num(fresh),url({filter:'new',q:null})],
    ['Returning',num(returning),url({filter:'returning',q:null})],
    ['Multiple sessions',num(repeat),url({filter:'repeat',q:null})]
  ]));
  if(detail){
    const period=days.value==='1'?'interval':days.value==='90'?'period':'day';
    const jump=(label,symbol,index)=>{
      const a=link('',url({bucket:index}),'admin-button day-icon',symbol);
      a.title=label;a.setAttribute('aria-label',label);
      return a;
    };
    const heading=el('h2','',context.label||time(detail.start));
    const controls=actions(bucket>0?jump('Previous '+period,'earlier',bucket-1):null,
      bucket<bins.length-1?jump('Next '+period,'later',bucket+1):null);
    const chart=context.chart??=el('div','player-timeline',el('div','day-loading'));
    const box=surface(el('div','section-title',heading,controls),chart);
    box.classList.add('player-day');
    context.heading=heading;
    scope.append(box);
    return scope;
  }
  const bars=el('div','activity-bars');
  const max=Math.max(...bins.map(b=>b.active),1);
  for(const [index,b] of bins.entries()){
    const bar=link('',url({bucket:index}),'bucket');
    const caption=time(b.start)+' – '+time(b.end)+' · '+b.active+' unique · '+b.first+' new · '+(b.active-b.first)+' returning';
    bar.title=caption;bar.setAttribute('aria-label',caption);
    const all=el('i','bar'),first=el('i','first');
    all.style.height=100*b.active/max+'%';
    first.style.height=(b.active?100*b.first/b.active:0)+'%';
    all.append(first);bar.append(el('span','bar-count',b.active||''),all);bars.append(bar);
    if(days.value==='7'){
      const day=new Date(b.start*1000);
      bar.append(el('span','weekday',day.toLocaleDateString(undefined,{weekday:'short'})));
    }
  }
  const legend=el('div','player-legend',el('span','first','New'),el('span','','Returning'));
  const period=days.value==='1'?'2 hours':days.value==='90'?'6 days':'Daily';
  if(days.value==='7')bars.classList.add('weekdays');
  const date=at=>new Date(at*1000).toLocaleDateString(undefined,{month:'short',day:'numeric'});
  const fmt=days.value==='1'?n=>time(n):date;
  scope.append(surface(title('Unique players',legend),bars,days.value==='7'?null:
    el('div','scale',el('span','',fmt(from)),el('span','',period),el('span','',fmt(until)))));
  return scope;
}
function players(rows,p,context){
  const {bucket,bounds,until}=context;
  const detail=bounds[bucket];
  const periodLabel=detail?' · '+days.value+'d':'';
  const duration=detail?'Recorded time':'Play time';
  const seen=at=>{
    if(!at)return dash;
    if(!detail)return new Date(at*1000).toLocaleDateString();
    if(detail.end-detail.start>26*3600)return time(at);
    return at===detail.end&&days.value!=='1'?'24:00':time(at,true);
  };
  const category=select('Player statistics',[['','Overview'],['combat','Combat'],['team','Teamwork'],['travel','Movement']],p.get('stats'));
  category.onchange=()=>{updateAddress({stats:category.value});players(rows,new URLSearchParams(location.search),context);};
  const groups={
    '':[],
    combat:[['kills','Player kills'],['ai','AI kills'],['deaths','Deaths'],['friendly','Team kills'],['shots','Shots'],['longest','Longest kill']],
    team:[['aid','Bandages'],['led','Leadership'],['commanded','CO'],['friendly','Team kills']],
    travel:[['walked','Walked (km)'],['driven','Driven (km)'],['flown','Flown (km)']]
  };
  const distance=category.value==='travel';
  const rangeLink=r=>{
    if(r.longest==null)return dash;
    const [server,session]=r.longest_match||[];
    return link(num(r.longest,1)+' m','/players?'+query({identity:r.identity,server,session})+'#combat','text-link');
  };
  const cols=[
    {key:'name',label:'Player',asc:true,cell:r=>stack(link(r.name||r.identity,playerUrl(r.identity),'strong'),
      r.account?link('Account',accountUrl(r.account)):null)},
    {key:'platform',label:'Platform',asc:true,cell:r=>platformNames[r.platform],export:r=>platformNames[r.platform]},
    {key:'sessions',label:'Sessions',cls:'numeric'},
    {key:'seconds',label:duration,exportLabel:duration+' (s)',cls:'numeric',cell:r=>r.seconds>=3600?hours(r.seconds):seconds(r.seconds)},
    ...groups[category.value].map(([key,label])=>({key,label:label+periodLabel,cls:'numeric',
      exportLabel:key==='longest'?'Longest kill (m)'+periodLabel:undefined,
      export:r=>distance&&r[key]!=null?r[key]/1000:r[key],
      cell:r=>key==='longest'?rangeLink(r):
        distance&&r[key]!=null?num(r[key]/1000,1):num(r[key])})),
    ...(!category.value?['first_seen','last_seen'].map(key=>({key,label:key==='first_seen'?'First seen':'Last seen',
      cell:r=>seen(r[key]),export:r=>r[key]?new Date(r[key]*1000).toISOString():''})):[]),
    ...canWrite()?[{label:'',cls:'end',cell:r=>button('Add record',async()=>{
        const {manage}=await import('./admin-accounts.js');
        manage('players',r,action=>{notice.textContent=action==='note'?'Private note added.':'Warning recorded.';});
      },'small')}]:[]
  ];
  let platforms=platformBreakdown(rows,p.get('platform'));
  const trend=playerTrends(detail?rows:platforms.rows,Number(days.value),until,bounds);
  if(detail){
    const selected=bucketPlayers(trend,bucket);
    platforms=platformBreakdown(selected,p.get('platform'));
    trend.rows=platforms.rows;
    trend.fresh=trend.rows.filter(r=>r.isNew).length;
    trend.returning=trend.rows.length-trend.fresh;
    trend.repeat=trend.rows.filter(r=>r.multiple).length;
  }
  const visible=trend.rows;
  list('players',visible,p,actions(link('Player directory','/players','text-link','external')),cols,{
    placeholder:'Search player or identity',heading:'Players',sort:'seconds',category,scope:playerActivity(trend,category,bucket,platforms,context,p),
    filters:[['','All players'],['new','New players'],['returning','Returning players'],['repeat','Multiple sessions'],
      ['linked','Linked account'],['unlinked','Unlinked'],['friendly','With team kills'+periodLabel],['leaders','Leaders'+periodLabel]],
    label:r=>[r.name,r.identity,platformNames[r.platform]].join(' '),match:(r,v)=>!v||({new:r.isNew,returning:!r.isNew,repeat:r.multiple,
      linked:!!r.account,unlinked:!r.account,friendly:r.friendly>0,leaders:r.led>0}[v])
  });
  return {platforms,visible};
}

async function playerView(params,signal,force){
  const period=Number(days.value),now=Math.floor(Date.now()/1000);
  const bounds=playerBuckets(period,now);
  const reusable=!force&&lastPlayers?.period===period&&lastPlayers.at>Date.now()-60000&&
    (period===1||lastPlayers.bounds[0].start===bounds[0].start);
  if(!reusable){
    const rows=await get(root+'players?'+query({days:period,since:bounds[0].start}),signal);
    if(signal.aborted)return;
    lastPlayers={period,bounds,rows,until:now,at:Date.now(),reports:new Map()};
  }
  const data=lastPlayers;
  const bucket=/^\d{1,2}$/.test(params.get('bucket'))?Number(params.get('bucket')):-1;
  const context={bounds:data.bounds,until:data.until,bucket};
  const {platforms,visible}=players(data.rows,params,context);
  const detail=data.bounds[bucket];
  if(!detail)return;
  try{
    const [module,report]=await Promise.all([import('./admin-player-timeline.mjs'),data.reports.get(bucket)??
      get(root+'players/timeline?'+query({from:detail.start,until:detail.end}),signal)]);
    if(signal.aborted)return;
    data.reports.set(bucket,report);
    context.heading.textContent=context.label=module.rangeLabel(detail);
    module.drawPlayerTimeline(context.chart,report,detail,platforms,visible);
  }catch(error){
    if(!signal.aborted)context.chart.replaceChildren(actions(muted(error.message),button('Retry',()=>load(true),'small','refresh')));
  }
}

async function load(force=false){
  active?.abort();
  const controller=new AbortController(),signal=controller.signal;active=controller;
  const params=new URLSearchParams(location.search);
  const requested=params.get('view')||'overview';
  const view=['tools','issues'].includes(requested)&&!canWrite()?'overview':requested;
  $('adminView').value=pageName(view);
  const allOption=days.querySelector('option[value="all"]');
  if(view==='sessions'&&!allOption)days.add(new Option('All dates','all'));
  if(view!=='sessions')allOption?.remove();
  days.value=[...days.options].some(o=>o.value===params.get('days'))?params.get('days'):'7';
  $('period').hidden=!['overview','missions','sessions','players','issues'].includes(view);
  for(const a of tabs){
    a.href=admin(a.dataset.view);
    if(a.dataset.view===pageName(view))a.setAttribute('aria-current','page');else a.removeAttribute('aria-current');
  }
  work.setAttribute('aria-busy','true');notice.textContent='';refresh.disabled=true;
  if(view!=='players')lastPlayers=null;
  if(!force&&!lastPlayers)work.replaceChildren(el('div','skeleton'));
  document.title=($('adminNav').querySelector('[aria-current]')?.textContent||'Administration')+' — Administration · Global Conflicts';
  try{
    async function overviewData(){
      if(!force && lastSummary?.days===days.value && lastSummary.at>Date.now()-15000)return lastSummary.data;
      const data=await get(root+'overview?days='+days.value,signal);
      if(!signal.aborted)lastSummary={days:days.value,data,at:Date.now()};
      return data;
    }
    if(view==='sessions'&&days.value==='all'){
      await allDates(params,work,signal,navigate,sessionColumns);
    }else if(view==='overview'||view==='sessions'){
      const data=await overviewData();
      if(!signal.aborted)(view==='overview'?overview:sessions)(data,params);
    }else if(view==='missions'){
      const [stats,catalog,canEdit,{packSize}]=await Promise.all([overviewData(),get('/api/catalog/browse',signal),
        canWrite()&&fetch('/api/mission-editor/access',{cache:'no-store',signal}).then(r=>r.ok).catch(()=>false),
        import('./mission-browser.mjs?v=13')]);
      if(!signal.aborted)missions(stats,catalog,params,canEdit,packSize);
    }else if(view==='players'){
      await playerView(params,signal,force);
    }else if(['session','server'].includes(view)){
      const {investigate}=await import('./admin-performance.mjs');
      if(!signal.aborted)await investigate(view,params,work,signal,navigate);
    }else if(['accounts','media','activity'].includes(view)){
      const {review}=await import('./admin-accounts.js');
      if(!signal.aborted)await review(view,params,work,signal,()=>load(true));
    }else if(view==='tools'||view==='issues'){
      const storage=await import('./admin-storage.js');
      if(!signal.aborted)await storage[view](work,signal,params);
    }else throw Error('View not found.');
  }catch(e){
    if(signal.aborted)return;
    work.replaceChildren(surface(empty(e.message),actions(button('Try again',()=>load(true)),link('Overview',admin('overview')))));
  }finally{
    if(!signal.aborted){work.setAttribute('aria-busy','false');refresh.disabled=false;}
  }
}
function navigate(url,inline=false){
  history.pushState(null,'',url);
  const ready=load();
  if(!inline)window.scrollTo({top:0,behavior:'instant'});
  return ready;
}
document.querySelector('main.admin').addEventListener('click',event=>{
  const a=event.target.closest('a');
  if(!a || a.origin!==location.origin || a.pathname!=='/admin' || event.defaultPrevented ||
    event.button!==0 || event.ctrlKey||event.metaKey||event.shiftKey||event.altKey || a.target)return;
  event.preventDefault();if($('review').open)$('review').close();
  const next=new URL(a.href);
  if(!a.closest('.player-activity')||next.searchParams.get('view')!=='players')return navigate(a.href);
  const current=new URLSearchParams(location.search);
  const bucket=current.get('bucket');
  // The search, filter and cursor can change without recreating these links.
  if(!a.closest('.metrics'))for(const key of ['q','filter']){
    if(current.has(key))next.searchParams.set(key,current.get(key));else next.searchParams.delete(key);
  }
  if(bucket&&bucket===next.searchParams.get('bucket')){
    for(const key of ['at','host'])if(current.has(key))next.searchParams.set(key,current.get(key));
  }
  const ready=navigate(next.href,true);
  if(!event.detail&&a.matches('.day-icon,.bucket'))ready.then(()=>{
    if(location.href!==next.href||document.activeElement!==document.body)return;
    const target=next.searchParams.has('bucket')?work.querySelector('.chart-control')
      :work.querySelectorAll('.player-activity .bucket')[Number(bucket)];
    (target??work.querySelector('.player-day .day-icon'))?.focus({preventScroll:true});
  });
});
days.onchange=()=>{
  const p=new URLSearchParams(location.search);
  if(p.get('view')==='players'){p.delete('at');p.delete('host');}
  for(const key of ['view','from','until','days','offset','bucket'])p.delete(key);
  navigate(admin(new URLSearchParams(location.search).get('view')||'overview',Object.fromEntries(p)));
};
refresh.onclick=()=>load(true);
window.addEventListener('popstate',()=>{if($('review').open)$('review').close();load();});
window.addEventListener('pageshow',e=>{if(e.persisted)load(true);});
load();
