(()=>{
  const byId=id=>document.getElementById(id);
  const content=byId('databaseContent'),message=byId('databaseStatus'),next=byId('databaseNext'),previous=byId('databasePrevious'),select=byId('databaseTable'),input=byId('databaseSearch');
  let mode='accounts',offset=0,nextOffset=null,request=0,grid=null,order=null;
  function reset(){
    ++request;grid=null;order=null;offset=0;input.value='';content.replaceChildren();load();
  }
  function build(keys){
    const accounts=mode==='accounts',labels=accounts?['Account','Account ID','Created']:keys.map(k=>k.replaceAll('_',' '));
    const table=document.createElement('table'),head=table.createTHead().insertRow();
    for(const label of [...labels,'Details']){const th=document.createElement('th');th.textContent=label;head.append(th);}
    grid=table.createTBody();
    const wrap=document.createElement('div');wrap.className='table-wrap';wrap.append(table);content.append(wrap);
    order=GCTables.controls(table,{keys:[...keys,null],input,state:{sort:accounts?'created':keys[0],direction:accounts?'desc':'asc'},
      change:()=>{offset=0;load();}});
  }
  async function load(){
    const version=++request;message.textContent='Loading…';next.disabled=previous.disabled=true;
    try{
      if(mode==='tables'&&!select.options.length){
        const tables=await get('/api/admin/tables');if(version!==request)return;
        for(const name of tables)select.add(new Option(name.replaceAll('_',' '),name));
      }
      const accounts=mode==='accounts',route=accounts?'/api/admin/accounts':'/api/admin/tables/'+encodeURIComponent(select.value);
      const result=await get(route+'?'+new URLSearchParams({...order,search:input.value,offset}));
      if(version!==request)return;
      const rows=accounts?result.accounts:result.rows;
      if(!grid)build(accounts?['name','id','created']:result.keys);
      grid.replaceChildren();
      for(const row of rows){
        const values=accounts?[row.preferences?.display_name||row.identities[0]?.display_name||'Unnamed account',row.id,new Date(row.createdAt).toLocaleString()]:row.keyValues;
        const tr=grid.insertRow();for(const value of values)tr.insertCell().textContent=value??'—';
        const details=document.createElement('details'),summary=document.createElement('summary'),pre=document.createElement('pre');
        summary.textContent='View';
        pre.textContent=accounts?JSON.stringify(row,null,2):row.truncated?row.data+'\n[Record exceeds 16 KiB; display truncated]':JSON.stringify(JSON.parse(row.data),null,2);
        details.append(summary,pre);tr.insertCell().append(details);
      }
      nextOffset=result.nextOffset;previous.disabled=offset===0;next.disabled=nextOffset===null;
      message.textContent=rows.length?'Showing '+(offset+1)+'–'+(offset+rows.length)+'. Read-only.':'No records found.';
    }catch(error){if(version===request){grid?.replaceChildren();message.textContent=error.message;}}
  }
  document.querySelectorAll('[data-db-view]').forEach(button=>button.onclick=()=>{
    mode=button.dataset.dbView;select.hidden=mode==='accounts';
    document.querySelectorAll('[data-db-view]').forEach(item=>item.setAttribute('aria-pressed',String(item===button)));reset();
  });
  select.onchange=reset;next.onclick=()=>{offset=nextOffset;load();};previous.onclick=()=>{offset=Math.max(0,offset-50);load();};
  byId('databaseRefresh').onclick=load;load();
})();
