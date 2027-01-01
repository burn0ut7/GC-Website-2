import {el,link,button,compact,select,actions,field,empty,search,muted,dash} from './admin-ui.mjs';
import {inspect} from './player-panels.mjs';
import {formatStat} from './player-stats.mjs';
import {maxColumns,maxSorts,searchFields,readValue,unit} from './leaderboard-stats.mjs';

function open(title,panel,focus){
  inspect(title,panel);
  focus?.focus();
}
function close(){
  document.getElementById('inspector').close();
}
export function chooseColumns(fields,current,onApply){
  const selected=[...current];
  const {input,wrap}=search('Find a stat, weapon or role');
  const choices=el('div','stat-choices'),chips=el('div','board-chips');
  const section=select('Stat category',[['','All stats'],['combat','Combat'],['weapons','Weapons'],
    ['medical','Medical'],['mobility','Movement'],['roles','Roles'],['locations','Hit locations']]);
  const apply=button('Apply',()=>{close();onApply(selected);},'accent');
  const clear=button('Clear',()=>{selected.length=0;refresh();},'small');
  const count=muted('');
  count.setAttribute('role','status');
  const results=el('div','board-settings',el('div','toolbar',wrap,section),chips,choices,
    el('div','pager',count,actions(clear,apply)));
  const visible=[];
  function refresh(){
    chips.replaceChildren(...selected.map(key=>button(fields.get(key).label,()=>{
      selected.splice(selected.indexOf(key),1);refresh();input.focus();
    },'small','close')));
    for(const [box,key] of visible){
      box.checked=selected.includes(key);
      box.disabled=!box.checked&&selected.length>=maxColumns;
    }
    apply.disabled=!selected.length;clear.disabled=!selected.length;
    count.textContent=selected.length+' / '+maxColumns+' columns';
  }
  function draw(){
    const rows=searchFields(fields,input.value).filter(f=>!section.value||category(f)===section.value);
    choices.replaceChildren();visible.length=0;
    let start=0,group;
    function more(){
      for(const def of rows.slice(start,start+90)){
        if(group!==def.group){
          group=def.group;
          choices.append(el('h3','',group));
        }
        const box=el('input');
        box.type='checkbox';box.value=def.key;
        box.onchange=()=>{
          if(box.checked)selected.push(def.key);
          else selected.splice(selected.indexOf(def.key),1);
          refresh();
        };
        visible.push([box,def.key]);
        const rank=compact('Rank by '+def.label,'bars',()=>{
          close();
          onApply([def.key,...selected.filter(k=>k!==def.key)].slice(0,maxColumns),def.key);
        });
        const row=el('div','stat-choice',el('label','',box,el('span','',def.label)),rank);
        if(def.hint)row.firstChild.title=def.hint;
        choices.append(row);
      }
      start+=90;
      if(start<rows.length){
        const next=button('Show more',()=>{next.remove();more();},'small','plus');
        choices.append(next);
      }
      if(!rows.length)choices.append(empty('No matching stats.'));
      refresh();
    }
    choices.scrollTop=0;more();
  }
  section.onchange=draw;input.oninput=draw;draw();open('Choose columns',results,input);
}

function category(field){
  if(field.group==='Hit locations')return 'locations';
  if(field.section==='ammunition')return 'weapons';
  return field.section??(field.key==='treatments'?'medical':'combat');
}

export function chooseOrder(fields,columns,initial,onApply){
  const order=initial.map(x=>({...x}));
  const rows=el('div','sort-rows');
  const more=button('Then by',()=>{
    const key=columns.find(k=>!order.some(s=>s.key===k));
    if(key){order.push({key,asc:false});draw();rows.lastChild.querySelector('select').focus();}
  },'small','plus');
  const apply=button('Apply',()=>{close();onApply(order);},'accent');
  function draw(){
    rows.replaceChildren(...order.map((s,i)=>{
      const name=i?'Then by '+(i+1):'Sort by';
      const options=columns.map(k=>[k,fields.get(k).label]);
      const selectKey=select(name,options,s.key);
      selectKey.onchange=()=>{
        const other=order.find(v=>v.key===selectKey.value);
        if(other)other.key=s.key;
        s.key=selectKey.value;draw();rows.children[i].querySelector('select').focus();
      };
      const direction=select('Direction '+(i+1),[['desc','High to low'],['asc','Low to high']],s.asc?'asc':'desc');
      direction.onchange=()=>{s.asc=direction.value==='asc';};
      const remove=compact('Remove '+fields.get(s.key).label,'close',()=>{
        order.splice(i,1);draw();rows.lastChild.querySelector('select').focus();
      });
      remove.disabled=order.length===1;
      return el('div','sort-row',field(i?'Then by':'Sort by',selectKey),direction,remove);
    }));
    more.disabled=order.length>=Math.min(maxSorts,columns.length);
  }
  draw();open('Sort order',el('div','board-settings',rows,el('div','pager',more,apply)),rows.querySelector('select'));
}

export function comparePlayers(fields,columns,players,profileUrl){
  const {input,wrap}=search('Search comparison stats');
  const section=select('Compare stats',[['shown','Current columns'],['','All stats'],['combat','Combat'],['weapons','Weapons'],
    ['medical','Medical'],['mobility','Movement'],['roles','Roles'],['locations','Hit locations']]);
  const header=el('tr','',el('th','','Stat'),...players.map(p=>el('th','numeric',link(p.name,profileUrl(p),'text-link'))));
  for(const th of header.cells)th.scope='col';
  const body=el('tbody');
  const table=el('table','compare-table',el('thead','',header),body);
  table.setAttribute('aria-label','Player comparison');
  const scroll=el('div','comparison-scroll',table);
  function draw(){
    const visible=section.value==='shown'?columns.map(k=>fields.get(k)):
      searchFields(fields,input.value).filter(f=>!section.value||category(f)===section.value);
    let group;
    const nodes=[];
    for(const def of visible){
      const values=players.map(p=>readValue(def,p));
      if(def.subject&&values.every(n=>n==null)&&section.value!=='shown')continue;
      if(section.value!=='shown'&&def.group!==group){
        group=def.group;
        const title=el('th','',group);title.colSpan=players.length+1;
        nodes.push(el('tr','compare-group',title));
      }
      const name=el('th','',def.label);name.scope='row';
      if(def.hint)name.title=def.hint;
      const row=el('tr','',name);
      const measured=values.filter(n=>n!=null);
      const highest=measured.length>1&&Math.min(...measured)!==Math.max(...measured)?Math.max(...measured):undefined;
      values.forEach((n,i)=>{
        const td=el('td','numeric',n==null?dash:formatStat(def,n,players[i].coverage));
        if(highest!==undefined&&n===highest){
          td.classList.add('largest');
          td.title='Highest value';
        }
        row.append(td);
      });
      nodes.push(row);
    }
    if(!nodes.length){
      const td=el('td','empty','No matching stats.');td.colSpan=players.length+1;
      nodes.push(el('tr','',td));
    }
    body.replaceChildren(...nodes);scroll.scrollTop=0;
  }
  section.onchange=()=>{input.value='';draw();};
  input.oninput=()=>{if(section.value==='shown')section.value='';draw();};
  draw();open('Compare players',el('div','board-comparison',el('div','toolbar',wrap,section),scroll));
}

export function chooseLimits(fields,columns,limits,onApply){
  const grid=el('div','thresholds',muted('Stat'),muted('Minimum'),muted('Maximum'));
  const apply=el('button','accent','Apply');apply.type='submit';
  const controls=new Map();
  function number(label,value){
    const input=el('input');input.type='number';input.min='0';input.step='any';input.max='1e20';input.inputMode='decimal';
    input.placeholder='Any';input.value=value??'';input.setAttribute('aria-label',label);return input;
  }
  for(const key of columns){
    const def=fields.get(key),suffix=unit(def).name;
    const label=def.label+(suffix?' ('+suffix+')':'');
    const min=number('Minimum '+label,limits.get(key)?.min),max=number('Maximum '+label,limits.get(key)?.max);
    min.oninput=max.oninput=()=>max.setCustomValidity('');
    controls.set(key,{min,max});grid.append(el('span','',label),min,max);
  }
  const clear=button('Reset',()=>{close();onApply(new Map());},'small');
  const form=el('form','board-settings',grid,el('div','pager',clear,apply));
  form.onsubmit=e=>{
    e.preventDefault();
    const selected=new Map();
    for(const [key,row] of controls){
      const min=row.min.value===''?null:row.min.valueAsNumber;
      const max=row.max.value===''?null:row.max.valueAsNumber;
      if(min!=null&&max!=null&&max<min){
        row.max.setCustomValidity('Maximum must be at least the minimum.');row.max.reportValidity();return;
      }
      if(min!=null||max!=null)selected.set(key,{min,max});
    }
    close();onApply(selected);
  };
  open('Filter by stat',form,grid.querySelector('input'));
}
