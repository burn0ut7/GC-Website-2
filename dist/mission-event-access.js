export async function showMissionEvents(missionId) {
  const section = document.getElementById('mission-events');
  const list = document.getElementById('mission-event-list');
  const message = document.getElementById('mission-event-status');
  try {
    const response=await fetch('/api/events',{cache:'no-store'});
    if (!response.ok) throw Error('Event reservations unavailable.');
    const {events,canManage}=await response.json();
    const rows=events.filter(e=>e.slotSettings?.missionId===missionId && Date.parse(e.endsAt)>Date.now());
    list.replaceChildren();
    section.hidden=!rows.length;
    for(const event of rows) {
      const row=document.createElement('p');
      const link=document.createElement('a');
      link.href='/events/'+event.id;
      link.textContent=event.title;
      const settings=event.slotSettings;
      const open=settings.gate==='open' || (settings.gate==='scheduled' && Date.parse(settings.unlockAt)<=Date.now());
      const status=open?'Open':settings.gate==='scheduled'?'Opens '+new Date(settings.unlockAt).toLocaleString():'Locked';
      row.append(link,' · '+status+' ');
      if(canManage) {
        const button=document.createElement('button');
        button.type='button';
        button.textContent=open?'Lock reservations':'Open reservations';
        button.onclick=async()=>{
          button.disabled=true;
          try {
            const csrf=await fetch('/api/auth/csrf');
            if(!csrf.ok) throw Error('Sign in again to change reservations.');
            const saved=await fetch('/api/events/'+event.id,{method:'PUT',headers:{
              'Content-Type':'application/json','X-CSRF-TOKEN':(await csrf.json()).token},
              body:JSON.stringify({...event,slotSettings:{...settings,gate:open?'locked':'open',unlockAt:null}})});
            if(!saved.ok) throw Error((await saved.json().catch(()=>({}))).error || 'Could not change reservations.');
            message.textContent='';
          } catch(error) {message.textContent=error.message;}
          await showMissionEvents(missionId);
        };
        const edit=document.createElement('a');
        edit.href='/events/'+event.id+'#edit';
        edit.textContent='Edit unlock time';
        row.append(button,' · ',edit);
      }
      list.append(row);
    }
  } catch(error) {section.hidden=false;message.textContent=error.message;}
}
