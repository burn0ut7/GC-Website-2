import {$,el,link,compact,icon,get,actions,missionUrl,playbackUrl,runUrl} from './admin-ui.mjs';
import {inspect,iconLink} from './player-panels.mjs';

export const canManage=()=>fetch('/api/session-management/access',{cache:'no-store'}).then(r=>r.status===204).catch(()=>false);

export function deleteControl(server,id,name,startedAt,done){
  const session=name+' · '+new Date(startedAt*1000).toLocaleString();
  const button=compact('Delete play record '+session,'trash',null);
  button.classList.add('delete-session');
  let confirming=false;
  function reset(){
    confirming=false;
    button.classList.add('compact');button.classList.remove('confirm-delete');
    button.replaceChildren(icon('trash'));
    button.title='Delete play record '+session;
    button.setAttribute('aria-label',button.title);
  }
  button.onblur=reset;
  button.onkeydown=e=>{if(e.key==='Escape')reset();};
  button.onclick=async()=>{
    if(button.disabled)return;
    if(!confirming){
      button.focus({preventScroll:true});confirming=true;
      button.textContent='Confirm delete';
      button.classList.remove('compact');button.classList.add('confirm-delete');
      button.setAttribute('aria-label','Confirm delete '+session);
      button.title='Delete its timeline, player statistics and playback. The private source archive is retained.';
      return;
    }
    reset();button.disabled=true;
    try{
      const csrf=await get('/api/auth/csrf');
      const r=await fetch('/api/session-management/'+server+'/'+id,{method:'DELETE',headers:{'X-CSRF-TOKEN':csrf.token}});
      if(!r.ok)throw Error(r.status===403?'You no longer have permission to delete play records.':'Could not delete the play record ('+r.status+').');
      done();
    }catch(error){$('notice').textContent=error.message;}finally{button.disabled=false;}
  };
  return button;
}

async function edit(s,meta){
  const path=s.serverId+'/'+s.sessionId;
  try{
    const {sessionEditor}=await import('./session-editor.mjs');
    const view=el('div');
    inspect('Edit play record',view);
    sessionEditor(view,meta,s.editTag,{
      players:async()=>{
        const roster=[];let after=null;
        do{
          const page=await get('/api/session-data/missions/'+path+'/players'+(after?'?after='+encodeURIComponent(after):''));
          roster.push(...page.players);after=page.nextAfter;
        }while(after&&view.isConnected);
        return roster;
      },
      save:async change=>{
        const csrf=await get('/api/auth/csrf');
        const r=await fetch('/api/session-management/'+path,{method:'PUT',
          headers:{'Content-Type':'application/json','X-CSRF-TOKEN':csrf.token},body:JSON.stringify(change)});
        if(!r.ok)throw Error((await r.json().catch(()=>null))?.error||
          (r.status===403?'You no longer have permission to edit this play record.':'Could not save the play record ('+r.status+').'));
      },
      done:()=>{history.replaceState(null,'',location.pathname+location.search);location.reload();}
    });
  }catch(error){$('notice').textContent=error.message;}
}

export function reportActions(s,meta){
  const {serverId:server,sessionId:id}=s;
  const block=actions();block.id='playback';
  const recordings=s.summary?.recordingIds||[];
  if(recordings.length){
    const replay=recording=>playbackUrl({server,recording});
    const play=link('Play recording',replay(recordings[0]),'admin-button accent','play');
    if(recordings.length>1){
      const select=el('select');
      select.setAttribute('aria-label','Choose recording');
      recordings.forEach((id,i)=>select.add(new Option('Recording '+(i+1),id)));
      select.onchange=()=>{play.href=replay(select.value);};
      block.append(select);
    }
    block.append(play);
  }else{
    const control=compact('Playback unavailable','play',null);
    control.disabled=true;block.append(control);
  }
  if(s.catalogId)block.append(iconLink('View mission','map',missionUrl(s.catalogId)));
  if(s.aarThreadUrl&&/^https:\/\/discord\.com\/channels\//.test(s.aarThreadUrl))block.append(iconLink('Discord AAR thread','chat',s.aarThreadUrl));
  const perf=iconLink('Performance','activity',runUrl({server,session:id}));
  function showPerformance(){
    if(document.querySelector('.pages-panel a[href="/admin"]')){if(!block.contains(perf))block.append(perf);}
    else perf.remove();
  }
  showPerformance();document.addEventListener('gc-navigation',showPerformance);
  void canManage().then(allowed=>{
    if(!allowed)return;
    const editor=compact('Edit play record','edit',()=>edit(s,meta));
    block.append(editor,deleteControl(server,id,s.missionName||meta.missionName||'Mission',s.startedAt,()=>location.assign('/sessions')));
    if(location.hash==='#edit')editor.click();
  });
  return block;
}
