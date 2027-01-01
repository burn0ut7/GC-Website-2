import {el,button,select,actions,num,muted,note,svg,dash} from './admin-ui.mjs';
import {elapsed} from './session-events.mjs';

export function nearest(points,time){
  let low=0,high=points.length;
  while(low<high){const mid=(low+high)>>1;if(points[mid].at<time)low=mid+1;else high=mid;}
  if(!low)return points[0];
  if(low===points.length)return points[low-1];
  return time-points[low-1].at<=points[low].at-time?points[low-1]:points[low];
}
export const flagged=p=>p.maxMs>=100||p.low>0||(p.fps!=null&&p.fps<15);
export function bestPoint(data){
  if(!data.length)return 0;
  const score=p=>p.maxMs>=100?1000+p.maxMs:p.low>0?500+p.low:p.fps==null?-1:Math.max(0,100-p.fps);
  return data.reduce((a,b)=>score(b)>score(a)?b:a).at;
}

export function timeline({frames,history,phases,resources=[],session},duration,current,choose,standalone=false){
  const box=el('section','surface timeline');
  const options=[];
  if(frames.length)options.push(['maxMs','Max frame · ms'],['fps','Server FPS'],['players','Players'],['ai','AI'],['memory','Memory · GB'],['errors','Errors & warnings']);
  if(history.length)options.push(['mean','History · FPS']);
  if(resources.some(r=>r.cpu!=null))options.push(['cpu','Process CPU · %']);
  if(resources.length)options.push(['ram','Process RAM · GB']);
  if(resources.some(r=>r.receiveMbps!=null))options.push(['receiveMbps','Host download · Mbps']);
  if(resources.some(r=>r.sendMbps!=null))options.push(['sendMbps','Host upload · Mbps']);
  if(resources.some(r=>r.players!=null)&&!frames.some(r=>r.players!=null))options.push(['connected','Players online']);
  const type=select('Performance metric',options);
  const prev=button('Previous',()=>step(-1)),next=button('Next',()=>step(1));
  const value=el('div','chart-value'),jumps=actions(prev,next);
  const headline=el('div','section-title',actions(type,value),jumps);
  const plot=el('div','plot');
  const markers=el('div','phase-labels'),axis=el('div','chart-axis'),ticks=el('div','chart-ticks');
  const graph=svg('svg',{viewBox:'0 0 1000 180',preserveAspectRatio:'none','aria-hidden':true});
  const cursor=el('span','cursor'),preview=el('div','hover-text');
  preview.hidden=true;
  const slider=el('input','chart-control');slider.type='range';slider.min='0';slider.step='1';slider.max=Math.ceil(duration);
  slider.setAttribute('aria-label','Inspect time in log');
  plot.append(graph,markers,axis,ticks,cursor,slider,preview);
  const key=el('div','chart-key');
  box.append(headline,plot,key);
  let series,metric,hotspots;
  const clock=at=>standalone?new Date((session.start+at)*1000).toISOString().slice(11,19):elapsed(at);
  function atTime(time){
    const p=nearest(series,time);
    if(!p)return null;
    if(type.value==='mean')return time>=p.from&&time<=p.at?p:series.find(p=>time>=p.from&&time<=p.at);
    return Math.abs(p.at-time)<=18?p:null;
  }
  function label(p,short=false){
    const at=type.value==='mean'&&p.from!==p.at?clock(p.from)+'–'+clock(p.at):clock(p.at);
    const unit=({maxMs:' ms',fps:' FPS',mean:' FPS',memory:' GB',players:' players',connected:' players',ai:' AI',
      errors:' messages',cpu:'% CPU',ram:' GB RAM',receiveMbps:' Mbps down',sendMbps:' Mbps up'})[type.value];
    const parts=[at,metric(p)==null?dash:num(metric(p),1)+unit];
    if(!short){
      if(type.value==='mean')parts.push(num(p.samples)+' samples',p.low>0?p.low+' below 15 FPS':null);
      if(p.maxMs!=null && type.value!=='maxMs')parts.push(num(p.maxMs,1)+' ms max');
      if(p.maxMs!=null && type.value!=='fps')parts.push(num(p.fps,1)+' FPS');
    }
    return parts.filter(Boolean).join(' · ');
  }
  function step(direction){
    const candidates=direction<0?[...hotspots].reverse():hotspots;
    const target=candidates.find(p=>direction*(Math.round(p.at)-current)>0);
    if(target)choose(Math.round(target.at));
  }
  function position(at){
    current=Math.min(duration,Math.max(0,at));
    slider.value=current;slider.setAttribute('aria-valuetext',clock(current));
    cursor.style.left=current/duration*100+'%';
    const closest=atTime(current);
    value.textContent=closest?label(closest):clock(current)+' · '+dash;
    prev.disabled=!hotspots.some(p=>Math.round(p.at)<current);
    next.disabled=!hotspots.some(p=>Math.round(p.at)>current);
  }
  function draw(){
    const historic=type.value==='mean';
    const process=['cpu','ram','connected','receiveMbps','sendMbps'].includes(type.value);
    series=historic?history:process?resources:frames;hotspots=series.filter(flagged);
    metric=p=>type.value==='memory'?p.memory==null?null:p.memory/1e6:type.value==='errors'?p.errors+p.warnings:
      type.value==='ram'?p.bytes/1e9:type.value==='connected'?p.players:historic?p.fps:p[type.value];
    const max=series.reduce((n,p)=>Math.max(n,metric(p)??0),1);
    const step=Math.pow(10,Math.floor(Math.log10(max)))/2;
    const ceiling=Math.ceil(max/step)*step;
    const x=n=>Math.max(0,Math.min(1000,n/duration*1000));
    const y=n=>176-168*n/ceiling;
    graph.replaceChildren();ticks.replaceChildren();markers.replaceChildren();axis.replaceChildren();
    for(const fraction of [0,.5,1]){
      const level=ceiling*fraction;
      graph.append(svg('line',{x1:0,x2:1000,y1:y(level),y2:y(level),class:'chart-grid'}));
      const text=el('span','',num(level,1));text.style.top=y(level)/1.8+'%';axis.append(text);
    }
    for(let i=0;i<=4;i++)ticks.append(el('span','',standalone?clock(duration*i/4).slice(0,5):elapsed(duration*i/4)));
    let lastLabel=-Infinity;
    for(const p of phases){
      if(p.at>duration)continue;
      const pos=x(p.at);
      graph.append(svg('line',{x1:pos,x2:pos,y1:0,y2:180,class:'phase-line'}));
      if(pos-lastLabel>140 && pos<900){
        const label=el('span','',p.name.toLowerCase());label.style.left=pos/10+'%';markers.append(label);lastLabel=pos;
      }
    }
    const threshold=type.value==='maxMs'?100:['fps','mean'].includes(type.value)?15:null;
    if(threshold && threshold<=ceiling)graph.append(svg('line',{x1:0,x2:1000,y1:y(threshold),y2:y(threshold),class:'threshold'}));
    let line='',fill='',last=null,firstX=0,lastX=0,dots='';
    const finish=()=>{if(last)fill+='L'+lastX+' 176L'+firstX+' 176Z';last=null;};
    for(const p of series){
      const v=metric(p);
      if(v==null){finish();continue;}
      const at=x(p.at),height=y(v);
      if(p.gap || last && (p.at-last.at>(historic?90:18)||p.processStart!==last.processStart))finish();
      if(!last)firstX=historic?x(p.from):at;
      const path=(!last?'M'+firstX+' '+height:'')+(historic?'L'+x(p.from)+' '+height:'')+'L'+at+' '+height;
      line+=path;fill+=path;last=p;lastX=at;
      if(flagged(p))dots+='M'+at+' '+height+'h.01';
    }
    finish();
    graph.append(svg('path',{d:fill,class:'chart-fill'}),svg('path',{d:line,class:'chart-line'}),svg('path',{d:dots,class:'chart-hot'}));
    key.replaceChildren(muted(historic?'Interval means from mission history':process?'Server process':'Engine samples'));
    if(hotspots.length)key.append(note(hotspots.length+' flagged','bad'));
    if(!process)key.append(muted(historic?'Below 15 FPS':'≥ 100 ms or below 15 FPS'));
    if(standalone)key.append(muted('UTC'));
    jumps.hidden=!hotspots.length;
    prev.title='Previous flagged sample';next.title='Next flagged sample';
    position(current);
  }
  slider.onpointermove=e=>{
    const rect=slider.getBoundingClientRect();
    const fraction=Math.max(0,Math.min(1,(e.clientX-rect.left)/rect.width));
    const p=atTime(duration*fraction);
    if(!p){preview.hidden=true;return;}
    preview.hidden=false;preview.textContent=label(p,true);
    preview.style.left=(fraction*100)+'%';preview.style.transform='translateX(-'+fraction*100+'%)';
  };
  slider.onpointerleave=()=>{preview.hidden=true;};
  slider.oninput=()=>position(Number(slider.value));
  slider.onchange=()=>choose(Number(slider.value));
  type.onchange=draw;draw();
  return {box,position};
}
