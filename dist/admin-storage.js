import {administrator,$,el,icon,facts,get,link,admin,actions,root,surface,title,table,note,query,time,num,stack} from './admin-ui.mjs';

export async function tools(work,signal){
  work.replaceChildren($('systemTools').content.cloneNode(true));
  const list=work.querySelector('.tool-list');
  if(!administrator()){
    for(const a of list.querySelectorAll('a:not(#intakeIssues):not([href="/missions/archive"])'))a.remove();
    work.querySelector('.surface').remove();
  }
  $('intakeIssues').href=admin('issues');
  for(const anchor of work.querySelectorAll('[data-icon]')){
    anchor.prepend(icon(anchor.dataset.icon));
    if(list.contains(anchor))anchor.append(icon('next'));
  }
  if(!administrator())return;
  const status=$('storageStatus');
  try{
    const data=await get('/api/admin/storage',signal);
    if(signal.aborted)return;
    status.textContent=[data.status,data.host&&[data.host,data.port].filter(Boolean).join(':'),data.database].filter(Boolean).join(' · ');
    const rows=[['Database',data.directory],['Backups',data.backups],['Capture archive',data.archive],
      ['Playback maps',data.maps],['Sign-in keys',data.keys]];
    $('storageLocations').replaceChildren(...facts(rows).children);
  }catch(error){if(!signal.aborted)status.textContent=error.message;}
}

export async function issues(work,signal,params){
  const days=$('days').value,offset=Number(params.get('offset'))||0;
  const data=await get(root+'issues?'+query({days,offset}),signal);
  if(signal.aborted)return;
  const section=surface(table('Failed and rejected batches',[
    {label:'Received',cell:r=>time(r.received)},
    {label:'Dataset',cell:r=>stack(administrator()?link(r.stream+' · revision '+r.revision,'/admin/data?'+query({stream:r.stream,server:r.server,id:r.id}),'strong'):r.stream+' · revision '+r.revision,r.id)},
    {label:'Status',cell:r=>note(r.status,'bad')},
    {label:'Error',cell:r=>r.code},
    {label:'Size',cls:'numeric',cell:r=>num(r.bytes/1024,1)+' KB'},
    {label:'',cell:r=>{
      if(!administrator())return '';
      const download=link('File','/api/admin/explorer/'+r.server+'/'+r.stream+'/'+r.id+'/batches/'+r.revision,'text-link','download');
      download.download='';return download;
    }}
  ],data.rows,{noRows:'No failed or rejected batches in this period.'}));
  if(data.next!=null||offset)section.append(actions(
    offset?link('Previous',admin('issues',{offset:Math.max(0,offset-40)}),'admin-button'):null,
    data.next!=null?link('Next',admin('issues',{offset:data.next}),'admin-button'):null));
  work.replaceChildren(title('Failed and rejected batches',administrator()?link('Server data','/admin/data','text-link','data'):null),section);
}
