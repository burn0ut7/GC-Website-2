import {el,button,link,select,actions,title,surface,stack,num,muted,note,time,seconds,empty,facts,metrics,query,table,admin,root,
  missionUrl,playerUrl,recordUrl,playbackUrl,runUrl,updateAddress,get,dash} from './admin-ui.mjs';
import {elapsed,eventSummary} from './session-events.mjs';
import {timeline,bestPoint,flagged} from './admin-timeline.mjs';

function absolute(origin,offset){
  return new Date((origin+offset)*1000).toISOString().slice(11,23);
}
function frameTable(rows,start,choose){
  return table('Engine samples',[
    {key:'at',label:'UTC',cell:p=>button(absolute(start,p.at),()=>choose(Math.round(p.at)),'inline')},
    {key:'fps',label:'FPS',cls:'numeric',cell:p=>el('span',p.fps<15?'hot':'',num(p.fps,1))},
    {key:'avgMs',label:'Avg ms',cls:'numeric',cell:p=>num(p.avgMs,1)},
    {key:'maxMs',label:'Max ms',cls:'numeric',cell:p=>el('span',p.maxMs>=100?'hot':'',num(p.maxMs,1))},
    ...[['players','Players'],['ai','AI'],['vehicles','Vehicles']].map(([key,label])=>({key,label,cls:'numeric'})),
    {key:'memory',label:'GB',cls:'numeric',cell:p=>p.memory==null?dash:num(p.memory/1e6,2)},
    {key:'warnings',label:'Warnings',cls:'numeric'},{key:'errors',label:'Errors',cls:'numeric'}
  ],rows,{sort:'at',ascending:true,pageSize:12,noRows:'No engine samples in this window.'});
}
function historyTable(rows,start,choose){
  return table('History intervals',[
    {key:'at',label:'Interval',cell:p=>button(elapsed(p.from)+'–'+elapsed(p.at),()=>choose(Math.round((p.from+p.at)/2)),'inline')},
    {label:'UTC',cell:p=>absolute(start,p.at)},{key:'samples',label:'Samples',cls:'numeric'},
    {key:'fps',label:'Mean FPS',cls:'numeric',cell:p=>num(p.fps,1)},
    {key:'low',label:'Below 15 FPS',cls:'numeric',cell:p=>el('span',p.low?'hot':'',num(p.low))},
    {key:'newMin',label:'New low FPS',cls:'numeric',cell:p=>num(p.newMin,1)},
    {label:'Coverage',cell:p=>p.gap?note('Gap','bad'):dash}
  ],rows,{sort:'at',ascending:true,pageSize:10,noRows:'No history samples in this window.'});
}
function eventTable(data,users,choose,samples,after){
  const human=(id,name)=>users.has(id)?link(name||users.get(id),playerUrl(id)):name||dash;
  const rows=data.items.map(event=>({at:event.sessionSeconds+data.offset,event}));
  const first=after?rows.at(0)?.at??Infinity:-Infinity,last=data.next?rows.at(-1)?.at??-Infinity:Infinity;
  for(const sample of samples)if(sample.at>=first && sample.at<=last)rows.push({at:sample.at,sample});
  rows.sort((a,b)=>a.at-b.at);
  return table('Events',[
    {label:'UTC',cell:r=>button(absolute(data.origin,r.at),()=>choose(Math.round(r.at)),'inline')},
    {label:'Event',cell:({event,sample})=>{
      if(sample){
        const label=sample.maxMs!=null?num(sample.maxMs,1)+' ms max · '+num(sample.fps,1)+' FPS':num(sample.fps,1)+' FPS mean';
        const context=sample.maxMs!=null?[sample.errors?sample.errors+' errors':null,sample.warnings?sample.warnings+' warnings':null]
          .filter(Boolean).join(' · '):elapsed(sample.from)+'–'+elapsed(sample.at);
        return stack(el('strong',flagged(sample)?'hot':'',label),context);
      }
      const {label,context}=eventSummary(event);
      return stack(label,context);
    }},
    {label:'Actor',cell:({event:r,sample})=>r?human(r.actor,r.actorName):muted(sample.maxMs!=null?'Server':'History')},
    {label:'Target',cell:({event:r})=>r?human(r.target,r.targetName):dash},
    {label:'',cell:({event:r,sample:p})=>{
      const detail=el('details','event-detail',el('summary','','Details'));
      const rows=r?[['Sequence',r.sequence],['Weapon',r.weapon],['Damage',r.reportedDamage],['Relation',r.relation],['Distance (m)',r.distanceMetres],['Record',r.detail]]:
        [['Mean frame (ms)',p.avgMs],['Minimum (ms)',p.minMs],['Players',p.players],['AI',p.ai],['Vehicles',p.vehicles],
         ['Memory (KB)',p.memory],['Samples',p.samples],['Below 15 FPS',p.low],['New minimum FPS',p.newMin]];
      detail.append(facts(rows.filter(([,v])=>v!=null&&v!=='')));return detail;
    }}
  ],rows,{pageSize:rows.length||1,noRows:'No matching events in this window.'});
}

function fileButton(report,period){
  const download=button('Download JSON',()=>{
    const body={server:report.session.server,origin:report.session.start,...period,frames:report.frames.filter(r=>r.at>=period.from && r.at<period.until)};
    const url=URL.createObjectURL(new Blob([JSON.stringify(body)],{type:'application/json'}));
    const a=link('',url);a.download='server-'+(body.origin+body.from)+'.json';a.click();setTimeout(()=>URL.revokeObjectURL(url),5000);
  },'admin-button','download');
  return download;
}

function exportLink(tools,endpoint,id,signal){
  const download=link('Download JSON',endpoint+'&download=true','admin-button','download');
  download.download='';
  let page=1,busy=false;
  download.onclick=async e=>{
    e.preventDefault();if(busy)return;
    busy=true;download.setAttribute('aria-busy','true');
    try{
      const data=await get(download.href,signal);
      if(signal.aborted || !download.isConnected)return;
      const {from,until,next}=data.window;
      const url=URL.createObjectURL(new Blob([JSON.stringify(data)],{type:'application/json'}));
      const file=link('',url);file.download='session-'+id+'-'+from+'-'+until+'-'+page+'.json';file.click();
      setTimeout(()=>URL.revokeObjectURL(url),5000);
      if(next!=null){
        download.href=endpoint+'&download=true&after='+next;
        download.lastChild.textContent='Download part '+(++page);
        tools.replaceChildren(muted('More events available'),download);
      }else{
        download.href=endpoint+'&download=true';page=1;download.lastChild.textContent='Download JSON';
        tools.replaceChildren(download);
      }
    }catch(error){if(!signal.aborted && download.isConnected)tools.replaceChildren(muted(error.message),download);}
    finally{busy=false;download.removeAttribute('aria-busy');}
  };
  tools.replaceChildren(download);
}
export async function investigate(view,params,work,signal){
  const standalone=view==='server',server=params.get('server'),id=params.get('session');
  const valid=s=>/^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i.test(s);
  if(!valid(server)||(!standalone&&!valid(id)))throw Error('Record unavailable.');
  const path=root+'sessions/'+server+'/'+id;
  let report,users=new Map(),roster=[];
  if(standalone){
    const data=await get(root+'server/'+server+'?'+query({until:params.get('end')}),signal);
    report={session:{...data,frames:undefined,name:'Server log'},frames:data.frames,history:[],phases:[]};
  }else{
    [report,roster]=await Promise.all([get(path,signal),get(root+'players?'+query({server,session:id,days:7}),signal)]);
    users=new Map(roster.map(p=>[p.identity,p.name]));
  }
  if(signal.aborted)return;
  const {session:s,frames,phases,history:intervals}=report;
  const duration=Math.max(1,s.end-s.start,Math.ceil(intervals.at(-1)?.at||0));
  const available=frames.length||intervals.length;
  const back=link(standalone?'Overview':'Sessions',admin(standalone?'overview':'sessions'),'text-link','back');
  const related=actions(back);
  if(standalone){
    if(Date.now()/1000-s.end<89*86400)related.append(link('Earlier',admin('server',{server,end:s.start})));
    if(s.end<Date.now()/1000-30)related.append(link('Later',admin('server',{server,end:Math.min(s.end+3600,Math.floor(Date.now()/1000))})),link('Latest',admin('server',{server})));
  }else{
    if(s.mission)related.append(link('Mission',missionUrl(s.mission)));
    const stream=s.source||'session';
    related.append(link('Play record',recordUrl(s)),link('Source data','/admin/data?'+query({stream,id,server})));
    if(s.recording)related.append(link('Replay',playbackUrl(s),'text-link','play'));
  }
  const context=el('div','breadcrumb',related,muted([s.map,time(s.start),seconds(duration)].filter(Boolean).join(' · ')));
  work.replaceChildren(context,title(s.name,standalone?muted(time(s.end)):note(s.status)));
  if(!standalone)work.append(metrics([
    ['Recorded players',num(s.players)],['Peak AI',num(s.ai)],[(s.game?'Game':'Session')+' FPS',num(s.fps,1)],
    ['Worst frame',s.frame==null?dash:num(s.frame,1)+' ms',null,s.frame>=100]
  ]));
  const flags=[];
  if(report.truncated)flags.push('Timeline limited to the first 20,000 frames or 10,000 history snapshots.');
  if(report.missingRevisions?.length)flags.push('Gaps in mission history');
  if(report.dropped>0)flags.push(num(report.dropped)+' dropped events');
  if(!standalone && report.eventOffset==null)flags.push('Session events unavailable');
  if(!standalone && !s.mission)flags.push(s.link==='ambiguous'?'Multiple catalog matches':'No catalog match');
  if(flags.length)work.append(el('p','feedback',flags.join(' · ')));
  const initial=params.has('at')?Number(params.get('at')):bestPoint(frames.length?frames:intervals);
  let current=Math.max(0,Math.min(duration,Math.round(Number.isFinite(initial)?initial:0)));
  let chart,version=0;
  const at=el('input');at.type='number';at.min='0';at.max=duration;at.step='1';at.setAttribute('aria-label','Session time in seconds');
  const span=select('Log window in seconds',[[30,'30 seconds'],[60,'1 minute'],[120,'2 minutes'],[300,'5 minutes']],params.get('span')||60);
  const eventFilter=select('Event type',[['','All events'],['admin','Admin actions'],['death','Deaths'],['damage','Damage'],['shot','Shots'],
    ['aiKill','AI kills'],['joined','Joins'],['left','Departures'],['slot','Slots'],['session','Session']],params.get('event'));
  const result=el('div','log-results'),framePane=el('div','sample-pane'),tools=el('div','log-tools');
  const clock=el('strong','clock'),phase=el('span','muted');
  const prev=button('−',()=>choose(current-Number(span.value)),'compact');
  const next=button('+',()=>choose(current+Number(span.value)),'compact');
  prev.setAttribute('aria-label','Previous window');next.setAttribute('aria-label','Next window');
  const controls=actions(prev,el('label','offset',at,'s'),next,span);
  const modes=[];
  if(!standalone&&report.eventOffset!=null)modes.push(['log','Timeline']);
  if(frames.length)modes.push(['frames','Engine samples']);
  if(intervals.length)modes.push(['history','History intervals']);
  const mode=select('Log view',modes,params.get('log'));
  if(modes.length>1)controls.append(mode);
  if(!standalone && report.eventOffset!=null)controls.append(eventFilter);
  const associations=actions();
  const heading=el('div','section-title',actions(clock,phase),tools);
  const windowBox=surface(heading,controls,associations,result,framePane);
  if(available){
    chart=timeline(report,duration,current,choose);
    work.append(chart.box);
  }else work.append(surface(empty('No performance samples recorded for this period.')));
  if(available||!standalone||s.sessions?.length)work.append(windowBox);
  if(roster.length){
    const details=el('details','surface roster',el('summary','',num(roster.length)+' players'));
    details.append(table('Players in session',[
      {key:'name',label:'Player',asc:true,cell:r=>link(r.name||r.identity,playerUrl(r.identity))},
      {key:'seconds',label:'Play time',cell:r=>elapsed(r.seconds)},
      ...[['kills','Player kills'],['ai','AI kills'],['deaths','Deaths'],['friendly','Team kills'],['shots','Shots']].map(([key,label])=>({key,label,cls:'numeric'}))
    ],roster,{sort:'seconds'}));work.append(details);
  }
  at.onchange=()=>choose(+at.value);span.onchange=eventFilter.onchange=mode.onchange=()=>choose(current);
  async function choose(time,initial=false){
    if(!Number.isFinite(time))return;
    current=Math.min(duration,Math.max(0,Math.round(time)));
    at.value=current;chart?.position(current);
    const width=Number(span.value);
    const from=Math.max(0,Math.min(current-Math.floor(width/2),duration-width+1)),until=from+width;
    const kind=eventFilter.value;
    if(!initial)updateAddress({at:current,span:width,event:kind,log:mode.value,end:standalone?s.end:null});
    const req=++version;
    prev.disabled=from===0;next.disabled=until>duration;
    clock.textContent=absolute(s.start,from).slice(0,8)+' – '+absolute(s.start,until).slice(0,8)+' UTC';
    phase.textContent=phases.filter(p=>p.at<=current).at(-1)?.name||'';
    framePane.replaceChildren();result.replaceChildren();
    const inRange=frames.filter(p=>p.at>=from&&p.at<until);
    const matching=intervals.filter(p=>p.from<until&&p.at>=from);
    framePane.hidden=mode.value==='log';
    eventFilter.hidden=mode.value!=='log';
    if(mode.value==='history')framePane.append(historyTable(matching,s.start,choose));
    else if(frames.length)framePane.append(frameTable(inRange,s.start,choose));
    associations.replaceChildren();
    if(standalone){
      for(const session of s.sessions||[]){
        if(session.start<s.start+until&&session.end>=s.start+from)
          associations.append(link(session.name,runUrl(session,Math.max(0,s.start+current-session.start)),'text-link','sessions'));
      }
      tools.replaceChildren(fileButton(report,{from,until}));return;
    }
    const endpoint=path+'/log?'+query({from,until,kind});
    exportLink(tools,endpoint,id,signal);
    if(mode.value!=='log')return;
    result.append(muted('Loading events…'));
    const pages=[];
    async function read(after){
      try{
        const data=await get(endpoint+(after!=null?'&after='+after:''),signal);
        if(signal.aborted||version!==req)return;
        const nav=actions();
        if(after!=null)nav.append(button('Previous events',()=>{pages.pop();read(pages.at(-1));}));
        if(data.next!=null)nav.append(button('Next events',()=>{pages.push(data.next);read(data.next);}));
        const sensors=inRange.length?inRange:matching;
        result.replaceChildren(el('div','section-title',el('h3','','Event log'),nav),eventTable(data,users,choose,sensors,after));
      }catch(e){
        if(req===version&&!signal.aborted)result.replaceChildren(muted(e.message),button('Retry',()=>read(after)));
      }
    }
    await read();
  }
  await choose(current,true);
}
