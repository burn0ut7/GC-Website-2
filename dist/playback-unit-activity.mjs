import {actorNameAt} from "./playback-model.mjs";
import {withLocation} from "./hit-locations.mjs";

export function unitActivity(displayTime,jump) {
  const panel=document.getElementById("unitCombat"),filter=document.getElementById("unitCombatKind");
  const list=document.getElementById("unitCombatEvents"),more=document.getElementById("unitCombatMore");
  let source,unit,index,rows=[],visible=0,locations;
  function addPage(){
    const end=Math.min(rows.length,visible+8);
    while(visible<end){
      const row=rows[visible++],d=row.data,incoming=d.entity===unit;
      const id=incoming?(row.type==="death"?d.killer:d.attacker):d.entity;
      const other=index.actors.get(id);
      const name=other?actorNameAt(index,other,row.timeMs):id;
      const label=row.type==="damage"?incoming?"Hit by":"Hit":incoming?name?"Killed by":"Died":"Killed";
      const button=document.createElement("button"),time=document.createElement("time"),text=document.createElement("span");
      time.textContent=displayTime(row.timeMs);
      text.textContent=withLocation([label,name].filter(Boolean).join(" "),row,index.hitLocations);
      button.className="event "+row.type;button.type="button";
      button.append(time,text);
      button.onclick=()=>jump(row,unit);
      list.append(button);
    }
    more.hidden=visible>=rows.length;
  }
  function draw(){
    const kind=filter.value;
    rows=source.filter(r=>kind==="outcomes"?r.type==="death":
      r.type==="damage"&&(r.data.entity===unit)===(kind==="received"));
    visible=0;list.replaceChildren();addPage();
    if(!rows.length)list.textContent="No matching events.";
  }
  filter.onchange=draw;more.onclick=addPage;
  let count=-1;
  return function update(model,id){
    const events=model?.combatByUnit.get(id);
    if(source===events&&unit===id&&index===model&&count===(events?.length??0)&&locations===model?.hitLocations)return;
    const reset=unit!==id||index!==model;
    index=model;unit=id;source=events;count=events?.length??0;locations=model?.hitLocations;
    panel.hidden=!count;
    if(!count){list.replaceChildren();rows=[];return;}
    if(reset)filter.value=events.some(r=>r.type==="death")?"outcomes":
      events.some(r=>r.data.entity!==id)?"dealt":"received";
    draw();
  };
}
