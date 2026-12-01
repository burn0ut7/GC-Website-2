import {displayField} from './faction-name.mjs';
(() => {
  const $=id=>document.getElementById(id);
  const grid=$('grid'), body=grid.tBodies[0], dialog=$('record');
  const names={id:'ID',server_id:'Server ID',mission_id:'Play ID',catalog_id:'Mission ID',identity:'Player ID',
    display_name:'Display name',mission_name:'Mission',max_players:'Player limit',session_seconds:'Elapsed (s)',from_ms:'From (ms)',until_ms:'Until (ms)'};
  function label(field){return names[field] || (field[0].toUpperCase()+field.slice(1)).replaceAll('_',' ').replace(/ id$/,' ID');}
  function element(tag,text){const e=document.createElement(tag);if(text!=null)e.textContent=text;return e;}
  const byName=new Map();
  let links=[],table,state,offset=0,nextOffset=null,version=0,recordVersion=0,order;
  function format(field,value){
    if(value==null || value==='')return '—';
    if(value==='true'||value==='false')return value==='true'?'Yes':'No';
    if(field.endsWith('_at') || field==='supporting_since'){
      const date=new Date(field==='started_at' ? Number(value)*1000 : value);
      if(Number.isFinite(date.getTime()))return date.toLocaleString();
    }
    return value;
  }
  function address(){const url=new URL(location.href);url.search=state.toString();return url;}
  function reloadAt(start,push=false){
    offset=start;state.set('offset',offset);
    history[push?'pushState':'replaceState'](null,'',address());load();
  }
  function selectView(params,push){
    if(dialog.open)dialog.close();
    state=new URLSearchParams(params);
    table=byName.get(state.get('table'))||byName.get('catalog_missions');
    state.set('table',table.name);$('tables').value=table.name;
    for(const key of [...state.keys()])if(key.startsWith('eq.')&&!table.fields.includes(key.slice(3)))state.delete(key);
    $('column').replaceChildren(new Option('Visible columns',''),...table.columns.map(c=>new Option(label(c),c)));
    $('column').value=table.columns.includes(state.get('column'))?state.get('column'):'';
    $('search').value=state.get('search')||'';
    grid.tHead.replaceChildren();
    const head=grid.tHead.insertRow();
    for(const field of [...table.columns,'record']){const th=element('th',field==='record'?'Record':label(field));th.scope='col';head.append(th);}
    const sort=table.columns.includes(state.get('sort'))?state.get('sort'):table.columns[0];
    const direction=state.get('direction') || (sort.endsWith('_at')?'desc':'asc');
    order=GCTables.controls(grid,{keys:[...table.columns,null],input:$('search'),state:{sort,direction},
      change:q=>{state.set('sort',q.sort);state.set('direction',q.direction);state.set('search',q.search);reloadAt(0);}});
    const filters=[...state].filter(([k])=>k.startsWith('eq.'));
    $('scope').hidden=!filters.length;
    const chips=filters.map(([key,value])=>{
      const title=label(key.slice(3))+' = '+value;
      const chip=element('button',title+' ×');chip.title='Remove '+title;chip.setAttribute('aria-label',chip.title);
      chip.onclick=()=>{const params=new URLSearchParams(state);params.delete(key);params.delete('offset');selectView(params,true);};
      return chip;
    });
    $('scopeText').replaceChildren(...chips);
    reloadAt(Math.max(0,parseInt(state.get('offset'),10)||0),push);
  }
  async function load(){
    const current=++version;
    body.replaceChildren();$('status').textContent='Loading…';$('prev').disabled=$('next').disabled=true;
    const params=new URLSearchParams(state);params.delete('table');params.delete('detail');
    params.set('sort',order.sort);params.set('direction',order.direction);params.set('search',$('search').value);
    if($('column').value)params.set('column',$('column').value);else params.delete('column');
    try {
      const data=await get('/api/admin/database/'+table.name+'?'+params);
      if(current!==version)return;
      for(const row of data.rows){
        const tr=body.insertRow();
        for(const field of table.columns){const cell=tr.insertCell();cell.textContent=format(field,row[field]);cell.title=cell.textContent;}
        const open=element('button','View');open.className='db-open';open.setAttribute('aria-label','View record · '+format(table.columns[0],row[table.columns[0]]));
        open.onclick=()=>inspect(row);tr.insertCell().append(open);
      }
      nextOffset=data.nextOffset;$('prev').disabled=offset===0;$('next').disabled=nextOffset==null;
      $('status').textContent=data.rows.length?'Rows '+(offset+1)+'–'+(offset+data.rows.length):'No matching records.';
    }catch(error){if(current===version){$('status').textContent=error.message;$('prev').disabled=offset===0;}}
  }
  function related(row){
    const container=$('links');container.replaceChildren();
    for(const relation of links){
      const parent=relation.parent===table.name;
      if(!parent && relation.child!==table.name)continue;
      if(parent && relation.receiptStream && row.stream!==relation.receiptStream)continue;
      if(parent && relation.child==='mission_batches' && row.stream==='telemetry')continue;
      const source=(parent?relation.parentKeys:relation.childKeys).split(' ');
      if(source.some(k=>row[k]==null))continue;
      const target=byName.get(parent?relation.child:relation.parent);
      const keys=(parent?relation.childKeys:relation.parentKeys).split(' ');
      const params=new URLSearchParams({table:target.name});
      keys.forEach((key,i)=>params.set('eq.'+key,row[source[i]]));
      if(!parent && relation.receiptStream)params.set('eq.stream',relation.receiptStream);
      const a=element('a',target.title+' →');a.href='?'+params;a.onclick=e=>{
        if(e.ctrlKey||e.metaKey||e.shiftKey||e.altKey)return;
        e.preventDefault();selectView(params,true);$('tables').focus();
      };
      container.append(a);
    }
    $('relations').hidden=!container.childElementCount;
  }
  async function inspect(item){
    const current=++recordVersion;
    $('recordTitle').textContent=table.title+' · '+format(table.columns[0],item[table.columns[0]]);
    $('fields').textContent='Loading…';$('relations').hidden=true;dialog.showModal();
    const params=new URLSearchParams({detail:true});
    table.keys.forEach(k=>params.set('eq.'+k,item[k]));
    try{
      const result=await get('/api/admin/database/'+table.name+'?'+params);
      if(current!==recordVersion || !dialog.open)return;
      const row=result.rows[0];if(!row){$('fields').textContent='Record no longer available.';return;}
      related(row);const dl=element('dl');
      for(const field of table.fields){
        const group=element('div'),dd=element('dd'),text=format(field,row[field]);
        if(text.length>160 || /^[\[{]/.test(text)){
          const details=element('details');details.append(element('summary','Show value'));
          details.ontoggle=()=>{if(details.open && details.children.length===1){
            let content=text;try{content=JSON.stringify(JSON.parse(text),displayField,2);}catch{}
            details.append(element('pre',content));
          }};dd.append(details);
        }else {
          dd.textContent=text;
          if(row[field]!=null && row[field]!=='' && row[field].length<160){
            const filter=element('button','Filter');filter.className='db-filter';filter.title='Show records with this '+label(field).toLowerCase();
            filter.setAttribute('aria-label',filter.title);filter.onclick=()=>{
              const params=new URLSearchParams(state);params.set('eq.'+field,row[field]);params.delete('offset');
              selectView(params,true);$('tables').focus();
            };
            dd.append(filter);
          }
        }
        const term=element('dt',label(field));term.title=field;
        if(table.keys.includes(field)){const key=element('small',' · Key');key.title='Part of the record’s primary key';term.append(key);}
        group.append(term,dd);dl.append(group);
      }
      $('fields').replaceChildren(dl);
    }catch(error){if(current===recordVersion)$('fields').textContent=error.message;}
  }
  $('close').onclick=()=>dialog.close();
  $('tables').onchange=()=>selectView({table:$('tables').value},true);
  $('clear').onclick=()=>{const params=new URLSearchParams(state);for(const key of [...params.keys()])if(key.startsWith('eq.'))params.delete(key);params.delete('offset');selectView(params,true);};
  $('column').onchange=()=>{state.set('column',$('column').value);reloadAt(0);};
  $('prev').onclick=()=>reloadAt(Math.max(0,offset-20),true);$('next').onclick=()=>reloadAt(nextOffset,true);
  async function start(){
    try{
      const schema=await get('/api/admin/database');links=schema.links;
      const groups=new Map();
      for(const entry of schema.tables){
        byName.set(entry.name,entry);
        if(!groups.has(entry.group)){const group=element('optgroup');group.label=entry.group;groups.set(entry.group,group);$('tables').append(group);}
        groups.get(entry.group).append(new Option(entry.title,entry.name));
      }
      window.onpopstate=()=>selectView(location.search,false);selectView(location.search,false);
    }catch(error){$('status').textContent=error.message;}
  }
  start();
})();
