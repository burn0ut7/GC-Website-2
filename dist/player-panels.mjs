import {el,svg,icon,link,button,compact,select,actions,title,surface,muted,empty,note,stack,num,dash,metrics,table,search,recordUrl} from './admin-ui.mjs';
import {duration,metres,distance,resource,mission,date,aid,sum,statGroups,headings} from './player-stats.mjs';
import {factionName} from './faction-name.mjs';
import {slotLabel} from './mission-presentation.mjs';

export function inspect(label,...children){
  const dialog=document.getElementById('inspector'),close=compact('Close','close',()=>dialog.close());
  const heading=title(label,close);
  heading.firstChild.id='detail-title';
  dialog.replaceChildren(heading,...children);
  dialog.showModal();
  close.focus();
}
export const help=(label,description)=>compact('About '+label,'help',()=>inspect(label,el('p','',description)));
export function iconLink(label,symbol,href){
  const a=link('',href,'admin-button compact',symbol);
  a.title=label;a.setAttribute('aria-label',label);
  return a;
}
export function factList(rows){
  const list=el('dl','stat-list');
  for(const [key,value,id] of rows){
    const item=el('div','',el('dt','',key),el('dd','',value??dash));
    if(id){item.id=id;item.tabIndex=-1;}
    if(value===dash){item.lastChild.title='Not recorded';item.lastChild.className='unmeasured';}
    list.append(item);
  }
  return list;
}
function sectionHeading(label,description){
  return title(label,description?help(label,description):null);
}
const statId=(title,label)=>('stat-'+title+'-'+label).toLowerCase().replace(/[^a-z0-9]+/g,'-');
function groups(items,open){
  return el('div','stat-grid',items.map(({title:label,rows,hint})=>surface(sectionHeading(label,hint),
    factList(rows.map(row=>[row.label,row.match?open(row.match,row.value):row.value,statId(label,row.label)])))));
}

function breakdown(label,rows,format){
  const valid=rows.filter(([,v])=>v!=null&&v>0);
  const max=Math.max(1,...valid.map(([,v])=>v));
  if(!valid.length)return null;
  const list=el('div','ranked');
  for(const [key,val] of valid){
    const bar=el('i');
    bar.style.width=val/max*100+'%';
    list.append(el('div','rank',el('div','spread',el('span','',key),el('strong','',format(val))),el('div','rail',bar)));
  }
  return surface(title(label),list);
}
function personalBests(p,open){
  const b=p.bests;
  const longest=(a,b)=>!b||a?.value>=b.value?a:b;
  const player=b.longestPlayerKillMetres,ai=b.longestAIKillMetres;
  const kill=longest(player,ai),shot=longest(b.longestPlayerShotMetres,b.longestAIShotMetres);
  const items=[
    ['Longest kill',kill,kill===player?'Player':'AI','range'],
    ['Longest shot',shot,[shot===b.longestPlayerShotMetres?'Player':'AI',shot?.weapon?resource(shot.weapon):null].filter(Boolean).join(' · '),'missions'],
    ['Longest kill streak',b.longestKillStreak,'One life','medal']
  ];
  const rows=items.map(([label,best,kind,symbol])=>{
    if(!best){
      const measured=symbol==='medal'&&p.service.longestKillStreak===0;
      return el('div','record-link unavailable',el('div','best-row',icon(symbol),
        stack(label,symbol==='range'?'At impact':symbol==='medal'?'One life':'From launch'),el('strong','',measured?'0':dash)));
    }
    const a=open(best.match,el('div','best-row',icon(symbol),stack(label,kind+(best.fromLog?' · Event log':'')),
      el('strong','',symbol==='medal'?num(best.value):metres(best.value)),icon('later')));
    a.title=mission(best.match.name)+' · '+date(best.match.startedAt);
    return a;
  });
  return surface(sectionHeading('Personal bests','Longest kill measures separation at impact, including explosives. Longest shot measures a confirmed lethal round from launch to impact. Select a record to see the mission.'),...rows);
}

function trend(p,open){
  const matches=p.recent.slice().reverse();
  const options=[
    ['seconds','Play time',duration],['players','Player kills'],['ai','AI kills'],['assists','Assists'],
    ['longest','Longest kill',metres],['deaths','Deaths'],['treatments','Friendly aid'],
    ['confirmedRevives','Confirmed revives'],['kills','Session kills'],['sessionDeaths','Session deaths']
  ];
  const mode=select('Chart statistic',options.map(([key,label])=>[key,label]),'seconds');
  const box=el('div','trend'),caption=el('div','trend-caption');
  const part=surface(title('Recent missions',mode),box,caption);
  function draw(){
    const key=mode.value;
    const fmt=options.find(([name])=>name===key)[2]||num;
    const values=matches.map(row=>key==='kills'?
      (row.kills==null&&row.aiKills==null?null:(row.kills??0)+(row.aiKills??0)):row[key]);
    const max=Math.max(1,...values.filter(v=>v!=null));
    box.replaceChildren();
    let selected;
    matches.forEach(({match},index)=>{
      const value=values[index],bar=el('i','column'),item=open(match,el('span','bar-space',bar));
      item.className='sample';item.dataset.index=index;
      bar.style.height=Math.max(1,100*(value??0)/max)+'%';
      if(value==null)bar.classList.add('unknown');
      if(value===0)bar.classList.add('zero');
      const label=mission(match.name)+' · '+date(match.startedAt)+' · '+fmt(value);
      item.title=label;item.setAttribute('aria-label',label);
      const tick=el('span','tick',new Date(match.startedAt*1000).toLocaleDateString(undefined,{month:'numeric',day:'numeric'}));
      item.append(tick);
      function show(){
        selected?.classList.remove('selected');item.classList.add('selected');selected=item;
        caption.replaceChildren(el('span','',mission(match.name)),el('strong','',fmt(value)));
      }
      item.onfocus=show;item.onmouseenter=show;
      box.append(item);
      if(index===matches.length-1)show();
    });
    box.onmouseleave=()=>{if(!box.contains(document.activeElement))box.lastChild?.onmouseenter();};
    if(['kills','sessionDeaths'].includes(key))caption.dataset.scope='Session totals';
    else if(['players','ai','assists','longest'].includes(key))caption.dataset.scope='Enemy only';
    else delete caption.dataset.scope;
  }
  mode.onchange=draw;draw();
  return part;
}

function recent(p,open){
  const heading=title('Mission history',link('View all','#sessions','text-link','next'));
  return surface(heading,...p.recent.slice(0,4).map(row=>{
    const m=row.match;
    const line=el('div','recent-line',stack(mission(m.name),date(m.startedAt)),
      el('span','',duration(row.seconds)),icon('later'));
    return open(m,line);
  }));
}
function overview(p,open,single){
  const {service:s,totals:t}=p;
  const modern=s.enemyPlayerKills!=null||s.enemyAIKills!=null;
  const top=metrics([
    ['Missions',num(p.sessions),'#sessions'],['Play time',duration(t.playSeconds),'#participation'],
    [modern?'Enemy players killed':'Player kills · session',num(modern?s.enemyPlayerKills:t.kills),'#combat'],
    [modern?'Enemy AI killed':'AI kills · session',num(modern?s.enemyAIKills:t.aiKills),'#combat']
  ]);
  const best=personalBests(p,open);
  const summary=surface(title('In the field',link('Combat','#combat','text-link','missions')),
    factList([['Deaths'+(s.matchDeaths==null?' · session':''),num(s.matchDeaths??t.deaths)],
      ['Shots'+(s.matchShots==null?' · session':''),num(s.matchShots??t.shots)],
      ['Grenades thrown · session',num(t.grenades)],
      ['On foot',distance(t.walkMetres)],
      [aid(s)!=null?'Friendly treatments':'Teammates bandaged',num(aid(s)??t.bandagesOthers)]
    ]));
  const panes=[];
  if(single){
    const role=breakdown('Most played roles',p.roles.slice(0,4).map(r=>[slotLabel(r),r.seconds]),duration);
    if(role)role.firstChild.append(link('Roles','#roles','text-link','later'));
    const r=p.recent[0];
    const play=surface(title('Mission',link('Play record',recordUrl(r.match),'text-link','external')),
      factList([['Played',date(r.match.startedAt)],['End state',r.state?({dead:'Dead',conscious:'Conscious',unconscious:'Unconscious'})[r.state]:dash],
        ['Time played',duration(r.seconds)],['Session player kills',num(t.kills)],['Session AI kills',num(t.aiKills)]]));
    panes.push(play,best,summary,role);
  }else{
    panes.push(trend(p,open),best,recent(p,open),summary);
  }
  return [single?null:top,el('div','profile-split',...panes.filter(Boolean))];
}

const weaponLabel=w=>resource(w.weapon,'Unknown weapon');
const matchesWeapon=(w,q)=>!q||[weaponLabel(w),w.weapon,...w.ammo.flatMap(a=>[a.projectile,a.magazine])]
  .some(v=>v.toLowerCase().includes(q));
function showWeapon(row){
  const list=table('Ammunition',[
    {key:'projectile',label:'Projectile',cell:r=>resource(r.projectile)},
    {key:'magazine',label:'Magazine',cell:r=>resource(r.magazine)},
    {key:'rounds',label:'Rounds',cls:'numeric',cell:r=>num(r.rounds)}
  ],row.ammo,{sort:'rounds',noRows:'No recorded ammunition.'});
  const facts=[['Player kills',num(row.players)],['AI kills',num(row.ai)],['Rounds',num(row.rounds)]];
  inspect(weaponLabel(row),factList(facts),
    el('h3','','Ammunition'),list,el('small','resource',row.weapon));
}

function weapons(p){
  const {input,wrap}=search('Find a weapon');
  const body=el('div','armory');
  const rows=p.weapons.map(w=>({...w,label:weaponLabel(w)}));
  const panel=surface(title('Weapons',actions(wrap,help('Weapons','Kills are confirmed enemy kills with a known weapon. Rounds come from recorded ammunition across phases. Open a weapon to see its magazines and projectiles.'))),body);
  input.oninput=()=>{
    const q=input.value.trim().toLowerCase();
    const filtered=rows.filter(w=>matchesWeapon(w,q));
    const max=Math.max(1,...rows.map(w=>sum(w.players,w.ai)??0));
    body.replaceChildren(table('Weapons',[
      {key:'label',label:'Weapon',asc:true,cell:w=>button(w.label,()=>showWeapon(w),'inline','weapon')},
      {key:'players',label:'Player kills',cls:'numeric',cell:w=>num(w.players)},
      {key:'ai',label:'AI kills',cls:'numeric',cell:w=>num(w.ai)},
      {key:'kills',label:'Enemy kills',value:w=>sum(w.players,w.ai),cell:w=>{
        const count=sum(w.players,w.ai);
        if(count==null)return dash;
        const bar=el('i');bar.style.width=100*count/max+'%';
        return el('div','weapon-share',el('div','rail',bar),num(count));
      }},
      {key:'rounds',label:'Rounds',cls:'numeric',cell:w=>num(w.rounds)},
      {label:'',cls:'end',cell:w=>compact('Ammunition for '+w.label,'later',()=>showWeapon(w))}
    ],filtered,{noRows:q?'No matching weapons.':'No weapons recorded.',pageSize:12}));
  };
  input.oninput();
  const marks=[];
  for(const [label,key] of [['Player','longestPlayerShotMetres'],['AI','longestAIShotMetres']]){
    const best=p.bests[key];
    marks.push([best?.weapon?label+' · '+resource(best.weapon):label,metres(best?.value)]);
  }
  return [p.coverage.weaponKillsIncomplete?note('Partial weapon records','bad'):null,
    surface(title('Longest shots'),factList(marks)),panel];
}
function roles(p){
  const panels=[];
  if(p.assignments.length){
    const a=p.assignments.filter(row=>row.role||row.group||row.faction||row.seconds>0);
    if(a.length)panels.push(surface(title('Assignments'),table('Assignments',[
      {key:'from',label:'From',cell:r=>duration(r.from)},{key:'until',label:'Until',cell:r=>duration(r.until)},
      {key:'faction',label:'Faction',cell:r=>r.faction?factionName(null,r.faction):dash},
      {key:'group',label:'Group'},{key:'role',label:'Role',cell:r=>r.role?slotLabel({prefab:r.role}):dash}
    ],a,{sort:'from',ascending:true})));
  }
  if(p.roles.length){
    const rows=p.roles.map(r=>({...r,label:slotLabel(r)}));
    panels.push(surface(title('Roles'),table('Roles',[
      {key:'label',label:'Role',asc:true},{key:'selections',label:'Selections',cls:'numeric',cell:r=>num(r.selections)},
      {key:'seconds',label:'Time',cls:'numeric',cell:r=>duration(r.seconds)}
    ],rows,{sort:'seconds',pageSize:10})));
  }
  const factions=p.factions.map(f=>[factionName(null,f.faction),f.seconds]);
  if(factions.length)panels.push(breakdown('Factions',factions,duration));
  return panels;
}

function hitRegions(log){
  const regions=log?.regions??{};
  const recorded=Object.keys(regions).length>0;
  const parts=[
    ['head','Head','M43 4 Q50 -1 57 4 L60 11 59 21 54 28 46 28 41 21 40 11Z'],
    ['upperTorso','Upper torso','M44 30 H56 L69 36 65 65 35 65 31 36Z'],
    ['lowerTorso','Lower torso','M35 68H65L68 94 56 99 50 96 44 99 32 94Z'],
    ['leftArm','Left arm','M72 37 Q79 38 80 49 L82 67 89 93 88 104 81 105 77 94 72 72 68 63Z'],
    ['rightArm','Right arm','M28 37 Q21 38 20 49 L18 67 11 93 12 104 19 105 23 94 28 72 32 63Z'],
    ['leftLeg','Left leg','M52 100 56 102 68 97 68 126 71 143 70 171 76 179 75 183 60 183 58 172 53 140Z'],
    ['rightLeg','Right leg','M48 100 44 102 32 97 32 126 29 143 30 171 24 179 25 183 40 183 42 172 47 140Z']
  ];
  const figure=svg('svg',{viewBox:'0 0 100 188','aria-hidden':true});
  const mode=select('Hit direction',[['dealt','Dealt'],['received','Received']]);
  const list=el('div');
  const chart=el('div','hit-map',figure,list);
  const panel=surface(title('Hit locations',actions(mode,help('Hit locations',
    'Recorded kinetic damage events, including friendly hits. One round can register in multiple regions. These counts do not measure accuracy or kills.'))),chart);
  function draw(){
    const value=key=>recorded?(regions[key]?.[mode.value]??0):null;
    const max=Math.max(1,...parts.map(([key])=>value(key)));
    figure.replaceChildren();
    for(const [key,,d] of parts)figure.append(svg('path',{d,fill:value(key)?'var(--accent)':'#3b4636',
      opacity:value(key)?0.35+0.65*value(key)/max:1}));
    list.replaceChildren(factList(parts.map(([key,label])=>[label,num(value(key))])));
  }
  mode.onchange=draw;draw();
  return panel;
}

export function statsView(p,section,open,single){
  if(section==='overview')return p.sessions?overview(p,open,single):
    [surface(empty('No missions in this period.')),personalBests(p,open)];
  if(section==='weapons')return weapons(p);
  const items=statGroups(p).filter(g=>g.section===section);
  const panels=items.length?[groups(items,open)]:[];
  if(section==='roles')panels.push(...roles(p));
  if(section==='combat'){
    if(single)panels.unshift(hitRegions(p.log));
    const s=p.service;
    const range=Math.max(p.bests.longestPlayerKillMetres?.value||0,p.bests.longestAIKillMetres?.value||0);
    panels.unshift(metrics([
      ['Enemy kills',num(sum(s.enemyPlayerKills,s.enemyAIKills))],['Kill assists',num(sum(s.killAssists,s.aiKillAssists))],
      ['Headshot kills',num(s.headshotKills)],['Longest kill',metres(range||null)]
    ]));
  }
  if(section==='medical'){
    panels.unshift(metrics([['Friendly treatments',num(aid(p.service))],['Self treatments',num(aid(p.service,'self'))],
      ['Recoveries',num(p.service.recoveries)],['Alive',duration(p.service.aliveSeconds)]]));
  }
  return panels.length?panels:[surface(empty('No '+headings[section].toLowerCase()+' stats recorded.'))];
}

export function findStat(p,open){
  const {input,wrap}=search('Find a stat');
  const results=el('div','stat-results');
  const all=statGroups(p).flatMap(group=>group.rows.map(row=>({...row,section:group.section,group:group.title})));
  input.oninput=()=>{
    const q=input.value.trim().toLowerCase();
    const words=q.replace(/damage dealt and received/g,'damage').split(/\s+/);
    const aliases={'Aiming down sights':'ADS time spent','Longest kill':'distance range','Longest shot':'distance range',
      'Confirmed revives':'revival revived reviving','Casualties loaded':'rescues','Longest kill streak':'killstreak best streak','Sprint distance':'sprinting traveled while',
      'Friendly fire':'teamkill','Headshot kills':'confirmed headshots','Frag grenades thrown':'explosive',
      'Explosive kills':'kills with explosives','Damage & losses':'total','Vehicle destruction assists':'vehicle assists',
      'First kill of the mission':'first kills opening','Vehicles destroyed':'vehicle kills'};
    const matches=all.filter(r=>{
      const tokens=[headings[r.section],r.group,r.label,aliases[r.label],aliases[r.group]].join(' ').toLowerCase().split(/[\s-]+/);
      return words.every(word=>tokens.some(token=>token.startsWith(word)));
    });
    matches.sort((a,b)=>(a.value===dash)-(b.value===dash));
    results.replaceChildren(...matches.map(r=>{
      const node=r.match?open(r.match,''):link('','#'+r.section+'/'+statId(r.group,r.label));
      node.append(stack(r.label,headings[r.section]+' · '+r.group),el('strong','',r.value),icon('later'));
      node.addEventListener('click',()=>{
        node.closest('dialog').close();
        if(!r.match&&node.hash===location.hash)focusStat();
      });
      return node;
    }));
    if(q){
      if(words.every(word=>'kills by individual weapon weapons per with'.split(' ').some(token=>token.startsWith(word)))){
        const node=link('','#weapons');
        node.append(stack('Kills by weapon','Weapons'),icon('weapon'),icon('later'));
        node.onclick=()=>node.closest('dialog').close();
        results.append(node);
      }
      for(const w of p.weapons){
        if(!matchesWeapon(w,q)&&!['weapons','ammunition'].some(label=>label.startsWith(q)))continue;
        const node=button('',()=>{
          node.closest('dialog').close();
          showWeapon(w);
        },'stat-weapon');
        node.append(stack(weaponLabel(w),'Weapons · Rounds'),el('strong','',num(w.rounds)),icon('later'));
        results.append(node);
        if(results.childElementCount>=100)break;
      }
      for(const r of p.roles){
        const label=slotLabel(r);
        if(!label.toLowerCase().includes(q))continue;
        const node=link('','#roles');
        node.append(stack(label,'Roles · Time'),el('strong','',duration(r.seconds)),icon('later'));
        node.onclick=()=>node.closest('dialog').close();results.append(node);
        if(results.childElementCount>=100)break;
      }
    }
    if(!results.childElementCount)results.append(empty('No matching stats.'));
  };
  inspect('Find a stat',wrap,results);
  input.oninput();input.focus();
}
export function focusStat(){
  const id=location.hash.split('/')[1];
  if(!id?.startsWith('stat-'))return;
  const row=document.getElementById(id);
  row?.focus({preventScroll:true});
  row?.scrollIntoView?.({block:'center'});
}

export function coverage(p){
  const c=p.coverage,[basic,expanded,combat]=c.observed;
  const lower=c.patientsIncomplete||c.supportIncomplete||c.weaponKillsIncomplete;
  const log=p.log,stream=log?.stream;
  const partial=!!(c.partial||c.partialLogs||c.mixed||c.invalid||lower||(stream&&(!stream.closed||!stream.continuous||stream.dropped)));
  const label=partial?'Partial data':c.recovered?'Event log included':!basic?'Session totals':combat<p.sessions?'Mixed coverage':'Data coverage';
  const show=()=>inspect('Data coverage',
    factList([['Missions',num(p.sessions)],['Match activity',num(basic)],['Detailed support',num(expanded)],
      ['Full combat tracking',num(combat)],['Event log summaries',num(c.recovered??0)],['Without match counters',num(c.unversioned)],['Unfinished or incomplete',num(c.partial)]]),
    c.openLogs?factList([['Finished matches with open logs',num(c.openLogs)]]):null,
    log?factList([['Stats start',new Date(p.recent[0].match.startedAt*1000).toLocaleString()],
      ['Stats duration',duration(log.duration)],['Snapshot revision',num(log.revision)],
      ['Event log',stream?stream.closed?'Closed':'Open':'Unavailable'],
      ['Event log start',stream?new Date(stream.startedAt*1000).toLocaleString():dash],
      ['Last event',duration(stream?.through)],['Events dropped',num(stream?.dropped)],
      ['Event batches',stream?stream.continuous?'Continuous':'Gaps':dash]]):null,
    el('p','','A dash means no measurement. Zero means the statistic was tracked. Session totals can include friendly fire and other phases. Dates use mission start time.'),
    c.recovered?el('p','','Older mission logs supply recorded kills, assists and damage. Distances require a matching hit. Late events can update open logs. Only the game can confirm headshots and shots from launch.'):null,
    partial?el('p','','Some records are incomplete. Counts marked ≥ are minimums.'):null);
  const control=button(label,show,'coverage',partial?'warning':'help');
  control.setAttribute('aria-label',label==='Data coverage'?label:'Data coverage · '+label);
  return control;
}
