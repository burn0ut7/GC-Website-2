export const memberView=()=>document.querySelector('main.admin')?.dataset.access==='member';
export const administrator=()=>document.querySelector('main.admin')?.dataset.access==='admin';
export const canWrite=()=>['write','admin'].includes(document.querySelector('main.admin')?.dataset.access);
export const root='/api/admin/workspace/';
export const $=id=>document.getElementById(id);
export const dash='—';
export function el(tag,cls='',...children){
  const node=document.createElement(tag);
  if(cls)node.className=cls;
  for(const child of children.flat())if(child!=null)node.append(child);
  return node;
}
const paths={
  trash:'M4 6h16M9 6V3h6v3m-9 0 1 15h10l1-15M10 10v7m4-7v7',
  filter:'M3 4h18l-7 8v7l-4 2v-9z',
  columns:'M3 4h18v16H3zM9 4v16m6-16v16',
  sort:'M4 6h10M4 12h7M4 18h4M18 4v16m-4-4 4 4 4-4',
  compare:'M10 5H3v14h7M14 5h7v14h-7M12 2v20',
  up:'M12 20V4M5 11l7-7 7 7',down:'M12 4v16M5 13l7 7 7-7',
  weapon:'M2 18l4-5 4 1 8-8 2 2-8 8 1 4-2 1-2-4-5 3zM19 7l3-3M11 11l-2-2 4-4 2 2m0 6 3 3-2 2-3-3',
  medal:'M8 13 3 3h6l3 6 3-6h6l-5 10M17 16a5 5 0 1 1-10 0 5 5 0 1 1 10 0ZM12 14v4m-2-2h4',
  medical:'M8 6V4h8v2M3 7h18v13H3zM9 13h6m-3-3v6',
  vehicle:'M3 12l2-6h14l2 6v6H3zM3 12h18M6 15h2m8 0h2M5 18v2m14-2v2',
  clock:'M21 12a9 9 0 1 1-18 0 9 9 0 1 1 18 0ZM12 6v6l4 2',
  help:'M21 12a9 9 0 1 1-18 0 9 9 0 1 1 18 0ZM9.5 9a2.5 2.5 0 1 1 3.8 2.1Q12 12 12 13.5M12 17h.01',
  shield:'M12 2 3 6v6q0 6 9 10 9-4 9-10V6zM8 11l4 3 4-3M8 8l4 3 4-3',
  range:'M2 6v12h20V6zM6 6v5m4-5v3m4-3v5m4-5v3',
  chat:'M3 4h18v13H9l-6 4zM7 9h10M7 13h5',
  bars:'M4 20V9h3v11zM11 20V4h3v16zM18 20v-7h3v7z',
  calendar:'M4 5h16v16H4zM4 10h16M8 3v4m8-4v4M8 14h1m3 0h1m3 0h1M8 17h1m3 0h1',
  desktop:'M3 4h18v13H3zM12 17v4m-5 0h10',
  gamepad:'M8 6h8q4 0 5 5l1 6q0 4-3 2l-3-3H8l-3 3q-3 2-3-2l1-6q1-5 5-5ZM6 11h4m-2-2v4m7-1h.1m2-2h.1',
  overview:'M3 3h7v7H3zM14 3h7v7h-7zM3 14h7v7H3zM14 14h7v7h-7z',
  sessions:'M2 12h4l3-8 5 16 4-8h4',
  console:'M3 4h18v16H3zM7 9l3 3-3 3m6 0h4',
  missions:'M21 12a9 9 0 1 1-18 0 9 9 0 1 1 18 0M12 2v6m0 8v6M2 12h6m8 0h6M12 12h.01',
  players:'M8 12a4 4 0 1 0 0-8 4 4 0 1 0 0 8ZM1.5 20v-1a6 5 0 0 1 6-5h1a6 5 0 0 1 6 5v1M16 4a4 4 0 0 1 0 8m1 2a6 5 0 0 1 5 5v1',
  accounts:'M3 4h18v16H3zM14 10h4m-4 4h3m-7-4a2 2 0 1 1-4 0 2 2 0 1 1 4 0M5 16a3 3 0 0 1 6 0',
  media:'M3 4h18v16H3zM3 17l5-5 4 4 4-5 5 6M11 9a1 1 0 1 1-2 0 1 1 0 1 1 2 0',
  activity:'M3 4v5h5M3 9a9 9 0 1 1 0 6M12 7v5l3 2',
  tools:'M20 5a6 6 0 0 1-7 8l-7 7a2.1 2.1 0 1 1-3-3l7-7a6 6 0 0 1 8-7l-4 4 3 2z',
  database:'M3 6a9 3 0 1 0 18 0 9 3 0 1 0-18 0m0 0v12a9 3 0 0 0 18 0V6M3 12a9 3 0 0 0 18 0',
  data:'M3 4h18v6H3zM3 14h18v6H3zM7 7h.1M7 17h.1',
  package:'M12 2 3 7v10l9 5 9-5V7L12 2ZM3 7l9 5 9-5m-9 5v10M8 5l9 5',
  map:'M2 5l7-2 6 3 7-2v15l-7 2-6-3-7 2ZM9 3v15m6-12v15',
  archive:'M2 4h20v5H2zM4 9v11h16V9m-11 4h6',
  refresh:'M20 6v5h-5m5 0a8 8 0 1 0-2 7',
  download:'M12 3v12m-5-5 5 5 5-5M4 16v4h16v-4',
  book:'M12 6Q8 3 2 4v15q6-1 10 2 4-3 10-2V4q-6-1-10 2v15',
  play:'M7 4v16l13-8z',next:'M4 12h16m-7-7 7 7-7 7',
  earlier:'M15 5l-7 7 7 7',later:'M9 5l7 7-7 7',
  minus:'M5 12h14',plus:'M5 12h14M12 5v14',
  expand:'M9 4H4v5m11-5h5v5M4 15v5h5m11-5v5h-5',
  focusPeak:'M9 3H4v5m11-5h5v5M4 16v5h5m11-5v5h-5M7 15l5-7 5 7',
  curve:'M2 17c5 0 4-10 9-10s6 8 11-4',steps:'M2 18h5V9h5v5h5V5h5',
  edit:'M4 16 16 4l4 4L8 20H4zM13 7l4 4',
  close:'m6 6 12 12M6 18 18 6',search:'M16 10a6 6 0 1 1-12 0 6 6 0 1 1 12 0m-2 4 6 6',
  external:'M14 3h7v7m0-7L10 14M10 5H4v15h15v-6',
  warning:'M12 3 2 20h20ZM12 9v5m0 3h.01',more:'M5 12h.1m7 0h.1m7 0h.1'
};
export function svg(tag,attrs={}){
  const node=document.createElementNS('http://www.w3.org/2000/svg',tag);
  for(const [key,val] of Object.entries(attrs))node.setAttribute(key,val);
  return node;
}
export function icon(name){
  const node=svg('svg',{class:'icon',viewBox:'0 0 24 24','aria-hidden':true});
  node.append(svg('path',{d:paths[name]||paths.next}));return node;
}
export function link(text,href,cls='',symbol){
  const a=el('a',cls,symbol?icon(symbol):null,text);a.href=href;return a;
}
export function button(text,click,cls='',symbol){
  const b=el('button',cls,symbol?icon(symbol):null,text);b.type='button';b.onclick=click;return b;
}
export function compact(label,symbol,click){
  const b=button('',click,'compact',symbol);b.title=label;b.setAttribute('aria-label',label);return b;
}
export function field(title,control){
  control.setAttribute('aria-label',title);
  return el('label','field-label',title,control);
}
export function select(title,options,current){
  const input=el('select');input.setAttribute('aria-label',title);
  for(const [key,label] of options)input.add(new Option(label,key));
  if(current!=null && options.some(([value])=>String(value)===String(current)))input.value=current;
  return input;
}
export const actions=(...links)=>el('div','actions',...links);
export const title=(text,...links)=>el('div','section-title',el('h2','',text),...links);
export const surface=(...children)=>el('section','surface',...children);
export const muted=text=>el('span','muted',text);
export const empty=text=>el('p','empty',text);
export const note=(text,style='')=>el('span','tag '+style,text);
export const stack=(main,sub)=>el('div','stack',main,sub?el('small','',sub):null);
export const num=(n,digits=0)=>n==null||!Number.isFinite(+n)?dash:(+n).toLocaleString(undefined,{maximumFractionDigits:digits});
export const seconds=n=>n==null?dash:Math.round(n/60)+' min';
export const hours=n=>n==null?dash:num(n/3600,1)+' h';
export function time(value,short=false){
  if(value==null)return dash;
  const d=new Date(typeof value==='number'?value*1000:value);
  return Number.isFinite(+d)?d.toLocaleString(undefined,{...short?{}:{month:'short',day:'numeric'},hour:'2-digit',minute:'2-digit',hour12:false}):dash;
}
export function facts(rows){
  const dl=el('dl','facts');
  for(const [label,value] of rows)dl.append(el('dt','',label),el('dd','',value??dash));
  return dl;
}
export function query(data){
  const params=new URLSearchParams();
  for(const [key,value] of Object.entries(data))if(value!=null && value!=='')params.set(key,value);
  return params.toString();
}
export function admin(view,params={}){
  const days=$('days')?.value;
  const path=query({view:view==='overview'?null:view,days:days!=='7'&&(days!=='all'||view==='sessions')?days:null,...params});
  return '/admin'+(path?'?'+path:'');
}
export const runUrl=(s,at)=>admin('session',{server:s.server,session:s.session,at});
export const recordUrl=s=>'/sessions/'+encodeURIComponent(s.server)+'/'+encodeURIComponent(s.session);
export const missionUrl=id=>'/missions?'+query({id});
export const playerUrl=id=>'/players?'+query({identity:id});
export const accountUrl=id=>admin('accounts',{id});
export const playbackUrl=s=>'/playback?'+query({server:s.server,recording:s.recording});
export const issue=s=>!!s.logs?.crash||s.logs?.flagged>0||s.frame>=100||s.low>0||['crashed','interrupted','incomplete'].includes(s.status);
export function metrics(items){
  const strip=el('div','metrics');
  for(const [label,value,href,hot] of items){
    const node=el(href?'a':'div',hot?'hot':'',el('span','',label),el('strong','',value));
    if(href)node.href=href;
    strip.append(node);
  }
  return strip;
}
export async function get(path,signal){
  const res=await fetch(path,{cache:'no-store',signal});
  if(res.status===401)throw Error('Session expired. Sign in again.');
  if(res.status===403)throw Error('Access denied.');
  if(res.status===404)throw Error('Record unavailable.');
  if(res.status===429)throw Error('Too many requests. Try again shortly.');
  if(!res.ok)throw Error('Data unavailable ('+res.status+').');
  return res.json();
}
export async function write(path,body,method='POST'){
  const {token}=await get('/api/auth/csrf');
  const res=await fetch(path,{method,headers:{'X-CSRF-TOKEN':token,'Content-Type':'application/json'},body:JSON.stringify(body)});
  if(res.ok)return;
  if([409,404].includes(res.status))throw Error('This record changed. Refresh before trying again.');
  if(res.status===401||res.status===403)throw Error('Your current account cannot make this change.');
  throw Error('Change declined ('+res.status+').');
}

// Retain header focus during local sorting. Values are DOM nodes or plain text,
// never HTML from an account name, log message, or mission.
export function table(label,columns,rows,{sort,ascending=false,pageSize=40,noRows='No results.'}={}){
  const wrap=el('div','grid-wrap'),scroll=el('div','grid-scroll'),grid=el('table'),body=el('tbody');
  const headings=el('tr'),info=el('div','pager');
  grid.setAttribute('aria-label',label);grid.append(el('thead','',headings),body);
  scroll.append(grid);wrap.append(scroll,info);
  const sortable=columns.filter(c=>c.key);
  const mobile=select('Sort '+label,[['','Sort by'],...sortable.flatMap(c=>[
    [c.key+':desc',c.label+' ↓'],[c.key+':asc',c.label+' ↑']
  ])]);
  mobile.className='mobile-sort';
  mobile.onchange=()=>{
    const [key,direction]=mobile.value.split(':');
    sort=key;ascending=direction==='asc';start=0;render();
  };
  if(sortable.length)wrap.prepend(mobile);
  let start=0;
  const collator=new Intl.Collator(undefined,{numeric:true,sensitivity:'base'});
  function render(){
    const key=sort?columns.find(c=>c.key===sort):null;
    mobile.value=key?key.key+(ascending?':asc':':desc'):'';
    const value=(row,c)=>c.value?c.value(row):row[c.key];
    const data=key?[...rows].sort((a,b)=>{
      const x=value(a,key),y=value(b,key);
      if(x==null||y==null)return (x==null)-(y==null);
      return (ascending?1:-1)*(typeof x==='number' && typeof y==='number'?x-y:collator.compare(x,y));
    }):rows;
    [...headings.cells].forEach((th,i)=>{
      if(columns[i]===key)th.setAttribute('aria-sort',ascending?'ascending':'descending');
      else th.removeAttribute('aria-sort');
    });
    body.replaceChildren();info.replaceChildren();
    for(const row of data.slice(start,start+pageSize)){
      const tr=el('tr');
      for(const c of columns){
        const cell=el('td',c.cls||'',(c.cell?c.cell(row):value(row,c))??dash);
        if(c.label)cell.dataset.label=c.label;
        tr.append(cell);
      }
      body.append(tr);
    }
    if(!rows.length){
      const td=el('td','empty',noRows);td.colSpan=columns.length;body.append(el('tr','',td));
    }
    if(rows.length>pageSize){
      const prev=button('Previous',()=>{start-=pageSize;render();});
      const next=button('Next',()=>{start+=pageSize;render();});
      prev.disabled=start===0;next.disabled=start+pageSize>=rows.length;
      info.append(muted((start+1)+'–'+Math.min(start+pageSize,rows.length)+' of '+num(rows.length)),actions(prev,next));
    }
  }
  for(const c of columns){
    const th=el('th',c.cls||'');th.scope='col';
    if(!c.key)th.textContent=c.label;
    else th.append(button(c.label,()=>{
      ascending=c.key===sort?!ascending:!!c.asc;sort=c.key;start=0;render();
    },'order'));
    headings.append(th);
  }
  render();return wrap;
}
export function search(placeholder,value=''){
  const input=el('input');input.type='search';input.maxLength=200;input.placeholder=placeholder;
  input.value=value;input.setAttribute('aria-label',placeholder);
  const wrap=el('label','search-input',icon('search'),input);
  return {input,wrap};
}
export function updateAddress(fields){
  const p=new URLSearchParams(location.search);
  for(const [key,value] of Object.entries(fields)){
    if(value===''||value==null)p.delete(key);else p.set(key,value);
  }
  history.replaceState(null,'',location.pathname+(p.size?'?'+p:''));
}
