import {historyDay} from './mission-history.mjs?v=2';

const $=id=>document.getElementById('archive'+id);
const params=new URLSearchParams(location.search);
const states={linked:'Linked',disabled:'Disabled',removed:'Removed',merged:'Merged',archive:'Arma 3'};
const limit=40;
let missions=[],page=1,request=0;
const total=(n,word)=>n.toLocaleString()+' '+word+(n===1?'':'s');
const element=(tag,text)=>{const el=document.createElement(tag);if(text)el.textContent=text;return el;};
function latest(m){
  return [m.priorLastDay,m.history[0]?.date].filter(Boolean).sort().at(-1) || '';
}
function detail(m){
  const root=element('div');root.className='archive-body';
  const a=m.metadata;
  if(m.catalogId){
    const link=element('a','View current mission →');
    link.href='/missions?id='+encodeURIComponent(m.catalogId);
    root.append(link);
  }
  if(a.mergedInto){
    const link=element('a','View surviving mission →');
    link.href='/missions/archive?mission='+encodeURIComponent(a.mergedInto);
    root.append(link);
  }
  const labels=[a.era,a.timeOfDay,a.missionGroup,...(a.tags || []),...(a.factions || []).map(f=>f.name)].filter(Boolean);
  if(labels.length)root.append(element('p',[...new Set(labels)].join(' · ')));
  const ids=[m.scenarioGuid?'Scenario '+m.scenarioGuid:null,($('Game').value==='arma3'?'PBO ':'World ')+m.sourceId];
  if(a.uploadedAt)ids.push('Uploaded '+historyDay(a.uploadedAt.slice(0,10)));
  root.append(element('p',ids.filter(Boolean).join(' · ')));
  if(m.priorPlays){
    const prior=element('p',total(m.priorPlays,'earlier play')+' · Last known day '+historyDay(m.priorLastDay)+'. Only the total and last day are known.');
    prior.className='archive-prior';root.append(prior);
  }
  if(a.priorAnnotation)root.append(element('p','The prior total also carried an outcome of '+a.priorAnnotation.outcome+'. Its session date is uncertain.'));
  if(m.chartSamples)root.append(element('p',total(m.chartSamples,'server sample')+' matched this title. Samples do not count as plays.'));
  if(m.history.length){
    const list=element('ol');
    for(const h of m.history){
      const row=element('li'),t=element('time',historyDay(h.date.slice(0,10))+' · '+h.date.slice(11,16));
      t.dateTime=h.date;
      const outcome=element('span',h.outcome || 'Recorded play');
      if(h.checkTiming)outcome.append(element('small','Original timing needs review'));
      else if(h.start && h.end && Date.parse(h.end)>Date.parse(h.start)){
        outcome.append(element('small',Math.round((Date.parse(h.end)-Date.parse(h.start))/60000)+' min'));
      }
      row.append(t,outcome);list.append(row);
    }
    root.append(list);
  }else if(!m.priorPlays && m.state!=='merged')root.append(element('p','No plays recorded on the old website.'));
  return root;
}
function item(m,expand){
  const box=element('details'),summary=element('summary'),a=m.metadata,title=element('strong',m.name);
  const sizes=a.size?.max>0?(a.size.min>0?a.size.min+'–':'Up to ')+a.size.max+' players':'';
  title.append(element('small',[a.type,a.terrainName || a.terrain,sizes].filter(Boolean).join(' · ')));
  const last=latest(m);
  summary.append(title,element('span',m.state==='linked' && !m.catalogId?'Archived':states[m.state]),element('span',total(m.plays,'play')),element('time',last?historyDay(last.slice(0,10)):'—'));
  box.append(summary,detail(m));box.open=expand;return box;
}
function show(reset=true){
  const term=$('Search').value.trim().toLowerCase(),filter=$('State').value,sort=$('Order').value;
  const found=missions.filter(m=>{
    if(filter==='retired' && !['disabled','removed'].includes(m.state) && !(m.state==='linked' && !m.catalogId))return false;
    if(filter==='linked' && !m.catalogId)return false;
    if(filter==='merged' && m.state!=='merged')return false;
    const a=m.metadata;
    return !term || [m.name,m.sourceId,m.scenarioGuid,a.slug,a.terrainName,a.terrain,a.type,...(a.tags || [])].join(' ').toLowerCase().includes(term);
  });
  if(sort==='plays')found.sort((a,b)=>b.plays-a.plays);
  if(sort==='date')found.sort((a,b)=>latest(b).localeCompare(latest(a)));
  const pages=Math.max(1,Math.ceil(found.length/limit));
  page=reset?1:Math.max(1,Math.min(page,pages));
  $('List').replaceChildren(...found.slice((page-1)*limit,page*limit).map(m=>item(m,found.length===1)));
  $('Count').textContent=found.length?total(found.length,'mission')+' · '+total(found.reduce((n,m)=>n+m.plays,0),'play'):'No matching missions.';
  $('Page').textContent='Page '+page+' of '+pages;
  $('Prev').disabled=page===1;$('Next').disabled=page===pages;
  document.querySelector('.archive-pages').hidden=pages===1;
}
async function load(){
  const game=$('Game').value,version=++request;
  $('StateField').hidden=game==='arma3';$('Retry').hidden=true;
  $('Count').textContent='Loading history…';$('List').replaceChildren();
  missions=[];document.querySelector('.archive-pages').hidden=true;
  try{
    const response=await fetch('/api/catalog/archive?game='+game);
    if(!response.ok)throw Error();
    const data=await response.json();
    if(version!==request)return;
    missions=data.missions;show();
  }catch{
    if(version!==request)return;
    $('Count').textContent='Could not load the mission archive.';$('Retry').hidden=false;
  }
}
function clear(){
  $('Search').value='';$('State').value='';$('Order').value='name';
  history.replaceState(null,'','/missions/archive?game='+$('Game').value);
}
$('Game').value=params.get('game')==='arma3'?'arma3':'reforger';
$('Search').value=params.get('mission') || '';
if(params.get('state')==='retired' && $('Game').value==='reforger')$('State').value='retired';
$('Filters').onsubmit=event=>event.preventDefault();
$('Search').oninput=()=>show();
$('Order').onchange=$('State').onchange=()=>show();
$('Game').onchange=()=>{clear();void load();};
$('Clear').onclick=()=>{clear();show();};
$('Retry').onclick=load;
for(const [id,step] of [['Prev',-1],['Next',1]])$(id).onclick=()=>{
  page+=step;show(false);$('List').querySelector('summary')?.focus();
};
void load();
