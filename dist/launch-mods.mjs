export function selectionModel(data) {
  const locked=new Set(data.locked), roots=new Set(data.roots), baseline=new Set(data.baseline);
  const edits=new Map(), versions=new Map();
  let preset, standard, selected, tolerate=data.standard, scenarioId;
  function selectMap(id){
    if(!data.profile?.maps.some(map=>map.scenarioId===id))throw Error('Choose a map from this profile.');
    scenarioId=id;
  }
  function apply(key){
    preset=key;
    standard=key==='standard'||(data.standard && (key==='prop'||key==='ww2'));
    selected=new Set([...roots,...locked,...Object.keys(data.packs[key]?.mods??{})]);
    if(standard)for(const id of baseline)selected.add(id);
    edits.clear();
    versions.clear();
    for(const [id,value] of Object.entries(data.sharedVersions?.pins??{}))
      versions.set(id,value);
    for(const [id,value] of Object.entries(data.packs[key]?.versions??{}))
      if(selected.has(id)&&typeof value==='string')versions.set(id,value);
  }
  function reset(){
    tolerate=data.standard;
    scenarioId=data.profile?.maps[0].scenarioId;
    apply(data.profile?.defaultPack??(data.standard?'standard':'mission'));
  }
  reset();
  function state(id){
    if(locked.has(id))return 'locked';
    if(!(edits.get(id)??selected.has(id)))return selected.has(id)?'off':'absent';
    return tolerate && roots.has(id) && !baseline.has(id)?'optional':'on';
  }
  function toggle(id,on){
    if(!locked.has(id))edits.set(id,on);
  }
  function choice(){
    const include=[],exclude=[],optional=[];
    for(const {id} of data.mods){
      const mode=state(id);
      if(mode==='off')exclude.push(id);
      if(mode==='optional')optional.push(id);
      if(mode==='on'&&!roots.has(id)&&!(standard&&baseline.has(id)))include.push(id);
    }
    const plan={standard,include,exclude,optional};
    const pins=[...versions].filter(([id,value])=>value&&!['absent','off'].includes(state(id)));
    if(pins.length)plan.versions=Object.fromEntries(pins);
    if(data.sharedVersions)plan.versionRevision=data.sharedVersions.revision;
    if(data.profile)Object.assign(plan,{scenarioId,revision:data.revision});
    return plan;
  }
  return {get preset(){return preset;},roots,locked,state,choice,reset,apply,toggle,versions,selectMap,allowMissing:value=>{tolerate=value;}};
}

export function launchEditor(container,data){
  const storageKey='gc-launch-packs-v1';
  const saved=new Map();
  try{
    for(const pack of JSON.parse(localStorage.getItem(storageKey)??'[]').slice(0,12)){
      if(typeof pack.label!=='string'||!Array.isArray(pack.ids)||!/^local-[a-f0-9-]{36}$/.test(pack.key))continue;
      saved.set(pack.key,pack);
      data.packs[pack.key]={label:pack.label,versions:pack.versions,mods:Object.fromEntries(data.mods.filter(m=>pack.ids.includes(m.id)).map(m=>[m.id,m.name]))};
    }
  }catch{/* The three built-in packs also work without local storage. */}
  const model=selectionModel(data);
  const {roots,locked,state,choice}=model;
  const make=(tag,text)=>{const el=document.createElement(tag);if(text!=null)el.textContent=text;return el;};
  const button=(text,fn)=>{const b=make('button',text);b.type='button';b.onclick=fn;return b;};
  const packs=make('select'),bar=make('div'),list=make('div'),notice=make('div'),count=make('strong');
  packs.setAttribute('aria-label','Mod pack');bar.className='launch-bar';list.className='launch-list';notice.className='launch-warning';
  notice.setAttribute('role','status');
  const search=make('input');search.type='search';search.placeholder='Find a mod by name or ID';search.setAttribute('aria-label',search.placeholder);
  const names=new Map(data.mods.map(m=>[m.id,m.name]));
  const describe=id=>names.get(id)||id;
  function refreshPacks(){
    packs.replaceChildren(new Option('Mission only','mission'));
    for(const [key,pack] of Object.entries(data.packs))packs.add(new Option(pack.label,key));
    packs.value=model.preset;
  }
  refreshPacks();
  packs.onchange=()=>{model.apply(packs.value);search.value='';render(true);};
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
    if(!label||label.toLowerCase()==='mission only'||(!ids.length&&!choice().versions)||saved.size>=12||Object.values(data.packs).some(p=>p.label.toLowerCase()===label.toLowerCase())){
      feedback.textContent='Choose a unique name and at least one editable mod or version. You can save up to 12 packs.';return;
    }
    if(!choice.validate())return;
    const versions=choice().versions;
    const key='local-'+crypto.randomUUID(),entry={key,label,ids,versions};
    if(!persist([...saved.values(),entry]))return;
    saved.set(key,entry);refreshSaved();
    data.packs[key]={label,versions,mods:Object.fromEntries(ids.map(id=>[id,describe(id)]))};
    refreshPacks();title.value='';
    feedback.textContent='Saved '+label+' in this browser.';
  });
  const deleteButton=button('Delete',()=>{
    const key=remove.value;
    if(!saved.has(key)||!persist([...saved.values()].filter(p=>p.key!==key)))return;
    saved.delete(key);delete data.packs[key];
    if(model.preset===key){model.reset();allow.checked=data.standard;}
    refreshPacks();refreshSaved();render(true);feedback.textContent='Pack deleted.';
  });
  manageRow.append(title,saveButton,remove,deleteButton);
  const fallback=make('label'), allow=make('input');
  allow.type='checkbox';allow.checked=data.standard;
  allow.onchange=()=>{model.allowMissing(allow.checked);render();};
  fallback.append(allow,'Allow missing mission mods');
  manage.append(make('summary','Launch options'),fallback,make('small','Continue if optional mission downloads fail. Gear or scripts may be missing.'),
    make('strong','My packs'),manageRow,feedback);
  const reset=button('Reset',()=>{model.reset();if(data.profile)maps.value=choice().scenarioId;packs.value=model.preset;allow.checked=data.standard;search.value='';render(true);});
  bar.append(search,reset);
  const header=make('label');header.className='launch-bar';header.append('Mod pack',packs,count);
  const items=[...data.mods].sort((a,b)=>a.name.localeCompare(b.name));
  const core=new Set([...(data.baseline??[]),...Object.keys(data.packs.standard.mods)]);
  const groups=['Mission mods','GC core','Other mods'].map(title=>{
    const section=make('details'),summary=make('summary'),total=make('span');
    summary.append(title,total);section.append(summary);list.append(section);
    return {section,summary,total,rows:[]};
  });
  const empty=make('small','No matching mods.');list.append(empty);
  const sharing=make('small');
  function updateSummary(plan){
    const active=items.filter(m=>!['off','absent'].includes(state(m.id)));
    const pinned=Object.keys(plan.versions??{}).length;
    count.textContent=active.length+' selected'+(pinned?' · '+pinned+' pinned':'');
    const changed=active.filter(m=>(plan.versions?.[m.id]??'')!==(data.sharedVersions?.pins[m.id]??''));
    sharing.textContent=changed.length
      ? 'Launching saves these versions for everyone: '+changed.map(m=>m.name+' → '+(plan.versions?.[m.id]||'Latest')).join(', ')+'.'
      : 'Versions are shared across missions for everyone on this server. Clear a field to use Latest on launch.';
  }
  let searching=false;
  function render(rebuild=false){
    const q=search.value.trim().toLowerCase(), plan=choice();
    const enabled=items.filter(m=>!['off','absent'].includes(state(m.id)));
    updateSummary(plan);
    const warnings=[];
    const conflicts=enabled.filter(m=>data.profile?.incompatible.includes(m.id));
    if(conflicts.length)warnings.push('Remove incompatible mods before launch: '+conflicts.map(m=>m.name).join(', ')+'.');
    const missing=plan.exclude;
    if(missing.some(id=>roots.has(id)))warnings.push('Mission mods disabled. Gear or scripts may be missing.');

    if(plan.standard&&!data.baseline)warnings.push('Host baseline unavailable for review. Standard GC also loads the host configuration.');
    const uncertain=enabled.filter(m=>m.verified===false);
    if(uncertain.length)warnings.push('Workshop could not verify '+uncertain.map(m=>m.name).join(', ')+'.');
    for(const m of enabled)for(const id of m.dependencies)if(plan.exclude.includes(id))
      warnings.push(m.name+' requires '+describe(id)+'. Disable the parent mod to omit it.');
    for(const [key,pack] of saved)if(model.preset===key&&pack.ids.some(id=>!names.has(id)))
      warnings.push(pack.label+' contains mods outside the current library. Unavailable IDs: '+pack.ids.filter(id=>!names.has(id)).join(', ')+'.');
    if(model.preset==='ww2'&&Object.keys(data.packs.ww2.mods).some(id=>state(id)==='on'))warnings.push('World War II replaces the US and USSR factions.');
    notice.textContent=warnings.join(' ');notice.hidden=!warnings.length;
    if(rebuild){
      const pack=data.packs[model.preset];
      for(const group of groups){
        group.section.replaceChildren(group.summary);
        group.rows=[];
      }
      for(const {id,name} of items){
        const mission=roots.has(id)||locked.has(id)||Object.hasOwn(pack?.mods??{},id);
        const index=core.has(id)?1:mission?0:2;
        const row=make('div'),label=make('label'),box=make('input'),link=make('a','↗');
        box.type='checkbox';box.disabled=locked.has(id);
        box.setAttribute('aria-label',name);
        box.onchange=()=>{model.toggle(id,box.checked);render();};
        label.append(box,name);
        link.href='https://reforger.armaplatform.com/workshop/'+id;link.target='_blank';link.rel='noopener';
        link.title='Workshop · '+id;link.setAttribute('aria-label',name+' on Workshop');
        row.append(label);
        if(box.disabled)row.append(make('small','Required'));
        const version=make('input');
        version.type='text';version.className='mod-version';version.maxLength=32;
        version.placeholder='Latest';version.autocomplete='off';version.spellcheck=false;
        version.setAttribute('aria-label',name+' version');
        version.title='Workshop version, for example 1.0.19';
        version.value=model.versions.get(id)??'';
        version.oninput=()=>{
          const value=version.value.trim();
          if(value)model.versions.set(id,value);else model.versions.delete(id);
          version.setAttribute('aria-invalid',String(!!value&&!validVersion(value)));
          updateSummary(choice());
        };
        row.append(version,link);
        groups[index].rows.push({id,row,box,version,match:(name+' '+id).toLowerCase()});
        groups[index].section.append(row);
      }
      groups[0].section.open=true;
      groups[1].section.open=!groups[0].rows.length;
      groups[2].section.open=false;
      list.scrollTop=0;
    }
    let matches=0;
    for(const group of groups){
      const {section,total,rows}=group;
      let checked=0,visible=0;
      for(const {id,row,box,version,match} of rows){
        row.dataset.mode=state(id);
        box.checked=!['off','absent'].includes(row.dataset.mode);
        version.disabled=!box.checked;
        row.hidden=!match.includes(q);
        if(!row.hidden){visible++;if(box.checked)checked++;}
      }
      total.textContent=checked+' / '+visible;
      section.hidden=!visible;
      if(q&&!searching)group.wasOpen=section.open;
      if(q)section.open=true;
      else if(searching&&!rebuild)section.open=group.wasOpen;
      matches+=visible;
    }
    searching=!!q;
    empty.hidden=!!matches;
  }
  search.oninput=()=>{list.scrollTop=0;render();};
  const maps=make('select'),intro=[];
  if(data.profile){
    const label=make('label');label.className='launch-bar';
    for(const map of data.profile.maps)maps.add(new Option(map.label,map.scenarioId));
    maps.onchange=()=>model.selectMap(maps.value);
    label.append('Map',maps);
    const {playerLimit,disableThirdPerson}=data.profile;
    const settings=[playerLimit&&playerLimit+' players',disableThirdPerson==null?'':disableThirdPerson?'First person only':'Third person allowed'].filter(Boolean);
    intro.push(label);
    if(settings.length)intro.push(make('small',settings.join(' · ')));
  }
  const validVersion=value=>value.length<=32&&/^[0-9]+(?:\.[0-9]+){1,3}$/.test(value);
  choice.validate=()=>{
    for(const [id,value] of Object.entries(choice().versions??{})){
      if(validVersion(value))continue;
      search.value=id;render();
      const field=groups.flatMap(g=>g.rows).find(row=>row.id===id).version;
      field.setAttribute('aria-invalid','true');field.focus();
      notice.textContent='Enter a version like 1.0.19 for '+describe(id)+' or leave it blank for latest.';
      notice.hidden=false;
      return false;
    }
    return true;
  };
  container.replaceChildren(...intro,header,bar,sharing,list,manage,notice);render(true);
  choice.review=detail=>{
    const id=detail.match(/\b[0-9a-f]{16}\b/i)?.[0].toUpperCase();
    const failed=items.find(m=>m.id===id)??items.find(m=>detail.includes('Last active mod: '+m.name+'.'));
    search.value=failed?.id??'';
    list.scrollTop=0;
    render();
    search.focus();
  };
  return choice;
}
