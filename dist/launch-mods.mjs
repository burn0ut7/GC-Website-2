// Pack membership is additive. An explicit mod choice wins over every pack.
export function selectionModel(data) {
  const active=new Set(), edits=new Map(), locked=new Set(data.locked);
  const roots=new Set(data.roots), baseline=new Set(data.baseline??[]);
  let tolerate=data.standard;
  function reset(){
    active.clear(); edits.clear(); tolerate=data.standard;
    if(data.standard) active.add('standard');
  }
  reset();
  function base(){
    const ids=new Set([...roots,...locked]);
    if(active.has('standard'))for(const id of baseline)ids.add(id);
    for(const key of active) for(const id of Object.keys(data.packs[key].mods)) ids.add(id);
    return ids;
  }
  function state(id){
    if(locked.has(id))return 'locked';
    if(edits.has(id))return edits.get(id);
    if(tolerate && roots.has(id) && !baseline.has(id))return 'optional';
    return base().has(id)?'on':'absent';
  }
  function choice(){
    const include=[],exclude=[],optional=[];
    for(const {id} of data.mods){
      const mode=state(id);
      if(mode==='off') exclude.push(id);
      if(mode==='optional') optional.push(id);
      if((mode==='on'||mode==='optional') && (edits.has(id)||(!roots.has(id)&&!baseline.has(id))||(!active.has('standard')&&baseline.has(id)))) include.push(id);
    }
    return {standard:active.has('standard'),include,exclude,optional};
  }
  return {active,edits,locked,roots,state,choice,reset,allowMissing:value=>{tolerate=value;}};
}

export function launchEditor(container,data){
  const storageKey='gc-launch-packs-v1';
  const saved=new Map();
  try{
    for(const pack of JSON.parse(localStorage.getItem(storageKey)??'[]').slice(0,12)){
      if(typeof pack.label!=='string'||!Array.isArray(pack.ids)||!/^local-[a-f0-9-]{36}$/.test(pack.key))continue;
      saved.set(pack.key,pack);
      data.packs[pack.key]={label:pack.label,mods:Object.fromEntries(data.mods.filter(m=>pack.ids.includes(m.id)).map(m=>[m.id,m.name]))};
    }
  }catch{/* The three built-in packs also work without local storage. */}
  const model=selectionModel(data);
  const {active,edits,roots,state,choice}=model;
  const make=(tag,text)=>{const el=document.createElement(tag);if(text!=null)el.textContent=text;return el;};
  const button=(text,fn)=>{const b=make('button',text);b.type='button';b.onclick=fn;return b;};
  const packs=make('div'),bar=make('div'),list=make('div'),notice=make('div'),count=make('strong');
  packs.className='launch-packs';bar.className='launch-bar';list.className='launch-list';notice.className='launch-warning';
  notice.setAttribute('role','status');
  const search=make('input');search.type='search';search.placeholder='Find a mod by name or ID';search.setAttribute('aria-label',search.placeholder);
  const filter=make('select');filter.setAttribute('aria-label','Show mods');
  for(const [title,value] of [['Launch list','selected'],['All mods','all'],['Off or optional','issues']]) filter.add(new Option(title,value));
  const names=new Map(data.mods.map(m=>[m.id,m.name]));
  const describe=id=>names.get(id)||id;
  const presetButtons=new Map();
  function addPack(key,pack){
    const b=button(pack.label,()=>{if(!active.delete(key))active.add(key);render();});
    b.title=(key==='standard'?'Host baseline plus ':'')+Object.values(pack.mods).join(', ');
    packs.append(b);presetButtons.set(key,b);
  }
  for(const [key,pack] of Object.entries(data.packs))addPack(key,pack);
  const manage=make('details'),manageRow=make('div'),feedback=make('small');
  manageRow.className='launch-bar';
  const title=make('input');title.type='text';title.maxLength=36;title.placeholder='New pack name';
  title.setAttribute('aria-label','New pack name');
  const remove=make('select');remove.setAttribute('aria-label','Saved packs');
  function refreshSaved(){
    remove.replaceChildren(new Option('Saved packs',''));
    for(const [key,pack] of saved)remove.add(new Option(pack.label,key));
  }
  refreshSaved();
  function persist(next){
    try{localStorage.setItem(storageKey,JSON.stringify(next));return true;}
    catch{feedback.textContent='This browser cannot save packs.';return false;}
  }
  const saveButton=button('Save pack',()=>{
    const label=title.value.trim(),ids=data.mods.filter(m=>['on','optional'].includes(state(m.id))).map(m=>m.id);
    if(!label||!ids.length||saved.size>=12||Object.values(data.packs).some(p=>p.label.toLowerCase()===label.toLowerCase())){
      feedback.textContent='Choose a unique name and at least one editable mod. You can save up to 12 packs.';return;
    }
    const key='local-'+crypto.randomUUID(),entry={key,label,ids};
    if(!persist([...saved.values(),entry]))return;
    saved.set(key,entry);refreshSaved();
    data.packs[key]={label,mods:Object.fromEntries(ids.map(id=>[id,describe(id)]))};
    addPack(key,data.packs[key]);render();title.value='';
    feedback.textContent='Saved '+ids.length+' mods in this browser.';
  });
  const deleteButton=button('Delete',()=>{
    const key=remove.value;
    if(!saved.has(key)||!persist([...saved.values()].filter(p=>p.key!==key)))return;
    active.delete(key);saved.delete(key);delete data.packs[key];
    presetButtons.get(key).remove();presetButtons.delete(key);refreshSaved();render();feedback.textContent='Pack deleted.';
  });
  manageRow.append(title,saveButton,remove,deleteButton);
  manage.append(make('summary','My packs'),make('small','Save enabled, editable mods on this browser. Each mission keeps its own required mods and availability settings.'),manageRow,feedback);
  const fallback=make('label'), allow=make('input');
  allow.type='checkbox';allow.checked=data.standard;
  allow.onchange=()=>{model.allowMissing(allow.checked);render();};
  fallback.append(allow,' Allow missing mission mods');
  const reset=button('Reset',()=>{model.reset();allow.checked=data.standard;search.value='';filter.value='selected';render();});
  bar.append(search,filter,reset);
  const header=make('div');header.className='launch-bar';header.append(make('strong','Mod packs'),count);
  const help=make('small','Combine packs or change individual mods below. Optional mods may be skipped if a download fails. Engine dependencies may still load.');
  const items=[...data.mods].sort((a,b)=>a.name.localeCompare(b.name));
  function render(focus){
    for(const [key,b] of presetButtons)b.setAttribute('aria-pressed',String(active.has(key)));
    const q=search.value.trim().toLowerCase(), plan=choice();
    const enabled=items.filter(m=>!['off','absent'].includes(state(m.id)));
    count.textContent=enabled.length+' selected'+(plan.standard&&!data.baseline?' + host baseline':'');
    const warnings=[];
    const missing=plan.exclude;
    if(missing.length)warnings.push('Excluded: '+missing.map(describe).join(', ')+'. Gear or scripts may be missing.');
    if(plan.optional.length)warnings.push(plan.optional.length+' optional. If downloads fail, gear or scripts may be missing.');
    if(plan.standard&&!data.baseline)warnings.push('Host baseline unavailable for review. Standard GC also loads the host configuration.');
    const uncertain=enabled.filter(m=>m.verified===false);
    if(uncertain.length)warnings.push('Workshop could not verify '+uncertain.map(m=>m.name).join(', ')+'.');
    for(const m of enabled)for(const id of m.dependencies)if(plan.exclude.includes(id))
      warnings.push(m.name+' requires '+describe(id)+'. Disable the parent mod to omit it.');
    for(const [key,pack] of saved)if(active.has(key)&&pack.ids.some(id=>!names.has(id)))
      warnings.push(pack.label+' contains mods outside the current library. Unavailable IDs: '+pack.ids.filter(id=>!names.has(id)).join(', ')+'.');
    if(active.has('ww2'))warnings.push('World War II replaces the US and USSR factions.');
    notice.textContent=warnings.join(' ');notice.hidden=!warnings.length;
    list.replaceChildren();
    for(const m of items){
      const id=m.id,mode=state(id);
      if(q && !(m.name+' '+id).toLowerCase().includes(q))continue;
      if(!q && filter.value==='selected' && mode==='absent')continue;
      if(!q && filter.value==='issues' && !['optional','off'].includes(mode))continue;
      const row=make('div'),label=make('div'),name=make('a',m.name);
      name.href='https://reforger.armaplatform.com/workshop/'+id;name.target='_blank';name.rel='noopener';
      const sources=Object.entries(data.packs).filter(([key,p])=>active.has(key)&&Object.hasOwn(p.mods,id)).map(([,p])=>p.label);
      if(roots.has(id))sources.unshift('Mission');
      if(plan.standard&&data.baseline?.includes(id))sources.push('Host');
      if(m.verified===false)sources.push('Unverified');
      label.append(name,make('small',[m.name===id?'':id,...sources].filter(Boolean).join(' · ')));
      const select=make('select');select.setAttribute('aria-label',m.name+' load setting');
      if(mode==='locked'){select.add(new Option('Required','locked'));select.disabled=true;}
      else {
        for(const [title,value] of [['On','on'],['Optional','optional'],['Off','off']])select.add(new Option(title,value));
        select.value=mode==='absent'?'off':mode;
        select.onchange=()=>{edits.set(id,select.value);render(id);};
      }
      row.dataset.mode=mode;row.append(label,select);list.append(row);
      if(id===focus)select.focus({preventScroll:true});
    }
    if(!list.childElementCount)list.append(make('small','No matching mods. Search by Workshop ID or choose All mods.'));
  }
  search.oninput=()=>render();filter.onchange=()=>{search.value='';render();};
  container.replaceChildren(header,packs,manage,help,fallback,bar,list,notice);render();
  choice.review=detail=>{
    const id=detail.match(/\b[0-9a-f]{16}\b/i)?.[0].toUpperCase();
    const failed=items.find(m=>m.id===id)??items.find(m=>detail.includes('Last active mod: '+m.name+'.'));
    search.value=failed?.id??'';
    filter.value='selected';
    render();
    search.focus();
  };
  return choice;
}
