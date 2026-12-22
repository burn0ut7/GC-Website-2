import {workshopIds} from './manual-mission.mjs?v=1';

export const examples=[
  {name:'Prop Hunt',modIds:['BC87355FAD000001'],maps:[
    {label:'Arland',scenarioId:'{BC87355FAD177001}Missions/PropHunt_Arland.conf'},
    {label:'Everon',scenarioId:'{0E4F0A972D1C7BA0}Missions/PropHunt_Everon.conf'}]},
  {name:'Trouble in Terrorist Town',modIds:['688E90950BB8FB38'],maps:[
    {label:'Everon',scenarioId:'{9998B6C2B2224378}Missions/TTT_Everon.conf'}]}
];

export function modeEditor(form,get,post){
  const $=id=>document.getElementById(id),fields=form.elements;
  const kind=$('entryKind'),pack=$('modePack'),template=$('modeTemplate'),extra=$('extraMaps');
  let editing=null;
  const active=()=>kind.value==='mode';
  function display(){
    $('modeFields').hidden=!active();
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
    kind.value='mode';display();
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
    pack.value=profile.defaultPack;
  }
  template.onchange=()=>{
    const item=examples[template.value];
    if(item)fill({...item,maxPlayers:128,profile:{maps:item.maps,defaultPack:'mission',seeder:true}});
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
      $('packName').value=$('packMods').value='';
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
    form.reset();extra.replaceChildren();editing=null;display();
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
  return {read,edit,reset,async importConfig(raw){
    let config;
    try{config=JSON.parse(raw);}catch{return false;}
    if(config?.format==='gc-mode-1'){await loaded;fill(config);return true;}
    const camera=(config?.game??config)?.gameProperties?.disableThirdPerson;
    if(active())$('camera').value=typeof camera==='boolean'?String(camera):'';
    return false;
  }};
}
