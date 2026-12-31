import {el,svg,icon,link,select,muted,num,missionUrl,runUrl,time,updateAddress} from './admin-ui.mjs';
import {platformSegments} from './admin-player-trends.mjs';

const date=(at,options)=>new Date(at*1000).toLocaleDateString(undefined,options);
const shortDate=at=>date(at,{month:'short',day:'numeric'});
const zone=at=>new Intl.DateTimeFormat(undefined,{timeZoneName:'short'}).formatToParts(new Date(at*1000))
  .find(p=>p.type==='timeZoneName')?.value;
const clockFormat=new Intl.DateTimeFormat(undefined,{hourCycle:'h23',hour:'2-digit',minute:'2-digit',second:'2-digit'});
const isoClock=at=>clockFormat.format(at*1000);
const clamp=(v,lo,hi)=>Math.max(lo,Math.min(hi,v));

export function rangeLabel({start,end}){
  if(end-start<4*3600)return shortDate(start)+' · '+time(start,true)+'–'+time(end,true);
  if(end-start>26*3600)return shortDate(start)+' – '+shortDate(end-1);
  return date(start,{weekday:'short',month:'short',day:'numeric'});
}

export function ticks({start,end}){
  const duration=end-start;
  if(duration<4*3600)return Array.from({length:5},(_,i)=>({at:start+i*duration/4,label:time(start+i*duration/4,true)}));
  const axis=[];
  const day=new Date(start*1000),multi=duration>26*3600;
  for(let i=0;i<=6;i++){
    const at=new Date(day.getFullYear(),day.getMonth(),day.getDate()+(multi?i:0),multi?0:i*4).getTime()/1000;
    axis.push({at,label:multi?shortDate(at):i===6?'24:00':time(at,true)});
  }
  return axis;
}

// Smooth in time, not by sample index. A 10-minute plateau must carry the
// same weight regardless of how many times the server reported it. Integrate
// a triangular window over each interval, never across gaps or restarts.
function trendPoints(run,radius){
  const first=run[0],last=run.at(-1);
  const peak=run.reduce((a,b)=>a.players>=b.players?a:b);
  const points=[[first.from,first.players]];
  const area=t=>{const x=clamp(t/radius,-1,1);return x*(2-Math.abs(x));};
  // Align the grid to the real peak instead of inserting a second point
  // almost on top of it. The cursor and peak remain exact in both modes.
  const step=radius/3;
  let lo=0;
  for(let k=1-Math.ceil((peak.from-first.from)/step);peak.from+k*step<last.until;k++){
    const at=peak.from+k*step;
    if(!k){points.push([at,peak.players]);continue;}
    while(run[lo].until<=at-radius)lo++;
    let sum=0,weight=0;
    for(let i=lo;i<run.length&&run[i].from<at+radius;i++){
      const s=run[i],w=area(s.until-at)-area(s.from-at);
      sum+=w*s.players;weight+=w;
    }
    points.push([at,sum/weight]);
  }
  points.push([last.until,last.players]);
  return points;
}

// Monotone cubic Hermite interpolation. Flatten the tangent at reversals
// so neither the stroke nor its fill can overshoot adjacent readings.
function curve(points){
  const slope=i=>(points[i+1][1]-points[i][1])/(points[i+1][0]-points[i][0]);
  const fmt=n=>+n.toFixed(3);
  let path='',tangent=0;
  for(let i=0;i<points.length-1;i++){
    const [x,y]=points[i],[u,v]=points[i+1],dx=(u-x)/3;
    const a=slope(i),b=i+2<points.length?slope(i+1):0;
    const next=a*b>0?2*a*b/(a+b):0;
    path+='C'+[x+dx,y+dx*tangent,u-dx,v-dx*next,u,v].map(fmt).join(' ');
    tangent=next;
  }
  return path;
}

export function playerPath(segments,start,end,ceiling,smooth=true){
  const x=t=>1000*(t-start)/(end-start),y=n=>176-168*n/ceiling;
  const coord=(t,n)=>[+x(t).toFixed(3),+y(n).toFixed(3)].join(' ');
  const radius=Math.min((end-start)/80,1800);
  let line='',fill='',run=[];
  function finish(){
    if(!run.length)return;
    const first=run[0];
    let path='M'+coord(first.from,first.players);
    if(smooth&&run.length>1){
      const points=trendPoints(run,radius);
      path+=curve(points.map(([t,n])=>[x(t),y(n)]));
    }else{
      for(const s of run){
        if(s!==first)path+='V'+(+y(s.players).toFixed(3));
        path+='H'+(+x(s.until).toFixed(3));
      }
    }
    line+=path;fill+=path+'V176H'+(+x(first.from).toFixed(3))+'Z';
    run=[];
  }
  for(const s of segments){
    const from=Math.max(start,s.from),until=Math.min(end,s.until);
    if(from>=until)continue;
    if(run.length&&run.at(-1).until!==from)finish();
    run.push({from,until,players:s.players});
  }
  finish();
  return {line,fill};
}

function atOrBefore(items,at,key){
  let lo=0,hi=items.length;
  while(lo<hi){
    const i=(lo+hi)>>1;
    if(items[i][key]<=at)lo=i+1;else hi=i;
  }
  return items[lo-1];
}
export function readingAt({segments,missions},at){
  const p=atOrBefore(segments,at,'from'),m=atOrBefore(missions,at,'start');
  return {players:p&&at<p.until?p.players:null,mission:m&&(at<m.end||at===m.start)?m:null};
}

// Keep a linear clock. Group brief mission changes together but leave long
// quiet stretches in the overview, where they can still be explored.
export function playerWindow(range,segments,missions,peak){
  if(!peak?.players||range.end-range.start<23*3600||range.end-range.start>26*3600)return range;
  const threshold=Math.ceil(peak.players/5);
  const groups=[];
  for(const s of segments){
    if(s.players<threshold)continue;
    const last=groups.at(-1);
    if(last&&s.from-last.end<=45*60)last.end=s.until;
    else groups.push({start:s.from,end:s.until});
  }
  const group=groups.find(g=>g.start<=peak.from&&peak.from<g.end);
  let {start,end}=group;
  for(const m of missions){
    if(m.start>=group.end||m.end<=group.start)continue;
    start=Math.min(start,Math.max(group.start-900,m.start));
    end=Math.max(end,Math.min(group.end+900,m.end));
  }
  const pad=Math.max(300,Math.round((end-start)*0.06));
  // Round outward to quarter hours so the first view has readable boundaries.
  const lo=Math.floor((start-pad)/900)*900,hi=Math.ceil((end+pad)/900)*900;
  const width=Math.max(3600,Math.ceil((hi-lo)/1200)*1200);
  return fitWindow(range,Math.floor(((lo+hi-width)/2)/60)*60,width,0);
}

export function fitWindow(range,anchor,width,fraction=.5){
  const span=clamp(Math.round(width),600,range.end-range.start);
  const start=clamp(Math.round(anchor-span*fraction),range.start,range.end-span);
  return {start,end:start+span};
}

function jump(symbol,label){
  const a=link('','#','admin-button day-icon',symbol);
  a.title=label;a.setAttribute('aria-label',label);
  return a;
}

export function drawPlayerTimeline(container,report,range,platforms,rows){
  const {start,end}=range,span=end-start,multi=span>26*3600;
  const percent=f=>clamp(f,0,1)*100+'%';
  const short=at=>multi?time(at):time(at,true);
  const transition=zone(start)!==zone(end-1);
  const clock=at=>(multi?shortDate(at)+' ':'')+isoClock(at)+(transition?' '+zone(at):'');
  const tz=transition?zone(start)+' / '+zone(end-1):zone(start);
  const hosts=report.servers;
  const params=new URLSearchParams(location.search);
  const picker=hosts.length>1?select('Game server',hosts.map((s,i)=>[String(i),s.name||'Server '+(i+1)])):null;
  const filtered=!!platforms.current;
  const hostRows=hosts.map(host=>filtered?{...host,segments:platformSegments(rows,host.id,start,report.observedUntil)}:host);
  let smooth=true;
  if(picker){
    const saved=hosts.findIndex(h=>h.id===params.get('host'));
    picker.value=String(saved>=0?saved:Math.max(0,hostRows.findIndex(h=>h.segments.length)));
    picker.onchange=()=>{
      updateAddress({host:hosts[Number(picker.value)].id});
      render();
      picker.focus({preventScroll:true});
    };
  }

  function render(){
    const host=hostRows[Number(picker?.value||0)]??{missions:[],segments:[]};
    const {segments,missions}=host;
    const peak=segments.reduce((best,s)=>!best||s.players>best.players?s:best,null);
    const focus=playerWindow(range,segments,missions,peak);
    let view=focus,at;
    const scale=t=>percent((t-view.start)/(view.end-view.start));
    const mode=el('button','day-mode');
    mode.type='button';
    const legend=filtered?platforms.choices[platforms.current]+' · Recorded players':'Players online';
    const heading=el('div','day-key',segments.length?mode:el('span','',legend),
      muted(tz),picker);
    const scaleStep=peak?.players>40?10:peak?.players>12?5:1;
    const ceiling=Math.max(2,Math.ceil((peak?.players||1)/(scaleStep*2))*scaleStep*2);
    const plot=el('div','plot day-plot');
    const graph=svg('svg',{viewBox:'0 0 1000 180',preserveAspectRatio:'none','aria-hidden':true});
    const axis=el('div','chart-axis'),labels=el('div','day-ticks'),bands=el('div','day-missions');
    for(const level of [0,ceiling/2,ceiling]){
      const y=176-168*level/ceiling;
      graph.append(svg('line',{x1:0,x2:1000,y1:y,y2:y,class:'chart-grid'}));
      const label=el('span','',num(level));label.style.top=y/1.8+'%';axis.append(label);
    }
    const options=[['','No mission recorded']];
    const missionBands=new Map();
    for(const [i,m] of missions.entries()){
      const caption=(m.start<start?time(m.start):short(m.start))+(m.end>m.start?' – '+short(m.end):'')+' · '+m.name;
      const marker=svg('line',{y1:0,y2:180,class:'phase-line'});
      graph.append(marker);
      const band=el('button','mission-band',el('span','',m.name));
      band.type='button';band.title=caption;band.setAttribute('aria-label',caption);
      band.onclick=()=>choose(m.start,true);
      options.push([String(i),caption]);
      bands.append(band);missionBands.set(m,{band,marker,index:String(i)});
    }
    const area=svg('path',{class:'chart-fill'}),stroke=svg('path',{class:'chart-line'});
    graph.append(area,stroke);
    function trace(){
      const {line,fill}=playerPath(segments,view.start,view.end,ceiling,smooth);
      area.setAttribute('d',fill);stroke.setAttribute('d',line);
      mode.replaceChildren(icon(smooth?'curve':'steps'),legend);
      mode.title=smooth?'Smoothed trend · Show exact steps':'Recorded counts · Show smooth trend';
      mode.setAttribute('aria-label',legend+' · '+mode.title);
    }
    mode.onclick=()=>{smooth=!smooth;trace();};
    const cursor=el('span','cursor'),dot=el('span','day-dot'),preview=el('div','hover-text'),probe=el('span','cursor day-probe');
    preview.hidden=probe.hidden=true;
    preview.setAttribute('aria-hidden','true');
    const slider=el('input','chart-control');
    slider.type='range';slider.min=0;slider.max=span-1;slider.step=1;
    slider.setAttribute('aria-label','Inspect player count and mission by time');
    const selector=select('Mission by load time',options);
    selector.options[0].disabled=true;
    const stamp=el('time','clock'),value=el('strong');
    const catalog=jump('missions','Open mission'),log=jump('sessions','Inspect session at selected time');
    const readout=el('div','day-reading',el('div','day-values',stamp,icon('players'),value),missions.length?selector:null,catalog,log);
    const description=({players,mission},at)=>[clock(at),players==null?'No reading':num(players)+(players===1?' player':' players'),mission?.name]
      .filter(Boolean).join(' · ');
    let selected;
    function choose(timestamp,remember=false){
      at=clamp(Math.floor(timestamp),start,end-1);
      if(at<view.start||at>=view.end)paint(fitWindow(range,at,view.end-view.start));
      if(remember)updateAddress({at,host:picker?host.id:null});
      const detail=readingAt(host,at),{players,mission}=detail;
      slider.value=at-start;slider.setAttribute('aria-valuetext',description(detail,at));
      cursor.style.left=dot.style.left=scale(at);
      dot.hidden=players==null;
      if(players!=null)dot.style.top=(176-168*players/ceiling)/1.8+'%';
      stamp.textContent=clock(at);stamp.dateTime=new Date(at*1000).toISOString();
      value.textContent=players==null?'—':num(players);
      value.title=players==null?'No reading':players+' online';
      selected?.band.removeAttribute('aria-current');
      selected=missionBands.get(mission);
      selected?.band.setAttribute('aria-current','true');
      selector.value=selected?.index??'';
      selector.title=selector.selectedOptions[0]?.textContent||'';
      catalog.hidden=!mission?.missionId;log.hidden=!mission;
      if(!catalog.hidden)catalog.href=missionUrl(mission.missionId);
      if(mission)log.href=runUrl({server:host.id,session:mission.session},at-mission.start);
    }
    selector.onchange=()=>{if(selector.value!=='')choose(missions[Number(selector.value)].start,true);};
    slider.onpointermove=e=>{
      if(e.pointerType==='touch'||e.buttons)return;
      const rect=slider.getBoundingClientRect();
      if(!rect.width)return;
      const f=clamp((e.clientX-rect.left)/rect.width,0,1),at=view.start+Math.round(f*(view.end-view.start-1));
      preview.hidden=probe.hidden=false;preview.textContent=description(readingAt(host,at),at);
      probe.style.left=preview.style.left=f*100+'%';preview.style.transform='translateX(-'+f*100+'%)';
    };
    slider.onpointerleave=slider.onpointerdown=()=>{preview.hidden=probe.hidden=true;};
    slider.oninput=()=>choose(start+Number(slider.value));
    slider.onchange=()=>choose(start+Number(slider.value),true);
    slider.onkeydown=e=>{
      if(e.key==='ArrowLeft'||e.key==='ArrowRight'){
        e.preventDefault();
        choose(start+Number(slider.value)+(e.key==='ArrowLeft'?-1:1)*(e.shiftKey?3600:60),true);
      }
    };
    const future=el('i','day-future');
    if(report.observedUntil<end)plot.append(future);
    const strip=el('div','day-overview'),windowBox=el('span','day-window');
    const mini=svg('svg',{viewBox:'0 0 1000 180',preserveAspectRatio:'none','aria-hidden':true});
    const overview=playerPath(segments,start,end,ceiling);
    mini.append(svg('path',{d:overview.fill}),svg('path',{d:overview.line,class:'outline'}));
    strip.append(mini,windowBox);
    function control(symbol,label,fn){
      const b=el('button','day-tool',icon(symbol));
      b.type='button';b.title=label;b.setAttribute('aria-label',label);b.onclick=fn;
      return b;
    }
    const less=control('minus','Zoom out',()=>zoom(2,at));
    const more=control('plus','Zoom in',()=>zoom(.5,at));
    const full=control('expand',multi?'Show full period':span<23*3600?'Show full interval':'Show full day',()=>move(range));
    if(peak?.players){
      const reset=control('focusPeak','Focus peak activity',()=>{paint(focus);choose(peak.from,true);});
      reset.classList.add('day-peak');reset.append('Peak '+num(peak.players));
      heading.insertBefore(reset,mode.nextSibling);
    }
    const nav=el('div','day-zoom',strip,less,more,full);
    function paint(next){
      view=next;
      const width=view.end-view.start;
      slider.min=view.start-start;slider.max=view.end-start-1;
      less.disabled=full.disabled=width===span;more.disabled=width<=600;
      windowBox.style.left=percent((view.start-start)/span);
      windowBox.style.width=percent(width/span);
      future.style.left=scale(report.observedUntil);
      preview.hidden=probe.hidden=true;
      labels.replaceChildren();
      const marks=width===span?ticks(range):Array.from({length:5},(_,i)=>{
        const t=view.start+width*i/4;
        return {at:t,label:multi&&width>86400?shortDate(t):t===end&&span>=23*3600&&!multi?'24:00':time(t,true)};
      });
      for(const tick of marks){
        const label=el('span','',tick.label);label.style.left=scale(tick.at);labels.append(label);
      }
      for(const [m,{marker,band}] of missionBands){
        const left=scale(m.start);
        marker.style.display=m.start>=view.start&&m.start<view.end?'':'none';
        marker.setAttribute('x1',left);marker.setAttribute('x2',left);
        band.hidden=m.end<=view.start||m.start>=view.end;
        band.style.left=left;
        band.style.width=percent((Math.min(m.end,view.end)-Math.max(m.start,view.start))/width);
      }
      trace();
    }
    function move(next,remember=true){
      paint(next);
      const t=at>=view.start&&at<view.end?at:(view.start+view.end)/2;
      choose(t,remember&&t!==at);
    }
    function zoom(factor,anchor,fraction=.5){
      move(fitWindow(range,anchor,(view.end-view.start)*factor,fraction));
    }
    plot.addEventListener('wheel',e=>{
      if(e.ctrlKey||e.metaKey||!e.deltaY||!segments.length)return;
      const rect=plot.getBoundingClientRect();
      if(!rect.width)return;
      const f=clamp((e.clientX-rect.left)/rect.width,0,1);
      const delta=clamp(e.deltaY*(e.deltaMode?32:1),-160,160);
      const width=view.end-view.start;
      if(delta>0&&width===span||delta<0&&width===600)return;
      e.preventDefault();
      zoom(2**(delta/200),view.start+width*f,f);
    },{passive:false});
    const position=e=>{
      const rect=strip.getBoundingClientRect();
      return start+span*(e.clientX-rect.left)/rect.width;
    };
    let offset=0;
    strip.onpointerdown=e=>{
      if(e.button!==0)return;
      strip.setPointerCapture(e.pointerId);
      const t=position(e);
      offset=t>=view.start&&t<view.end?t-(view.start+view.end)/2:0;
      move(fitWindow(range,t-offset,view.end-view.start),false);
    };
    strip.onpointermove=e=>{
      if(strip.hasPointerCapture(e.pointerId))move(fitWindow(range,position(e)-offset,view.end-view.start),false);
    };
    strip.onlostpointercapture=()=>choose(at,true);
    paint(focus);
    plot.append(graph,axis,bands,labels);
    if(!segments.length)plot.append(el('span','day-empty',filtered?'No timed player records':'No player counts recorded'));
    container.replaceChildren(heading,plot);
    if(segments.length||missions.length){
      plot.append(cursor,dot,slider,probe,preview);
      const saved=Number(new URLSearchParams(location.search).get('at'));
      if(segments.length)container.append(nav);
      choose(saved>=start&&saved<end?saved:peak?.from??missions[0]?.start??start);
      container.append(readout);
    }
  }
  render();
}
