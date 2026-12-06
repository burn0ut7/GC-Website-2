// Shared controls for complete local collections and server-paged queries.
window.GCTables = (() => {
  const collator = new Intl.Collator(undefined, {numeric:true, sensitivity:'base'});
  const bindings=new WeakMap();
  function controls(table, {keys, input, toolbar, searchable=true, label='rows', state={}, change}) {
    const heads = [...table.tHead.rows[0].cells];
    const buttons = [];
    const search = searchable ? (input || document.createElement('input')) : null;
    search?.classList.add('table-search');
    if (search && !input) {
      search.type='search';
      search.className='table-search';
      search.placeholder='Search '+label;
      search.setAttribute('aria-label',search.placeholder);
      if(toolbar)toolbar.prepend(search);
      else (table.closest('.table-scroll') || table).before(search);
    }
    const query={search:search?.value ?? '',sort:state.sort || '',direction:state.direction || 'asc'};
    const bindingKey=search || table;
    bindings.get(bindingKey)?.abort();
    const binding=new AbortController();
    bindings.set(bindingKey,binding);
    let timer;
    binding.signal.addEventListener('abort',()=>clearTimeout(timer));
    function update() {
      clearTimeout(timer);
      query.search=search?.value.trim() || '';
      heads.forEach((head,i)=>{
        if(!buttons[i])return;
        const active=keys[i]===query.sort;
        if(active)head.setAttribute('aria-sort',query.direction==='asc'?'ascending':'descending');
        else head.removeAttribute('aria-sort');
        buttons[i].lastChild.textContent=active?(query.direction==='asc'?' ↑':' ↓'):' ↕';
      });
    }
    function apply(){update();change({...query});}
    heads.forEach((head,i)=>{
      if(keys[i]==null)return;
      const b=document.createElement('button'),arrow=document.createElement('span');
      b.type='button';b.className='column-sort';b.textContent=head.textContent;
      arrow.setAttribute('aria-hidden','true');b.append(arrow);head.replaceChildren(b);buttons[i]=b;
      b.onclick=()=>{query.direction=query.sort===keys[i]&&query.direction==='asc'?'desc':'asc';query.sort=keys[i];apply();};
    });
    search?.addEventListener('input',()=>{clearTimeout(timer);timer=setTimeout(apply,180);},{signal:binding.signal});
    search?.form?.addEventListener('submit',e=>{e.preventDefault();apply();},{signal:binding.signal});
    update();
    Object.defineProperty(query,'resetSort',{value:()=>{
      query.sort='';
      query.direction='asc';
      update();
    }});
    return query;
  }
  function local(table,{input,toolbar,label,prepare,keys,matches,searchable=true,pager}={}) {
    const body=table.tBodies[0];
    const headings=[...table.tHead.rows[0].cells];
    keys ||= headings.map((h,i)=>h.textContent.trim()?String(i):null);
    let revision=0,pending=null,page=0;
    const size=pager?.querySelector('select');
    const steps=pager?.querySelectorAll('button');
    const message=document.createElement('p');
    message.className='table-feedback';message.hidden=true;message.setAttribute('role','status');
    table.after(message);
    const missing=v=>v==='' || v==='—' || v==='Not recorded';
    function value(cell) {
      if(!cell)return '';
      if(cell.dataset.sort!==undefined)return cell.dataset.sort;
      const text=cell.textContent.trim();
      if(/^[\d,.]+\s*(hr|min|sec|s|KB|MB)(?:\s|$)/i.test(text)){
        const units={hr:3600,min:60,sec:1,s:1,kb:1024,mb:1048576};
        return [...text.matchAll(/([\d.,]+)\s*(hr|min|sec|s|kb|mb)/gi)].reduce((n,m)=>n+Number(m[1].replaceAll(',',''))*units[m[2].toLowerCase()],0);
      }
      if(/^\$?-?[\d,]+(?:\.\d+)?$/.test(text))return Number(text.replace(/[$,]/g,''));
      return text;
    }
    async function change(q){
      const version=++revision;
      try {
        if(prepare){message.textContent='Loading records…';message.hidden=false;pending ||= Promise.resolve().then(prepare).finally(()=>{pending=null;});await pending;}
        if(version!==revision || !table.isConnected)return;
        const rows=[...body.rows],term=q.search.toLocaleLowerCase();
        const terms=term.split(/\s+/).filter(Boolean);
        const col=keys.indexOf(q.sort);
        if(col>=0)rows.sort((a,b)=>{
          const left=value(a.cells[col]),right=value(b.cells[col]);
          if(missing(left)!==missing(right))return missing(left)?1:-1;
          const cmp=Number.isFinite(+left)&&Number.isFinite(+right)&&left!==''&&right!==''?Number(left)-Number(right):collator.compare(left,right);
          return q.direction==='asc'?cmp:-cmp;
        });
        let visible=0;
        for(const row of rows){
          row.hidden=matches?!matches(row,terms):!Array.from(row.cells,c=>c.textContent).join(' ').toLocaleLowerCase().includes(term);
          if(!row.hidden){
            if(pager)row.hidden=Math.floor(visible/Number(size.value))!==page;
            visible++;
          }
        }
        if(col>=0){const fragment=document.createDocumentFragment();for(const row of rows)fragment.append(row);body.append(fragment);}
        if(pager){
          const start=page*Number(size.value),end=Math.min(start+Number(size.value),visible);
          pager.querySelector('[role=status]').textContent=visible?(start+1).toLocaleString()+'–'+end.toLocaleString()+' of '+visible.toLocaleString():'0 of 0';
          steps[0].disabled=page===0;steps[1].disabled=end>=visible;
        }
        message.textContent='No matching records.';message.hidden=visible>0 || !term;
      } catch {if(version===revision){message.textContent='Could not load records. Try again.';message.hidden=false;}}
    }
    const query=controls(table,{keys,input,toolbar,label,change(q){page=0;return change(q);},searchable});
    if(pager){
      size.onchange=()=>{page=0;return change(query);};
      steps[0].onclick=()=>{page=Math.max(0,page-1);return change(query);};
      steps[1].onclick=()=>{page++;return change(query);};
    }
    return Object.assign(query,{refresh:()=>{page=0;return change(query);}});
  }
  function collection(container, headings, label, {searchable=true}={}) {
    container.replaceChildren();
    const table=document.createElement('table'),head=table.createTHead().insertRow();
    for(const title of headings){const cell=document.createElement('th');cell.scope='col';cell.textContent=title;head.append(cell);}
    const body=table.createTBody();
    container.append(table);
    local(table,{label,searchable});
    return body;
  }
  return {controls,local,collection};
})();
