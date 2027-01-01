import {el,link,button,compact,select,actions,surface,muted,num,search,query,get,dash} from './admin-ui.mjs';
import {formatStat} from './player-stats.mjs';
import {help} from './player-panels.mjs';
import {catalog,changeOrder,findPlayers,maxColumns,maxSorts,presets,readValue,readLimits,standings,unit} from './leaderboard-stats.mjs';
import {chooseColumns,chooseOrder,chooseLimits,comparePlayers} from './leaderboard-dialogs.mjs';

const unique=items=>[...new Set(items)];
const groups=Object.entries(presets).map(([k,[label]])=>[k,label]);
const inRange=(n,max)=>Number.isSafeInteger(n)&&n>=0&&n<=max?n:0;

export async function leaderboard(scope,signal){
  const {players}=await get('/api/session-data/game/leaderboard?'+query(scope),signal);
  if(signal.aborted)return;
  const {fields,subjects}=catalog(players),params=new URLSearchParams(location.search);
  const lookup=new Map(players.map(p=>[p.identity,p]));
  const playerId=id=>/^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(id)?id.toLowerCase():id;
  const focus=playerId(params.get('focus'));
  const self=lookup.get(playerId(document.body.dataset.self));
  const picked=unique(params.getAll('compare').map(playerId)).filter(id=>lookup.has(id)).slice(0,4);
  const mode=select('Leaderboard category',[...groups,['custom','Custom']],params.get('category'));
  const subject=select('Breakdown',[]);
  const minimum=select('Minimum missions',[['1','All players'],...[3,5,10,20,50,100].map(n=>[n,n+'+ missions'])],params.get('minimum'));
  const {input,wrap}=search('Find a player',params.get('find')?.slice(0,200));
  const size=select('Rows per page',[[25,'25 rows'],[50,'50 rows'],[100,'100 rows']],params.get('size')||'50');
  const choose=button('Columns',editColumns,'','columns');
  const sort=compact('Sort by multiple stats','sort',()=>chooseOrder(fields,columns,order,next=>{order=next;rank();}));
  const info=help('Leaderboard','Select a column to rank by it. Select it again to reverse. Shift-click adds a sort, or use Sort for up to three. Equal scores share rank. Searching preserves rank. Select up to four players to compare. K/D uses enemy kills and all match deaths from the same finished missions. A dash means a missing measurement or no deaths for a ratio.');
  const filter=compact('Filter by stat','filter',()=>chooseLimits(fields,columns,limits,next=>{limits=next;rank();}));
  const compare=button('Compare',()=>comparePlayers(fields,columns,picked.map(id=>lookup.get(id)),profileUrl),'','compare');
  const conditions=el('div','board-chips'),selection=el('div','board-chips'),summary=el('div','board-summary');
  const toolbar=el('div','toolbar',wrap,mode,subject,minimum,actions(choose,filter,sort,compare,info));
  const header=el('tr'),body=el('tbody'),table=el('table','standing-table',el('thead','',header),body);
  table.setAttribute('aria-label','Player leaderboard');
  const grid=el('div','standing-scroll',table);
  const status=muted('');status.setAttribute('role','status');
  const previous=compact('Previous page','earlier',()=>show(offset-Number(size.value)));
  const next=compact('Next page','later',()=>show(offset+Number(size.value)));
  const pager=el('div','pager',status,actions(size,previous,next));
  const panel=surface(toolbar,conditions,selection,summary,grid,pager);panel.classList.add('leaderboard');
  let offset=0,sorted=[],columns=[],order=[],highest=0;
  function setupCategory(value){
    const choices=subjects[mode.value];
    const name={weapons:'All weapons',ammunition:'All ammunition',roles:'All roles',locations:'All regions'}[mode.value];
    subject.hidden=!choices?.size;subject.replaceChildren();
    if(choices?.size){
      subject.add(new Option(name,''));
      for(const [key,item] of choices)subject.add(new Option(item.title,key));
      if(choices.has(value))subject.value=value;
      subject.setAttribute('aria-label',name);
    }
  }
  function defaults(){
    return subjects[mode.value]?.get(subject.value)?.keys??presets[mode.value]?.slice(1)??presets.overview.slice(1);
  }
  function defaultSort(){
    // An older period may have session bandages but no treatment counters.
    // Keep all columns and use a measured one until the reader picks a sort.
    if(mode.value==='custom'||mode.value==='locations')return columns[0];
    return columns.find(key=>players.some(p=>readValue(fields.get(key),p)!=null))??columns[0];
  }
  setupCategory(params.get('subject'));
  // Keep the original positions until limits are read. A weapon or role may
  // disappear from the selected period without moving its limits to a neighbour.
  const requested=mode.value==='custom'?params.getAll('field').slice(0,maxColumns):null;
  if(requested)columns=unique(requested).filter(k=>fields.has(k));
  if(!columns.length){
    if(mode.value==='custom')mode.value='overview';
    columns=defaults();
  }
  for(const rule of params.getAll('order')){
    const key=rule.slice(1);
    if(order.length>=maxSorts)break;
    if(['+','-'].includes(rule[0])&&columns.includes(key)&&!order.some(s=>s.key===key))
      order.push({key,asc:rule[0]==='+'});
  }
  if(!order.length)order=[{key:defaultSort(),asc:false}];

  const missingSubject=params.has('subject')&&params.get('subject')!==subject.value;
  let limits=missingSubject?new Map():readLimits(params,requested??columns);
  function save(){
    const url=new URL(location.href),p=url.searchParams;
    for(const k of ['focus','field','order','compare','minimum','size','find','offset','category','subject'])p.delete(k);
    for(let i=0;i<maxColumns;i++){p.delete('min'+i);p.delete('max'+i);}
    for(const [key,{min,max}] of limits){
      const i=columns.indexOf(key);
      if(min!=null)p.set('min'+i,min);
      if(max!=null)p.set('max'+i,max);
    }
    if(mode.value!=='overview')p.set('category',mode.value);
    if(!subject.hidden&&subject.value)p.set('subject',subject.value);
    if(mode.value==='custom')for(const k of columns)p.append('field',k);
    if(order.length>1||order[0].asc||order[0].key!==defaultSort())
      for(const s of order)p.append('order',(s.asc?'+':'-')+s.key);
    if(input.value.trim())p.set('find',input.value.trim());
    if(minimum.value!=='1')p.set('minimum',minimum.value);
    if(size.value!=='50')p.set('size',size.value);
    if(offset)p.set('offset',offset);
    for(const id of picked)p.append('compare',id);
    history.replaceState(null,'',url);
  }
  function profileUrl(p){
    const url=new URL(location.href);
    url.searchParams.set('identity',p.identity);
    return url.pathname+url.search;
  }
  function editColumns(){
    chooseColumns(fields,columns,(keys,first)=>{
      columns=keys;mode.value='custom';setupCategory();
      order=first?[{key:first,asc:false}]:order.filter(s=>keys.includes(s.key));
      if(!order.length)order=[{key:keys[0],asc:false}];
      rank();
    });
  }
  function changeCategory(){
    if(mode.value==='custom'){mode.value=lastCategory;editColumns();return;}
    setupCategory();changeSubject();
  }
  function changeSubject(){
    columns=defaults();order=[{key:defaultSort(),asc:false}];grid.scrollLeft=0;rank();
  }
  let lastCategory=mode.value;
  function rank(start=0,focusId=null){
    lastCategory=mode.value;
    for(const key of limits.keys())if(!columns.includes(key))limits.delete(key);
    conditions.hidden=!limits.size;
    filter.setAttribute('aria-pressed',String(!!limits.size));
    conditions.replaceChildren(...[...limits].map(([key,{min,max}])=>{
      const def=fields.get(key),suffix=unit(def).name;
      const range=min==null?'≤ '+max:max==null?'≥ '+min:min+'–'+max;
      const remove=button(def.label+' '+range+suffix,()=>{limits.delete(key);rank();filter.focus();},'small','close');
      remove.setAttribute('aria-label','Remove filter for '+def.label);
      return remove;
    }));
    sorted=standings(players,fields,order,Number(minimum.value),limits);
    highest=sorted.reduce((maximum,r)=>Math.max(maximum,r.values[0]??0),0);
    show(focusId?sorted.findIndex(r=>r.player.identity===focusId):start,focusId);
  }
  function headings(){
    const name=el('th','player-col','Player');
    name.scope='col';
    header.replaceChildren(el('th','place','Rank'),name);
    header.firstChild.scope='col';
    for(const key of columns){
      const def=fields.get(key),i=order.findIndex(s=>s.key===key);
      const label=subject.value&&def.short?def.short:def.label;
      const sortColumn=button(label,event=>{
        order=changeOrder(order,key,event.shiftKey);
        rank();
        header.cells[columns.indexOf(key)+2].querySelector('button').focus({preventScroll:true});
      },'order');
      const th=el('th','numeric',sortColumn);th.scope='col';
      sortColumn.title=def.label+(def.hint?' · '+def.hint:'');
      sortColumn.setAttribute('aria-label','Rank by '+def.label);
      if(i>=0){
        const direction=order[i].asc?'ascending':'descending';
        if(i===0)th.setAttribute('aria-sort',direction);
        th.dataset.direction=direction;
        if(order.length>1)sortColumn.append(el('small','',String(i+1)));
        sortColumn.setAttribute('aria-label',def.label+', sort '+(i+1)+', '+direction);
      }
      header.append(th);
    }
  }
  function toggle(p){
    const i=picked.indexOf(p.identity);
    if(i>=0)picked.splice(i,1);
    else if(picked.length<4)picked.push(p.identity);
    chips();save();
    for(const box of body.querySelectorAll('input')){
      box.checked=picked.includes(box.value);box.disabled=!box.checked&&picked.length>=4;
      box.closest('tr').classList.toggle('picked',box.checked);
    }
    for(const a of body.querySelectorAll('a'))a.href=profileUrl(lookup.get(a.closest('tr').querySelector('input').value));
  }
  function chips(){
    compare.disabled=picked.length<2;
    compare.title=picked.length<2?'Select two to four players':'Compare selected players';
    selection.hidden=!picked.length;
    selection.replaceChildren(...picked.map(id=>{
      const p=lookup.get(id);
      const remove=button(p.name,()=>{toggle(p);(selection.firstChild??input).focus();},'small','close');
      remove.setAttribute('aria-label','Remove '+p.name+' from comparison');
      return remove;
    }));
    if(picked.length)selection.append(muted(picked.length+' / 4'));
  }
  function show(start,focusId){
    const visible=findPlayers(sorted,input.value),limit=Number(size.value);
    offset=start>=0&&start<visible.length?Math.floor(start/limit)*limit:0;
    const page=visible.slice(offset,offset+limit);
    save();headings();chips();
    const nodes=[];
    for(const {player:p,rank:position} of page){
      const box=el('input');box.type='checkbox';box.value=p.identity;box.checked=picked.includes(p.identity);
      box.disabled=!box.checked&&picked.length>=4;box.setAttribute('aria-label','Compare '+p.name);
      box.onchange=()=>toggle(p);
      const name=link(p.name||p.identity,profileUrl(p),'strong');
      const label=el('div','board-name',box,name,p===self?el('small','self-label','You'):null);
      const index=el('td','place',position==null?dash:num(position));
      if(position!=null&&position<=3)index.classList.add('podium');
      const tr=el('tr','',index,el('td','player-col',label));
      if(p.identity===focusId)tr.dataset.focus='';
      tr.classList.toggle('self',p===self);tr.classList.toggle('picked',box.checked);
      for(const key of columns){
        const def=fields.get(key),n=readValue(def,p);
        const value=el('td','numeric',formatStat(def,n,p.coverage));
        if(key===order[0].key){
          value.classList.add('primary-stat');
          if(n>0&&highest>0)value.style.setProperty('--fraction',String(n/highest));
        }
        if(n==null)value.title='Not recorded or not applicable';
        if(['kd','playerKd','aiKd'].includes(key))value.title=p.ratios?.missions?
          num(p.ratios.missions)+' comparable missions'+(n==null?' · No deaths':''):'No comparable missions';
        tr.append(value);
      }
      nodes.push(tr);
    }
    if(!nodes.length){
      const message=el('td','empty',players.length?'No matching players.':'No missions in this period.');
      message.colSpan=columns.length+2;nodes.push(el('tr','',message));
    }
    body.replaceChildren(...nodes);
    grid.scrollTop=0;
    const end=offset+page.length;
    previous.disabled=offset===0;next.disabled=end>=visible.length;
    status.textContent=page.length?num(offset+1)+'–'+num(end)+' of '+num(visible.length):'0 players';
    const primary=fields.get(order[0].key),ranked=sorted.filter(r=>r.rank!=null).length;
    const details=el('div','board-order');
    order.forEach(({key,asc},i)=>{
      const item=button((order.length>1?(i+1)+'. ':'')+fields.get(key).label,()=>{
        order[i].asc=!asc;rank();summary.querySelectorAll('.board-order button')[i].focus({preventScroll:true});
      },'inline',asc?'up':'down');
      item.title='Reverse '+fields.get(key).label;item.setAttribute('aria-label',item.title);
      details.append(item);
    });
    const total=muted(num(ranked)+' ranked');
    total.title=primary.hint??'Players with a recorded value';
    summary.replaceChildren(details,total);
    if(self){
      const position=sorted.findIndex(r=>r.player===self);
      const result=position>=0?sorted[position].rank:null;
      const mine=button('Your rank '+(result==null?dash:'#'+num(result)),()=>{
        input.value='';show(position);
        body.querySelector('.self a')?.focus();
      },'small','medal');
      mine.disabled=position<0;
      if(position<0)mine.title='Outside the selected filters';
      summary.append(mine);
    }
  }
  mode.onchange=changeCategory;subject.onchange=changeSubject;minimum.onchange=()=>rank();
  size.onchange=()=>show(0);
  let timer;
  input.oninput=()=>{clearTimeout(timer);timer=setTimeout(()=>show(0),140);};
  input.onkeydown=e=>{if(e.key==='Enter'){clearTimeout(timer);show(0);}};
  signal.addEventListener('abort',()=>clearTimeout(timer),{once:true});
  rank(inRange(Number(params.get('offset')),players.length),focus);
  return panel;
}
