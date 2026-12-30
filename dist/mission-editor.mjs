import {missionTypes} from './mission-types.mjs?v=manual-1';

const fields=[
  ['name','Mission name','wide'],['author','Author'],['missionType','Mission type','select'],
  ['description','Description','long'],['minPlayers','Minimum players','number'],['maxPlayers','Maximum players','number'],
  ['map','Map'],['era','Era'],['startTime','Time of day'],
  ['tags','Tags','list'],['objectives','Objectives','list'],['assetTypes','Asset types','list']
];

function element(tag,text){
  const e=document.createElement(tag);
  if(text!=null)e.textContent=text;
  return e;
}

function checkbox(label,checked=false){
  const row=element('label'),check=element('input');
  check.type='checkbox';
  check.checked=checked;
  row.append(check,label);
  return {row,check};
}

export function editForm(state,form){
  const controls=[],plays=[];
  const grid=element('div');
  grid.className='edit-fields';
  for(const [key,title,kind] of fields){
    const box=element('div'),label=element('label',title);
    const list=kind==='list',long=kind==='long';
    const input=element(kind==='select'?'select':list||long?'textarea':'input');
    const value=state.fields[key];
    if(kind==='select'){
      if(!Object.hasOwn(missionTypes,value))input.add(new Option(value||'Unspecified',value||''));
      for(const [id,text] of Object.entries(missionTypes))input.add(new Option(text,id));
    }else if(kind==='number'){
      input.type='number';
      input.min=1;
      input.max=10000;
    }else if(!list)input.maxLength=long?20000:200;
    if(long||list)input.rows=long?5:3;
    if(long||kind==='wide'||key==='tags')box.className='edit-wide';
    input.required=key==='name';
    input.name=key;
    input.value=list?(value||[]).join('\n'):value??'';
    const original=input.value;
    label.append(input);
    box.append(label);
    const reset=checkbox('Use source value');
    if(state.overrides.includes(key)){
      reset.check.onchange=()=>{input.disabled=reset.check.checked;};
      box.append(reset.row);
    }
    if(key==='missionType')box.append(element('small','Broken blocks voting and launch.'));
    if(key==='tags')box.append(element('small','Enter one tag, objective or asset type per line. Factions and add-ons come from the mission.'));
    grid.append(box);
    controls.push({input,key,kind,original,reset:reset.check});
  }
  const history=element('details');
  history.append(element('summary','Playthroughs ('+state.plays.length+')'),
    element('p','Checked entries are removed from this mission’s history and totals. Uncheck to restore. Recordings and the original archive stay intact.'));
  for(const play of state.plays){
    const title=play.status==='prior'?play.credit+' earlier plays together · last known day':play.status+(play.credit?'':' · no credit');
    const {row,check}=checkbox('Remove · '+title+' · '+(play.date||'Date unknown'),play.removed);
    history.append(row);
    plays.push({play,check});
  }
  form.replaceChildren(grid,history);
  return ()=>{
    const data={version:state.version,changes:{},reset:[],remove:[],restore:[]};
    for(const {input,key,kind,original,reset} of controls){
      if(reset.checked)data.reset.push(key);
      else if(input.value!==original)data.changes[key]=kind==='list'?input.value.split('\n').map(s=>s.trim()).filter(Boolean):
        kind==='number'?(input.value?Number(input.value):null):input.value;
    }
    for(const {play,check} of plays){
      if(check.checked!==play.removed)data[check.checked?'remove':'restore'].push(play.key);
    }
    return data;
  };
}

export async function enableEditor(id){
  const base='/api/mission-editor/';
  const access=await fetch(base+'access',{cache:'no-store'}).catch(()=>null);
  if(access?.status!==204)return;
  const button=document.getElementById('editMission'),dialog=document.getElementById('missionEditor');
  const form=dialog.querySelector('form'),body=form.querySelector('.edit-body'),error=form.querySelector('[role=status]');
  const save=form.querySelector('[type=submit]'),cancel=form.querySelector('[type=button]');
  const url=base+encodeURIComponent(id);
  let read,saving=false;
  button.hidden=false;
  cancel.onclick=()=>dialog.close();
  dialog.oncancel=e=>{if(saving)e.preventDefault();};
  button.onclick=async()=>{
    body.textContent='Loading mission…';
    error.textContent='';
    save.disabled=true;
    button.disabled=true;
    dialog.showModal();
    try{
      const response=await fetch(url,{cache:'no-store'});
      if(!response.ok)throw Error();
      read=editForm(await response.json(),body);
      save.disabled=false;
      body.scrollTop=0;
    }catch{body.textContent='Unable to load the editor. Check your Discord Staff access and try again.';}
    finally{button.disabled=false;}
  };
  form.onsubmit=async e=>{
    e.preventDefault();
    if(save.disabled)return;
    const data=read();
    if(!Object.keys(data.changes).length && !data.reset.length && !data.remove.length && !data.restore.length){
      error.textContent='No changes to save.';
      return;
    }
    saving=save.disabled=cancel.disabled=true;
    body.inert=true;
    error.textContent='Saving…';
    try{
      const {token}=await (await fetch('/api/auth/csrf',{cache:'no-store'})).json();
      const response=await fetch(url,{method:'POST',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':token},body:JSON.stringify(data)});
      if(response.status===204){location.reload();return;}
      error.textContent=(await response.json().catch(()=>null))?.error||'Could not save. Check your Discord Staff access and try again.';
    }catch{error.textContent='Could not confirm the save. Check your connection and reopen the editor.';}
    saving=save.disabled=cancel.disabled=body.inert=false;
  };
}
