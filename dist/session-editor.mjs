import {factionName} from './faction-name.mjs';

function element(tag,text){
  const node=document.createElement(tag);
  if(text!=null)node.textContent=text;
  return node;
}
function button(text,action){
  const b=element('button',text);b.type='button';b.onclick=action;return b;
}
function field(text,control){
  const label=element('label',text);label.append(control);return label;
}
function input(list,value=''){
  const control=element('input');control.setAttribute('list',list);control.value=value;return control;
}

export function sessionEditor(view,meta,editTag,{players,save,done}){
  const form=element('form');form.className='session-edit-form';view.append(form);
  const outcome=element('select');
  for(const [value,text] of Object.entries({unknown:'Unrecorded',victory:'Victory',draw:'Draw',defeat:'Defeat',failed:'Mission failed',complete:'Mission complete'}))
    outcome.add(new Option(text,value));
  outcome.value=meta.winningFactions?.length?'victory':meta.outcome==='failure'?'failed':meta.outcome||'unknown';
  if(!outcome.value)outcome.value='unknown';
  const initialOutcome=outcome.value;
  const grade=element('select');
  for(const [value,text] of [['decisive','Decisive'],['normal','Normal'],['pyrrhic','Pyrrhic']])
    grade.add(new Option(text,value));
  grade.value=meta.outcomeLabel?.startsWith('Decisive ')?'decisive':meta.outcomeLabel?.startsWith('Pyrrhic ')?'pyrrhic':'normal';
  const initialGrade=grade.value, gradeField=field('Result grade',grade);
  form.append(field('Outcome',outcome),gradeField);

  const teams=element('datalist');teams.id='edit-session-teams';
  const names=new Map(),options=new Map();
  function addTeam(key,name){
    if(!key||names.has(key))return;
    const display=factionName(name,key);
    const label=display===key?key:display+' ('+key+')';
    names.set(key,label);options.set(label,key);teams.append(new Option(label,label));
  }
  for(const f of meta.factions||[])addTeam(f.key,f.name);
  for(const key of [...meta.winningFactions||[],...meta.resultFactions||[]])addTeam(key);
  for(const c of meta.commanders||[])addTeam(c.faction,c.factionName);
  const teamValue=control=>options.get(control.value.trim())||control.value.trim();
  const winners=element('fieldset'),winnerRows=element('div');
  winners.append(element('legend','Winning teams'),winnerRows,button('Add winning team',()=>addWinner('').focus()));
  function addWinner(key){
    const row=element('div'),team=input(teams.id,names.get(key)||key);row.className='session-edit-row';
    row.append(field('Team',team),button('Remove',()=>row.remove()));winnerRows.append(row);return team;
  }
  for(const key of meta.winningFactions||[])addWinner(key);
  function updateOutcome(){
    gradeField.hidden=!['victory','defeat'].includes(outcome.value);
    winners.hidden=winners.disabled=outcome.value!=='victory';
    if(!winners.hidden&&!winnerRows.children.length)addWinner('');
  }
  outcome.onchange=updateOutcome;updateOutcome();form.append(winners,teams);

  const people=element('datalist');people.id='edit-session-players';
  const playersByLabel=new Map(),labelsById=new Map();
  function addPlayer(identity,name){
    if(!identity||labelsById.has(identity))return;
    const label=(name||identity)+' ('+identity+')';
    playersByLabel.set(label,{identity,name:name||identity});labelsById.set(identity,label);
    people.append(new Option(label,label));
  }
  const initial=meta.commanders||[];
  for(const c of initial)addPlayer(c.identity,c.name);
  const leadership=element('fieldset'),leaderRows=element('div'),entries=new Map();
  leadership.append(element('legend','Commanding officers'),leaderRows,button('Add commander',()=>addCommander({},null).focus()));
  function addCommander(c,originalIndex){
    const row=element('div');row.className='session-edit-row';
    const player=input(people.id,labelsById.get(c.identity)||c.name||''),team=input(teams.id,names.get(c.faction)||'');
    player.required=true;team.placeholder='Mission-wide';
    row.append(field('Player or name',player),field('Team',team),button('Remove',()=>{row.remove();entries.delete(row);}));
    leaderRows.append(row);
    entries.set(row,()=>{
      const value=player.value.trim();
      const selected=playersByLabel.get(value);
      return {originalIndex,name:selected?.name||value,identity:selected?.identity||null,faction:teamValue(team)||null};
    });
    return player;
  }
  initial.forEach(addCommander);form.append(leadership,people);
  const commanderValues=()=>Array.from(entries.values(),read=>read());
  const originalCommanders=JSON.stringify(commanderValues());
  const feedback=element('p');feedback.setAttribute('role','status');
  const rosterStatus=element('small','Loading mission roster…');leadership.append(rosterStatus);
  void players().then(roster=>{
    for(const p of roster){
      addPlayer(p.identity,p.name);
      for(const a of p.details?.assignments||[])addTeam(a.faction,a.factionName);
    }
    rosterStatus.textContent='Choose a recorded player or enter a name.';
  }).catch(()=>{rosterStatus.textContent='Player list unavailable. You can enter a name.';});
  const submit=element('button','Save changes');submit.type='submit';form.append(feedback,submit);
  form.onsubmit=async e=>{
    e.preventDefault();if(submit.disabled)return;
    const keys=outcome.value==='victory'?[...winnerRows.querySelectorAll('input')].map(teamValue).filter(Boolean):[];
    const resultChanged=outcome.value!==initialOutcome||(!gradeField.hidden&&grade.value!==initialGrade)||JSON.stringify(keys)!==JSON.stringify(meta.winningFactions||[]);
    if(resultChanged&&outcome.value==='victory'&&(!keys.length||new Set(keys).size!==keys.length)){
      feedback.textContent='Enter each winning team once.';return;
    }
    const edit={editTag};
    if(resultChanged){
      edit.outcome=outcome.value;edit.winningFactions=keys;
      if(!gradeField.hidden)edit.grade=grade.value;
    }
    const commanders=commanderValues();
    if(JSON.stringify(commanders)!==originalCommanders)edit.commanders=commanders;
    if(Object.keys(edit).length===1){feedback.textContent='No changes to save.';return;}
    submit.disabled=true;feedback.textContent='Saving…';
    try{await save(edit);done();}catch(error){feedback.textContent=error.message;submit.disabled=false;}
  };
}
