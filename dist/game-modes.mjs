import {workshopIds} from './manual-mission.mjs?v=1';

export const examples=[
  {name:'Prop Hunt',modIds:['BC87355FAD000001'],maps:[
    {label:'Arland',scenarioId:'{BC87355FAD177001}Missions/PropHunt_Arland.conf'},
    {label:'Everon',scenarioId:'{0E4F0A972D1C7BA0}Missions/PropHunt_Everon.conf'}]},
  {name:'Trouble in Terrorist Town',modIds:['688E90950BB8FB38'],maps:[
    {label:'Everon',scenarioId:'{9998B6C2B2224378}Missions/TTT_Everon.conf'}]}
];

export function workshopMode(data){
  const [id]=workshopIds([data.id]);
  const seen=new Set(),maps=[];
  for(const row of data.revision.scenarios){
    if(row?.ownerId && String(row.ownerId).toUpperCase()!==id)continue;
    const scenarioId=typeof row?.gameId==='string'?row.gameId.trim():'';
    if(!/^\{[0-9A-F]{16}\}.+\.conf$/i.test(scenarioId))continue;
    const guid=scenarioId.slice(0,18).toUpperCase();
    if(seen.has(guid))continue;
    seen.add(guid);
    maps.push({label:(String(row.name??'').trim()||scenarioId.split('/').pop()).slice(0,80),scenarioId});
  }
  if(!maps.length)throw Error('This mod does not list any playable scenarios.');
  return {id,name:String(data.name||id).slice(0,128),maps};
}

export function workshopId(value){
  const match=value.trim().match(/^(?:https?:\/\/reforger\.armaplatform\.com\/workshop\/)?([0-9a-f]{16})(?:[-/?#].*)?$/i);
  if(!match)throw Error('Enter a 16-character Workshop ID or a Reforger Workshop link.');
  return match[1].toUpperCase();
}

export function modeEditor(form,get,post){
  const $=id=>document.getElementById(id),fields=form.elements;
  const kind=$('entryKind'),pack=$('modePack'),template=$('modeTemplate'),extra=$('extraMaps');
  let editing=null,owner=null;
  const picker=$('workshopMode'),choices=$('workshopMaps'),use=$('useMode'),status=$('modeStatus');
  const inventory=new Map();
  const installed=new Map(),redraw=[];
  let loading=false,loadedInventory=false,lookupGeneration=0;
  function modList(details,field){
    const search=document.createElement('input'),rows=document.createElement('div');
    search.type='search';search.placeholder='Search by name or ID';search.setAttribute('aria-label',search.placeholder);
    rows.className='server-mods';details.append(search,rows);
    function render(){
      if(!details.open)return;
      const query=search.value.toLowerCase().trim();
      let selected;
      try{selected=new Set(workshopIds(field.value));}
      catch(e){rows.textContent=e.message;return;}
      rows.replaceChildren();
      const options=new Map(installed);
      for(const id of selected)if(!options.has(id))options.set(id,id);
      for(const [id,name] of [...options].sort((a,b)=>a[1].localeCompare(b[1]))){
        if(!(name+' '+id).toLowerCase().includes(query))continue;
        const label=document.createElement('label'),box=document.createElement('input');
        box.type='checkbox';box.checked=selected.has(id);
        box.onchange=()=>{
          if(box.checked)selected.add(id);else selected.delete(id);
          field.value=[...selected].join('\n');
        };
        label.append(box,name===id?id:name+' · '+id);rows.append(label);
      }
      if(!rows.children.length)rows.textContent=loading?'Loading mods…':'No matching mods. You can also paste IDs above.';
    }
    details.ontoggle=()=>{if(details.open){void loadInventory();render();}};
    search.oninput=field.oninput=render;redraw.push(render);
  }
  modList($('requiredPicker'),fields.mods);
  modList($('packPicker'),$('packMods'));
  function addChoice(item){
    const name=item.name+' · '+item.maps.length+' map'+(item.maps.length===1?'':'s')+' · '+item.id;
    const existing=[...picker.options].find(option=>option.value===item.id);
    if(existing)existing.textContent=name;
    else picker.add(new Option(name,item.id));
    inventory.set(item.id,item);
  }
  async function loadInventory(){
    if(loading || loadedInventory)return;
    loading=true;status.textContent='Reading installed Workshop scenarios…';
    try{
      const {modes=[],installed:mods={}}=await get('/api/mission-launch/workshop-modes');
      for(const [id,name] of Object.entries(mods))installed.set(id,name);
      loadedInventory=modes.length>0||installed.size>0;
      for(const item of modes.sort((a,b)=>a.name.localeCompare(b.name))){
        if(inventory.has(item.id))continue;
        addChoice(item);
      }
      for(const [id,name] of [...installed].sort((a,b)=>a[1].localeCompare(b[1]))){
        if(!inventory.has(id))picker.add(new Option(name+' · '+id,id));
      }
      if(!picker.value)status.textContent=installed.size?'Select a mod to see its scenarios, or look up another by ID.':'Paste a Workshop ID or import ServerData.json.';
    }catch{status.textContent='Installed scenarios unavailable. Import ServerData.json or enter the scenario manually.';}
    finally{loading=false;redraw.forEach(render=>render());}
  }
  function showMaps(){
    const item=inventory.get(picker.value);
    choices.replaceChildren();use.hidden=!item;status.textContent='';
    if(!item)return;
    for(const [i,map] of item.maps.entries()){
      const label=document.createElement('label'),box=document.createElement('input');
      box.type='checkbox';box.value=String(i);box.checked=item.maps.length<=32||i===0;
      label.title=map.scenarioId;label.append(box,map.label);choices.append(label);
    }
    status.textContent='Choose up to 32 scenarios. The first selected map is the default.';
  }
  picker.onchange=()=>{
    lookupGeneration++;
    if(!picker.value||inventory.has(picker.value)){showMaps();return;}
    return findMode(picker.value);
  };
  const lookup=$('lookupId');
  $('lookupMode').onclick=()=>findMode(lookup.value);
  async function findMode(value){
    const generation=++lookupGeneration;
    choices.replaceChildren();use.hidden=true;
    try{
      const id=workshopId(value);
      picker.value=id;status.textContent='Looking up Workshop scenarios…';
      const item=inventory.get(id)??await get('/api/mission-launch/workshop-modes/'+id);
      if(generation!==lookupGeneration)return;
      installed.set(id,item.name);redraw.forEach(render=>render());
      if(!item.maps.length){
        status.textContent=item.name+' has no published scenarios. Choose a playable scenario from another mod and select this mod under Choose mods from the server.';
        return;
      }
      addChoice(item);picker.value=id;showMaps();
    }catch(e){
      if(generation===lookupGeneration)status.textContent=e.status?'Workshop lookup failed. Check the ID or import ServerData.json.':e.message;
    }
  }
  lookup.onkeydown=event=>{if(event.key==='Enter'){event.preventDefault();$('lookupMode').click();}};
  use.onclick=()=>{
    const item=inventory.get(picker.value);
    const maps=[...choices.querySelectorAll('input:checked')].map(box=>item.maps[Number(box.value)]);
    if(!maps.length||maps.length>32){status.textContent='Select 1–32 scenarios.';return;}
    template.value='';
    try{
      const ids=workshopIds(fields.mods.value).filter(id=>id!==owner);
      fill({name:item.name,modIds:[...new Set([item.id,...ids])],profile:{maps,defaultPack:pack.value||'mission',
        seeder:$('isSeeder').checked,description:$('modeDescription').value,incompatible:workshopIds($('blockedMods').value),
        disableThirdPerson:$('camera').value===''?null:$('camera').value==='true'},maxPlayers:fields.maxPlayers.value,
        missionType:fields.missionType.value});
      owner=item.id;
    }catch(e){status.textContent=e.message;return;}
    status.textContent='Added '+maps.length+' scenarios and the required mod. Review the fields and save.';
    fields.namedItem('name').focus();
  };
  const active=()=>kind.value==='mode';
  function display(){
    $('modeFields').hidden=!active();
    $('workshopPicker').hidden=!!editing;
    use.textContent=active()?'Use selected scenarios':'Use as game mode';
    if(!editing)void loadInventory();
    $('templateRow').hidden=!active()||!!editing;
    $('manualTitle').textContent=editing?'Edit game mode':active()?'Add game mode':'Add manual mission';
    fields.maxPlayers.max=active()?128:10000;
    fields.scenarioId.readOnly=!!editing;
    kind.disabled=!!editing;
    $('importMission').hidden=!!editing;
  }
  kind.onchange=display;
  function addMap(map={}){
    const group=document.createElement('fieldset');
    for(const [title,key] of [['Map name','label'],['Scenario ID','scenarioId']]){
      const label=document.createElement('label'),input=document.createElement('input');
      input.value=map[key]??'';input.maxLength=key==='label'?80:512;
      label.append(title,input);group.append(label);
    }
    const remove=document.createElement('button');remove.type='button';remove.textContent='Remove map';
    remove.onclick=()=>group.remove();group.append(remove);extra.append(group);
  }
  $('addMap').onclick=()=>addMap();
  for(const [index,item] of examples.entries())template.add(new Option(item.name,String(index)));
  function fill({name,modIds,missionType,maxPlayers,profile}){
    if(!Array.isArray(profile?.maps)||!profile.maps.length||profile.maps.length>32)throw Error('Check the profile maps.');
    if(![...pack.options].some(o=>o.value===profile.defaultPack))throw Error('The default pack is unavailable. Create it first or use mission only.');
    owner=null;kind.value='mode';display();
    fields.namedItem('name').value=name??'';
    fields.mods.value=workshopIds(modIds).join('\n');
    fields.missionType.value=missionType??'';
    fields.maxPlayers.value=maxPlayers??'';
    fields.scenarioId.value=profile.maps[0].scenarioId;
    $('primaryMap').value=profile.maps[0].label;
    extra.replaceChildren();profile.maps.slice(1).forEach(addMap);
    $('modeDescription').value=profile.description??'';
    $('isSeeder').checked=!!profile.seeder;
    $('blockedMods').value=workshopIds(profile.incompatible??[]).join('\n');
    $('camera').value=String(profile.disableThirdPerson??'');
    pack.value=profile.defaultPack;redraw.forEach(render=>render());
  }
  template.onchange=()=>{
    const item=examples[template.value];
    if(item){
      picker.value='';showMaps();
      fill({...item,maxPlayers:128,profile:{maps:item.maps,defaultPack:'mission',seeder:true}});
      owner=item.modIds[0];
    }
    else {form.reset();kind.value='mode';extra.replaceChildren();display();}
  };
  const endpoint='/api/mission-launch/packs';
  const loaded=get(endpoint).then(packs=>{
    for(const [id,p] of Object.entries(packs))pack.add(new Option(p.label,id));
  }).catch(()=>{$('packStatus').textContent='Shared packs unavailable. Reopen the page to retry.';});
  $('saveShared').onclick=async()=>{
    const status=$('packStatus'),button=$('saveShared');
    button.disabled=true;
    try{
      const label=$('packName').value.trim(),modIds=workshopIds($('packMods').value);
      const id=await post(endpoint,{label,modIds});
      pack.add(new Option(label,id));pack.value=id;
      $('packName').value=$('packMods').value='';redraw.forEach(render=>render());
      status.textContent='Shared pack saved and selected.';
    }catch(e){status.textContent=e.message;}
    finally{button.disabled=false;}
  };
  function read(){
    const {name,scenarioId,mods,missionType,maxPlayers}=Object.fromEntries(new FormData(form));
    const input={name,scenarioId,modIds:workshopIds(mods),missionType,maxPlayers:maxPlayers?Number(maxPlayers):null};
    if(active()){
      const maps=[{label:$('primaryMap').value,scenarioId}];
      for(const group of extra.children){
        const [label,id]=group.querySelectorAll('input');
        maps.push({label:label.value,scenarioId:id.value});
      }
      const camera=$('camera').value;
      input.profile={maps,defaultPack:pack.value,incompatible:workshopIds($('blockedMods').value),
        seeder:$('isSeeder').checked,description:$('modeDescription').value,disableThirdPerson:camera?camera==='true':null};
      if(editing)Object.assign(input,editing);
    }
    if(active()&&owner&&!input.modIds.includes(owner))throw Error('Keep the Workshop mod that provides these scenarios: '+owner);
    return input;
  }
  $('exportMode').onclick=()=>{
    try{
      const {editId,revision,...input}=read();
      const link=document.createElement('a');
      link.href=URL.createObjectURL(new Blob([JSON.stringify({format:'gc-mode-1',...input},null,2)],{type:'application/json'}));
      link.download='game-mode.json';link.click();setTimeout(()=>URL.revokeObjectURL(link.href),1000);
    }catch(e){$('manualError').textContent=e.message;}
  };
  function reset(){
    owner=null;lookupGeneration++;form.reset();extra.replaceChildren();editing=null;showMaps();display();redraw.forEach(render=>render());
    $('manualError').textContent=$('packStatus').textContent='';
  }
  async function edit(mission){
    await loaded;
    const menu=await get('/api/mission-launch/'+mission.id+'/mods');
    if(!menu.profile)throw Error('Refresh to load the current profile.');
    reset();
    editing={editId:mission.id,revision:menu.revision};
    fill({name:mission.name,missionType:mission.metadata.missionType,maxPlayers:menu.profile.playerLimit,
      modIds:menu.roots,profile:menu.profile});
  }
  return {read,edit,reset,startMode(){kind.value='mode';display();},async importConfig(raw){
    let config;
    try{config=JSON.parse(raw.trim());}catch{return false;}
    owner=null;
    if(Array.isArray(config?.revision?.scenarios)){
      const item=workshopMode(config);
      kind.value='mode';display();
      lookupGeneration++;addChoice(item);picker.value=item.id;showMaps();
      return true;
    }
    if(config?.format==='gc-mode-1'){await loaded;fill(config);return true;}
    const camera=(config?.game??config)?.gameProperties?.disableThirdPerson;
    if(active())$('camera').value=typeof camera==='boolean'?String(camera):'';
    return false;
  }};
}
