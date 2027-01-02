import {administrator,memberView,el,button,link,compact,select,actions,surface,num,muted,note,time,empty,query,table,root,admin,search,get,dash} from './admin-ui.mjs';

const launches={discord:'Discord post',vote:'Vote winner',quiet:'Quiet launch',pending:'Discord pending',failed:'Discord failed',unmatched:'Unverified launch'};
const endpoint=s=>root+'sessions/'+encodeURIComponent(s.server)+'/'+encodeURIComponent(s.session);
export const auditFilters=[
  ['','All sessions'],['counted','Counted'],['excluded','Excluded'],['weekend','Weekend exception'],
  ['solo','Fewer than 2 players'],['no-game','No gameplay'],['unverified','No confirmed post or vote'],
  ['quiet','Quiet launch'],['unmatched','Unverified launch'],['vote','Vote winner'],['discord','Discord post'],
  ['logs','Logs available'],['flagged','Flagged disconnects'],['crash','Crash log']
];

export function matchesAudit(s,key){
  return ({counted:s.counted,excluded:s.counted===false,weekend:s.weekendOverride,solo:s.peakPlayers<2,
    'no-game':s.reachedGame===false,unverified:!['discord','vote'].includes(s.launch),
    quiet:s.launch==='quiet',unmatched:s.launch==='unmatched',vote:s.launch==='vote',discord:s.launch==='discord',
    logs:!!s.logs?.available,flagged:s.logs?.flagged>0,crash:!!s.logs?.crash})[key];
}
const rationale=s=>['Peak '+num(s.peakPlayers)+(s.peakPlayers===1?' player':' players'),s.reachedGame?'Reached play':'No gameplay',
  launches[s.launch]||launches.unmatched,s.weekendOverride?'Historical weekend exception':null].filter(Boolean).join(' · ');

export function outcome(s){
  if(s.counted==null)return dash;
  const tag=note(s.weekendOverride?'Weekend':s.counted?'Counted':'Excluded',s.counted?'ok':'');
  tag.title=rationale(s);
  tag.setAttribute('aria-label',(s.counted?'Counted':'Excluded')+' · '+tag.title);
  return tag;
}

function bytes(value){
  return value>=1e6?num(value/1e6,1)+' MB':num(Math.max(1,Math.round(value/1000)))+' KB';
}
export function zip(s,small=false){
  if(!administrator()||!s.logs?.available)return null;
  const label='Download full server logs · '+num(s.logs.files)+' files · '+bytes(s.logs.bytes)+
    (s.logs.missions>1?' · '+num(s.logs.missions)+' missions':'');
  const a=link(small?'':'Logs · '+bytes(s.logs.bytes),endpoint(s)+'/logs.zip',small?'admin-button log-action':'admin-button','download');
  a.title=label;a.setAttribute('aria-label',label);a.download='';
  return a;
}
export function logActions(s){
  const panel=value=>admin('session',{server:s.server,session:s.session,panel:value});
  const alerts=!memberView()&&s.logs?.flagged;
  let consoleLink;
  if(administrator()&&s.logs?.available){
    consoleLink=link('',panel('console'),'admin-button log-action','console');
    consoleLink.title='View console';consoleLink.setAttribute('aria-label',consoleLink.title);
  }
  return actions(s.logs?.crash?note('Crash log','bad'):null,
    alerts?link(num(alerts)+' flagged',panel('disconnects'),'hot'):null,consoleLink,zip(s,true));
}

export function reporting(s){
  if(s.counted==null)return null;
  const strip=el('div','reporting',outcome(s),muted(rationale(s)));
  if(s.logs?.crash)strip.append(note('Crash log','bad'));
  return strip;
}

// The full archive can span years. Keep each query to one page and leave
// performance and roster resolution to the 40 runs actually being displayed.
export async function allDates(params,work,signal,navigate,columns){
  const offset=Math.max(0,Number(params.get('offset'))||0);
  const {input,wrap}=search('Search session or ID',params.get('q')||'');
  input.maxLength=120;
  const filter=select('Filter sessions',auditFilters,params.get('filter'));
  const path=at=>({q:input.value.trim(),filter:filter.value,offset:at||null});
  const url=at=>admin('sessions',{days:'all',...path(at)});
  const result=await get(root+'sessions?'+query(path(offset)),signal);
  if(signal.aborted)return;
  const submit=compact('Search all dates','search',()=>{});submit.type='submit';
  const toolbar=el('form','toolbar',wrap,filter,submit,muted('All dates'));
  toolbar.onsubmit=e=>{e.preventDefault();navigate(url(0));};
  filter.onchange=()=>navigate(url(0));
  const page=table('Sessions',columns.map(c=>({label:c.label,cls:c.cls,cell:c.cell})),result.sessions);
  const nav=actions(offset?link('Previous',url(Math.max(0,offset-40)),'admin-button'):null,
    result.next!=null?link('Next',url(result.next),'admin-button'):null);
  work.replaceChildren(el('div','section-title',el('h2','','Sessions')),surface(toolbar,page,
    el('div','pager',muted(result.sessions.length?num(offset+1)+'–'+num(offset+result.sessions.length):''),nav)));
}

function pages(prev,next,load){
  return el('div','pager',actions(prev!=null?button('Previous',()=>load(prev)):null,next!=null?button('Next',()=>load(next)):null));
}
function lazy(label,content,start){
  const details=el('details','surface roster engine-panel',el('summary','',label),content);
  let started=false;
  details.ontoggle=()=>{if(details.open&&!started){started=true;start();}};
  return details;
}

function consolePanel(s,signal){
  const {input,wrap}=search('Search console');input.maxLength=120;
  const mode=select('Console filter',[['focused','Focused'],['issues','Warnings & errors'],['all','All lines']],'focused');
  const scope=select('Console scope',[['','This mission'],['launch','Full launch']]);
  const output=el('div','engine-output'),content=el('div','engine-log');
  const searchButton=compact('Search log','search',()=>restart());
  const toolbar=el('form','toolbar',wrap,mode,s.logs.missions>1?scope:null,searchButton);
  content.append(toolbar,output);
  let version=0,history=[],pending,highlight;
  const details=lazy('Console',content,()=>{if(!version)restart();});
  async function show(after){
    const current=++version;
    pending?.abort();pending=new AbortController();
    const currentRequest=pending,stop=()=>currentRequest.abort();
    signal.addEventListener('abort',stop,{once:true});
    output.replaceChildren(muted('Loading…'));
    try{
      const page=await get(endpoint(s)+'/console?'+query({filter:mode.value,q:input.value.trim(),after,launch:scope.value==='launch'||null}),pending.signal);
      if(signal.aborted||current!==version)return;
      const lines=el('div','engine-lines');
      lines.tabIndex=0;lines.setAttribute('aria-label','Console lines');
      for(const row of page.rows)lines.append(el('div','engine-line '+row.level+(row.line===highlight?' selected':''),
        el('span','',String(row.line)),el('code','',row.text)));
      const nav=actions(history.length?button('Previous',()=>show(history.pop())):null,
        page.next!=null?button('Next',()=>{history.push(after);show(page.next);}):null);
      const range=page.rows.length?'Lines '+num(page.rows[0].line)+'–'+num(page.rows.at(-1).line):'';
      output.replaceChildren(page.rows.length?lines:empty('No matching lines.'),el('div','pager',muted(range),nav));
    }catch(e){
      if(!signal.aborted&&current===version)output.replaceChildren(empty(e.message),button('Try again',()=>show(after)));
    }finally{signal.removeEventListener('abort',stop);}
  }
  function restart(){history=[];highlight=null;show(0);}
  toolbar.onsubmit=e=>{e.preventDefault();restart();};
  input.onsearch=()=>{if(!input.value)restart();};
  mode.onchange=scope.onchange=restart;
  return {details,jump(line){
    history=[];highlight=line;mode.value='all';scope.value='';input.value='';details.open=true;
    show(Math.max(0,line-4));details.scrollIntoView?.({block:'nearest'});
  }};
}

function disconnectPanel(s,signal,consoleView){
  const list=el('div'),filter=select('Disconnects',[['','All disconnects'],['flagged','Flagged only']],s.logs.flagged?'flagged':'');
  const summary=num(s.logs.disconnects)+' disconnects'+(s.logs.flagged?' · '+num(s.logs.flagged)+' flagged':'');
  const details=lazy(summary,el('div','engine-log',el('div','toolbar',filter),list),()=>load(0));
  let version=0;
  async function load(offset){
    const current=++version;
    list.replaceChildren(muted('Loading…'));
    try{
      const page=await get(endpoint(s)+'/disconnects?'+query({offset,flagged:filter.value==='flagged'}),signal);
      if(signal.aborted||current!==version)return;
      const columns=[
        {label:'Time · UTC',cell:r=>new Date(r.at).toISOString().slice(11,23)},
        {label:'Player',cell:r=>r.player||dash},
        {label:'Reason',cell:r=>note(r.reason,r.flagged?'bad':'')},
        {label:'Group / code',cell:r=>r.group==null?dash:r.group+' / '+r.code}
      ];
      if(consoleView)columns.push({label:'Console',cell:r=>button('Line '+num(r.line),()=>consoleView.jump(r.line),'inline')});
      list.replaceChildren(table('Disconnects',columns,page.rows,{pageSize:50,noRows:'No disconnects in this view.'}),
        pages(offset?offset-50:null,page.next,load));
    }catch(e){
      if(!signal.aborted&&current===version)list.replaceChildren(empty(e.message),button('Try again',()=>load(offset)));
    }
  }
  filter.onchange=()=>load(0);
  return details;
}

export function addLogs(work,s,params,signal){
  const logs=s.logs;
  if(!logs)return;
  const panel=params.get('panel');
  const box=el('div','server-logs');
  const consoleView=administrator()&&logs.available?consolePanel(s,signal):null;
  const scope=logs.missions>1?num(logs.missions)+' missions · ':'';
  const info=[scope+num(logs.files)+' files',num(logs.warnings)+' warnings',num(logs.errors)+' errors',
    (logs.available?'Expires ':'Expired ')+time(logs.expires)].join(' · ');
  const heading=el('div','section-title',el('h3','','Server logs'),muted(info));
  const download=zip(s);
  if(download)heading.append(download);
  box.append(heading);
  const departures=logs.disconnects>0?disconnectPanel(s,signal,consoleView):null;
  if(departures)box.append(departures);
  if(consoleView)box.append(consoleView.details);
  work.append(box);
  const target=panel==='disconnects'?departures:panel==='console'?consoleView?.details:null;
  if(target){target.open=true;target.scrollIntoView?.({block:'start'});}
}
