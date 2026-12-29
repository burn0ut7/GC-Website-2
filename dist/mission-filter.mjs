export function searchableFilter(select, initialExclusions=[]) {
  const label=select.labels[0].textContent;
  const id=select.id;
  const all=select.options[0];
  const excluded=new Set(initialExclusions);
  const control=document.createElement('div');
  control.className='mission-combo';
  const field=document.createElement('div');
  field.className='mission-combo-field';

  const input=document.createElement('input');
  input.id=id;
  input.type='text';
  input.autocomplete='off';
  input.spellcheck=false;
  input.setAttribute('role','combobox');
  input.setAttribute('aria-autocomplete','list');
  input.setAttribute('aria-expanded','false');
  input.setAttribute('aria-controls',id+'-options');
  input.setAttribute('aria-describedby',id+'-selection');

  const toggle=document.createElement('button');
  toggle.type='button';
  toggle.className='mission-combo-toggle';
  toggle.tabIndex=-1;
  toggle.setAttribute('aria-label','Show '+label.toLowerCase()+' options');
  toggle.setAttribute('aria-expanded','false');
  toggle.setAttribute('aria-controls',id+'-options');
  field.append(input,toggle);

  const popup=document.createElement('div');
  popup.className='mission-combo-popup';
  popup.hidden=true;
  const list=document.createElement('ul');
  list.id=id+'-options';
  list.setAttribute('role','listbox');
  list.setAttribute('aria-label',label);
  list.setAttribute('aria-multiselectable','true');
  const empty=document.createElement('span');
  empty.className='mission-combo-empty';
  empty.setAttribute('role','status');
  empty.textContent='No matching options.';
  popup.append(list,empty);
  const selection=document.createElement('span');
  selection.id=id+'-selection';
  selection.className='mission-combo-selection';
  control.append(field,popup,selection);

  select.multiple=true;
  select.removeAttribute('id');
  select.hidden=true;
  select.before(control);

  let matches=[], active=-1;
  function expanded(value) {
    popup.hidden=!value;
    input.setAttribute('aria-expanded',String(value));
    toggle.setAttribute('aria-expanded',String(value));
  }

  function close() {
    expanded(false);
    input.removeAttribute('aria-activedescendant');
    input.value='';
    showSelection();
  }

  function show(term='') {
    const query=term.trim().toLowerCase();
    matches=Array.from(select.options).filter(option=>option.textContent.toLowerCase().includes(query));
    active=-1;
    input.removeAttribute('aria-activedescendant');
    list.replaceChildren(...matches.map((option,index)=>{
      const item=document.createElement('li');
      item.id=list.id+'-'+index;
      item.dataset.index=index;
      item.textContent=option.textContent;
      item.setAttribute('role','option');
      return item;
    }));
    showSelection();
    empty.hidden=matches.length>0;
    popup.scrollTop=0;
    expanded(true);
  }

  function showSelection() {
    const names=Array.from(select.selectedOptions).filter(option=>option.value).map(option=>option.textContent);
    const omitted=Array.from(select.options).filter(option=>excluded.has(option.value)).map(option=>option.textContent);
    const count=names.length+omitted.length;
    const summary=[names.length && 'Included: '+names.join(', '),omitted.length && 'Excluded: '+omitted.join(', ')]
      .filter(Boolean).join('. ');
    if(count===1 && omitted.length)input.placeholder='− '+omitted[0];
    else if(omitted.length)input.placeholder=count+(names.length?' active':' excluded');
    else input.placeholder=names.length>1?names.length+' selected':names[0] || all.textContent;
    input.title=summary;
    control.classList.toggle('has-selection',count>0);
    selection.textContent=summary || all.textContent;
    matches.forEach((option,index)=>{
      const item=list.children[index];
      const isExcluded=excluded.has(option.value);
      item.setAttribute('aria-selected',String(option===all ? !count : option.selected));
      item.dataset.state=isExcluded?'excluded':'';
      if(isExcluded)item.setAttribute('aria-label',option.textContent+', excluded');
      else item.removeAttribute('aria-label');
    });
  }

  function choose(option) {
    if(option===all) {
      for(const selected of Array.from(select.selectedOptions))selected.selected=false;
      excluded.clear();
    } else {
      all.selected=false;
      if(option.selected) {
        option.selected=false;
        excluded.add(option.value);
      } else if(!excluded.delete(option.value)) {
        option.selected=true;
      }
    }
    showSelection();
    input.select();
    select.dispatchEvent(new Event('change',{bubbles:true}));
  }

  function move(direction) {
    if(!matches.length)return;
    list.children[active]?.classList.remove('active');
    active=active===-1 ? (direction>0?0:matches.length-1)
      : Math.max(0,Math.min(matches.length-1,active+direction));
    const item=list.children[active];
    item.classList.add('active');
    input.setAttribute('aria-activedescendant',item.id);
    item.scrollIntoView({block:'nearest'});
  }

  function openAll() {
    input.focus();
    input.value='';
    show();
  }

  input.addEventListener('click',()=>{if(popup.hidden)openAll();});
  input.addEventListener('input',()=>show(input.value));
  input.addEventListener('blur',close);
  toggle.addEventListener('mousedown',event=>event.preventDefault());
  toggle.addEventListener('click',()=>{if(popup.hidden)openAll();else close();});
  list.addEventListener('mousedown',event=>event.preventDefault());
  list.addEventListener('click',event=>{
    const item=event.target.closest('[role=option]');
    if(item)choose(matches[Number(item.dataset.index)]);
  });

  input.addEventListener('keydown',event=>{
    if(event.isComposing)return;
    if(event.key==='ArrowDown' || event.key==='ArrowUp') {
      event.preventDefault();
      if(popup.hidden)show();
      move(event.key==='ArrowDown'?1:-1);
    } else if(event.key==='Escape' && !popup.hidden) {
      event.preventDefault();
      close();
    } else if(event.key==='Enter' && !popup.hidden) {
      event.preventDefault();
      const option=matches[active<0?0:active];
      if(option)choose(option);
    }
  });

  close();
  return {
    close,
    excludedValues:()=>Array.from(excluded),
    exclusionsChanged:()=>excluded.size!==initialExclusions.length || initialExclusions.some(v=>!excluded.has(v)),
    reset() {
      excluded.clear();
      for(const value of initialExclusions)excluded.add(value);
      close();
    }
  };
}

