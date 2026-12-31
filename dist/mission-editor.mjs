import {missionTypes} from './mission-types.mjs?v=manual-1';

const fields=[
  ['name','Mission name'],['author','Author'],['missionType','Mission type','select'],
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
  const targets={name:'#missionName',author:'#missionAuthor',missionType:'#missionType',map:'#missionMap',
    minPlayers:'#missionCapacity',maxPlayers:'#missionCapacity',description:'#description'};
  const extras=element('div');
  extras.className='inline-extras';
  form.append(extras);
  const displayed=form.querySelector('#missionName').textContent;
  const prefix=displayed && state.fields.name.endsWith(displayed)?state.fields.name.slice(0,-displayed.length):'';
  for(const [key,title,kind] of fields){
    const box=element('span'),label=element('label',title);
    box.className='inline-field edit-'+key;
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
    if(key==='name')input.maxLength=Math.max(1,200-prefix.length);
    if(key==='name' && prefix)label.title='Preserves the source prefix '+prefix;
    input.required=key==='name';
    input.name=key;
    input.value=key==='name'?value.slice(prefix.length):list?(value||[]).join('\n'):value??'';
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
    if(targets[key])form.querySelector(targets[key]).before(box);
    else extras.append(box);
    controls.push({input,key,kind,original,reset:reset.check});
  }
  const history=document.getElementById('editPlays');
  history.replaceChildren(element('h2','Playthroughs ('+state.plays.length+')'),
    element('p','Checked entries are removed from this mission’s history and totals. Uncheck to restore. Recordings and the original archive stay intact.'));
  for(const play of state.plays){
    const title=play.status==='prior'?play.credit+' earlier plays together · last known day':play.status+(play.credit?'':' · no credit');
    const {row,check}=checkbox('Remove · '+title+' · '+(play.date||'Date unknown'),play.removed);
    check.setAttribute('form',form.id);
    history.append(row);
    plays.push({play,check});
  }
  const actions=element('div');
  actions.className='mission-actions';
  for(const button of form.querySelectorAll('.cancel-edit,[type=submit]')){
    const copy=button.cloneNode(true);
    copy.setAttribute('form',form.id);
    copy.hidden=false;
    actions.append(copy);
  }
  if(plays.length)history.append(actions);
  return ()=>{
    const data={version:state.version,changes:{},reset:[],remove:[],restore:[]};
    for(const {input,key,kind,original,reset} of controls){
      if(reset.checked)data.reset.push(key);
      else if(input.value!==original)data.changes[key]=kind==='list'?input.value.split('\n').map(s=>s.trim()).filter(Boolean):
        kind==='number'?(input.value?Number(input.value):null):key==='name'?prefix+input.value.trim():input.value;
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
  const byId=id=>document.getElementById(id);
  const button=byId('editMission'),form=byId('missionEditor'),history=byId('editPlays'),error=byId('editMessage');
  const save=form.querySelector('[type=submit]'),cancel=form.querySelector('.cancel-edit');
  const url=base+encodeURIComponent(id);
  let read,saving=false,state;
  button.hidden=false;
  async function load(){
    button.disabled=true;
    try{
      const response=await fetch(url,{cache:'no-store'});
      if(!response.ok)throw Error();
      state=await response.json();
      error.textContent='';
    }catch{error.textContent='Unable to load editing controls. Click Edit mission to retry.';}
    finally{button.disabled=false;}
  }
  function start(key){
    if(read || !state)return;
    read=editForm(state,form);
    form.classList.add('editing');
    error.textContent='';
    save.hidden=cancel.hidden=history.hidden=false;
    const input=form.elements.namedItem(key);
    input.focus({preventScroll:true});
    if(input.type==='text'||input.type==='textarea')input.select();
  }
  function discard(){
    if(!read || saving)return;
    form.querySelectorAll('.inline-field,.inline-extras').forEach(e=>e.remove());
    form.classList.remove('editing');
    save.hidden=cancel.hidden=history.hidden=true;
    history.replaceChildren();
    error.textContent='';
    read=null;
    quick.value=state.fields.missionType||'';
    button.focus({preventScroll:true});
  }
  const quick=element('select');
  quick.className='quick-type';
  quick.setAttribute('aria-label','Change mission type');
  quick.onchange=()=>{
    start('missionType');
    form.elements.namedItem('missionType').value=quick.value;
  };
  function shortcuts(){
    const type=state.fields.missionType;
    if(!Object.hasOwn(missionTypes,type))quick.add(new Option(type||'Set type',type||''));
    for(const [id,label] of Object.entries(missionTypes))quick.add(new Option(label,id));
    quick.value=type||'';
    byId('missionType').replaceChildren(quick);
    for(const [id,key] of Object.entries({missionName:'name',missionAuthor:'author',missionMap:'map',
        missionCapacity:'minPlayers',description:'description',tags:'tags'})){
      const target=byId(id);
      target.title='Double-click to edit';
      target.classList.add('editable-value');
      target.ondblclick=event=>{
        const label=event.target.textContent;
        const category=key==='tags' && ['objectives','assetTypes','tags'].find(k=>state.fields[k]?.includes(label));
        start(category||key);
      };
    }
  }
  cancel.onclick=discard;
  history.onclick=e=>{if(e.target.closest('.cancel-edit'))discard();};
  for(const area of [form,history])area.addEventListener('keydown',e=>{
    if(e.key==='Escape' && e.target.tagName!=='SELECT')discard();
  });
  button.onclick=async()=>{
    if(!state){await load();if(state)shortcuts();}
    start('name');
  };
  await load();
  if(state){
    shortcuts();
    if(new URLSearchParams(globalThis.location?.search).get('edit')==='1')start('name');
  }
  form.onsubmit=async e=>{
    e.preventDefault();
    if(!read || saving)return;
    const data=read();
    if(data.changes.name!==undefined && !form.elements.namedItem('name').value.trim()){
      error.textContent='Enter a mission name.';
      form.elements.namedItem('name').focus();
      return;
    }
    if(!Object.keys(data.changes).length && !data.reset.length && !data.remove.length && !data.restore.length){
      error.textContent='No changes to save.';
      return;
    }
    saving=save.disabled=cancel.disabled=true;
    form.inert=history.inert=true;
    error.textContent='Saving…';
    try{
      const {token}=await (await fetch('/api/auth/csrf',{cache:'no-store'})).json();
      const response=await fetch(url,{method:'POST',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':token},body:JSON.stringify(data)});
      if(response.status===204){location.reload();return;}
      if(response.status===409)error.textContent='This mission changed. Refresh the page before editing again.';
      else error.textContent=(await response.json().catch(()=>null))?.error||'Could not save. Check your Discord Staff access and try again.';
    }catch{error.textContent='Could not confirm the save. Check your connection and refresh the page.';}
    saving=save.disabled=cancel.disabled=form.inert=history.inert=false;
    error.scrollIntoView?.({block:'nearest'});
  };
}
