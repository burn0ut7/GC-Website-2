import {canWrite,memberView,$,el,link,button,query,actions,title,surface,muted,note,stack,num,time,facts,table,search,select,field,compact,
  root,admin,runUrl,missionUrl,playerUrl,accountUrl,get,write,dash} from './admin-ui.mjs';

const views={
  accounts:{name:'Accounts',search:'Name, Discord, Steam or player ID',filters:[['','All accounts'],['active','Active'],['hidden','Hidden'],['banned','Banned'],['removed','Removed']]},
  media:{name:'Media',search:'Title, creator, mission or provider',filters:[['','All media'],['visible','Visible'],['hidden','Hidden'],['removed','Removed'],['unavailable','Unavailable']]},
  activity:{name:'Activity',search:'Person, action, target or reason',filters:[['','All activity'],['accounts','Accounts'],['players','Player records'],['media','Media'],['game','In game'],['sessions','Session changes'],['missions','Mission edits'],['launches','Launches']]}
};
const labels={'reset-name':'Reset name','sign-out':'Sign out everywhere',hide:'Hide',restore:'Restore',ban:'Block sign-in',remove:'Remove',
  caption:'Edit caption',tag:'Link mission',unlink:'Unlink mission',note:'Private player note',warning:'Record warning'};
const status=key=>note(key,['banned','removed'].includes(key)?'bad':['active','visible'].includes(key)?'ok':'');
const mediaUrl=id=>'/media?'+query({post:id});
const nameOfAction=action=>Object.hasOwn(labels,action)?labels[action]:action;
function options(view,r){
  const choices=[];
  const staffReview=view==='media'&&document.querySelector('main.admin')?.dataset.access==='read';
  if(!canWrite()&&!staffReview)return choices;
  if(view==='accounts'){
    if(r.status==='active')choices.push(['hide','Hide account','Hide public listings. Website sign-in stays available.']);
    if(r.status!=='active'||r.reset)choices.push(['restore','Restore account','Restore website access, visibility and the Discord display name.']);
    if(r.status==='active'||r.status==='hidden'){
      if(!r.reset)choices.push(['reset-name','Reset name','Replace the display name with a neutral member ID.']);
      choices.push(['sign-out','Sign out everywhere','End current website sessions. The member can sign in again.']);
      choices.push(['ban','Block website sign-in','End website sessions and hide the account. Game access stays unchanged.',true]);
    }
    if(r.status!=='removed')choices.push(['remove','Remove account','Reset the display name, hide the account and block website sign-in. Records are retained.',true]);
  }
  if((view==='accounts'&&r.player)||view==='players'){
    choices.push(['note','Private player note','Only staff can read the note.'],['warning','Record warning','The player can read this entry on their profile.']);
  }
  if(view==='media'){
    const files=r.files>1?' All '+r.files+' attachments are affected.':'';
    if(canWrite()&&r.status==='hidden')choices.push(['restore','Restore post','Return the post to the gallery if its source and creator are available.'+files]);
    if(r.status==='visible'){
      choices.push(['hide','Hide from website','Keep the original post. An Arma GM, Admin or Developer can restore it later.'+files]);
      if(canWrite()&&r.provider==='discord')choices.push(['caption','Edit caption','']);
      if(canWrite()&&r.provider!=='site'){
        choices.push(['tag','Link mission','Apply a mission to this post.'+files]);
        if(r.mission)choices.push(['unlink','Unlink mission','Remove the mission link.'+files]);
      }
    }
    if(r.status==='visible'||r.status==='hidden'){
      const consequence=r.provider==='discord'?'Permanently remove this post and queue deletion of the original Discord message.':
        r.provider==='site'?'Permanently remove this item from the gallery.':'Remove from the website and clear its Discord alert. The source video stays on its channel.';
      choices.push(['remove','Remove post',consequence+files,true]);
    }
  }
  return choices;
}

export function manage(view,row,done){
  const dialog=$('review'),isMedia=view==='media';
  const choices=options(view,row);
  if(!choices.length)return;
  const form=el('form','review-form');
  const name=el('h2','',isMedia?row.title:row.name);name.id='reviewTitle';
  const caption=el('p','consequence'),error=el('p','error');error.setAttribute('role','alert');
  const input=select('Action',[['','Choose action'],...choices]);
  input.required=true;
  const cancel=button('Cancel',()=>dialog.close()),confirm=el('button','accent','Continue');
  confirm.type='submit';confirm.disabled=true;
  const close=compact('Close','close',()=>dialog.close());
  const fields=el('div','review-fields');
  const footer=el('footer','actions',cancel,confirm);
  form.append(el('div','section-title',name,close));
  if(isMedia){
    const meta=actions(row.account?link(row.name,accountUrl(row.account)):row.name,status(row.status),
      link('Activity',admin('activity',{id:row.id})));
    if(row.status==='visible')meta.append(link('Open post',mediaUrl(row.id),'text-link','external'));
    form.append(meta);
    if(row.status==='visible'&&row.provider==='discord'&&row.kind==='photo'){
      const preview=el('img','review-photo');preview.alt=row.title;preview.src='/api/media/'+row.id+'/file';form.append(preview);
    }
  }else if(view==='accounts'){
    form.append(facts([['Account',status(row.status)],['Discord',row.discord],['Steam',row.steam],
      ['Joined',time(row.created_at)],['Latest action',row.lastAction?nameOfAction(row.lastAction)+' · '+time(row.lastAt):dash]]));
    form.append(actions(link('Activity',admin('activity',{id:row.id})),row.player?link('Player',playerUrl(row.player)):null,
      row.creator?link('Media',admin('media',{id:row.id})):null));
  }else form.append(link('Player profile',playerUrl(row.identity)));
  form.append(field('Action',input),caption,fields,error,footer);
  dialog.replaceChildren(form);dialog.showModal();
  let reason,mission,busy=false,request;
  dialog.oncancel=e=>{if(busy)e.preventDefault();};
  dialog.onclose=()=>{request?.abort();dialog.replaceChildren();};
  input.onchange=async()=>{
    request?.abort();error.textContent='';fields.replaceChildren();
    const selected=choices.find(c=>c[0]===input.value);
    confirm.disabled=!selected;confirm.className=selected?.[3]?'danger':'accent';
    confirm.textContent=selected?.[1]||'Continue';caption.textContent=selected?.[2]||'';
    if(!selected)return;
    const action=input.value,record=action==='note'||action==='warning';
    reason=el('textarea');reason.rows=3;reason.maxLength=record?2000:500;
    if(action==='tag'){
      confirm.disabled=true;request=new AbortController();
      const controller=request;
      try{
        const data=await get('/api/catalog/browse',controller.signal);
        if(controller.signal.aborted)return;
        mission=select('Mission',[['','Choose mission'],...data.missions.map(m=>[m.id,m.displayName])],row.mission);
        mission.required=true;fields.append(field('Mission',mission));confirm.disabled=false;
      }catch(e){if(!controller.signal.aborted)error.textContent=e.message;}
    }else if(action==='caption'){
      reason.value=row.caption||'';reason.maxLength=240;fields.append(field('Caption',reason));
    }else if(action!=='unlink'){
      reason.required=record;fields.append(field(record?'Message':'Reason (optional)',reason));
    }
  };
  form.onsubmit=async e=>{
    e.preventDefault();
    if(busy || confirm.disabled)return;
    const action=input.value;
    if(!choices.some(c=>c[0]===action))return;
    const message=reason.value.trim();
    if(reason.required&&!message){error.textContent='Enter a message.';return;}
    busy=true;input.disabled=close.disabled=confirm.disabled=cancel.disabled=true;
    error.textContent='';
    try{
      if(action==='note'||action==='warning'){
        await write('/api/admin/game/player/records?'+query({identity:row.player||row.identity}),
          {kind:action,adminOnly:action==='note',message});
      }else if(action==='tag'||action==='unlink'){
        await write('/api/media/'+row.id+'/mission'+(action==='tag'?'/'+mission.value:''),undefined,action==='tag'?'PUT':'DELETE');
      }else if(action==='caption'){
        await write('/api/media/'+row.id+'/caption',{caption:message},'PUT');
      }else if(isMedia){
        await write(root+'media/'+row.id,{action,revision:row.revision,files:row.files,reason:message});
      }else{
        await write('/api/admin/accounts/'+row.id+'/moderation',{action,expectedStatus:row.status,revision:row.revision,reason:message});
      }
      dialog.close();done(action);
    }catch(e){error.textContent=e.message;}
    finally{busy=false;input.disabled=close.disabled=confirm.disabled=cancel.disabled=false;}
  };
}
function activityTarget(r){
  if(r.media)return link(r.target,admin('media',{id:r.media}));
  if(r.player)return link(r.target,playerUrl(r.player));
  if(r.session&&r.server)return link(r.target||'Session',runUrl(r));
  if(r.mission)return link(r.target,missionUrl(r.mission));
  if(r.account)return link(r.target,accountUrl(r.account));
  return r.target;
}

export async function review(view,params,work,signal,reload){
  const limited=memberView();
  const settings=views[view],term=params.get('q')||'',category=params.get('filter')||'',id=params.get('id');
  const offset=Math.max(Number(params.get('offset'))||0,0);
  const path=values=>admin(view,{q:term,filter:category,id,...values});
  const result=await get(root+'review/'+view+'?'+query({search:term,filter:category,id,offset}),signal);
  if(signal.aborted)return;
  const hints={accounts:'Member name',activity:'Person, action or session'};
  const {wrap,input}=search(limited&&hints[view]||settings.search,term);
  const filters=limited?settings.filters.filter(([key])=>!key||['missions','sessions'].includes(key)):settings.filters;
  const filter=select('Filter '+view,filters,category);
  filter.hidden=filters.length===1;
  const bar=el('form','toolbar',wrap,filter,el('button','admin-button','Search'));
  const submit=()=>{
    const href=path({q:input.value.trim(),filter:filter.value});
    history.pushState(null,'',href);reload();
  };
  filter.onchange=submit;bar.onsubmit=e=>{e.preventDefault();submit();};
  if(id||term||category)bar.append(link('Clear',admin(view)));
  const respond=action=>{
    reload();
    $('notice').textContent=({hide:'Hidden.',restore:'Restored.',remove:'Removed.',ban:'Website sign-in blocked.',
      'sign-out':'Website sessions ended.',tag:'Mission linked.',unlink:'Mission unlinked.',caption:'Caption updated.',
      'reset-name':'Display name reset.',warning:'Warning recorded.',note:'Note added.'})[action]||'Saved.';
  };
  const manageButton=(r,label)=>options(view,r).length?button(label,()=>manage(view,r,respond),'small')
    :link('Activity',admin('activity',{id:r.id}));
  const cols=view==='accounts'?[
    {label:'Member',cell:r=>stack(link(r.name,accountUrl(r.id),'strong'),r.username&&r.username!==r.name?r.username:null)},
    {label:'Status',cell:r=>status(r.status)},
    {label:'Discord ID',cell:r=>r.discord},
    {label:'Joined',cell:r=>time(r.created_at)},
    {label:'Linked records',cell:r=>actions(r.player?link('Player',playerUrl(r.player)):null,r.creator?link('Media',admin('media',{id:r.id})):null,
      link('Activity',admin('activity',{id:r.id})))},
    {label:'',cls:'end',cell:r=>r.id===result.self?muted('You'):manageButton(r,'Manage')}
  ]:view==='media'?[
    {label:'Post',cell:r=>stack(r.status==='visible'?link(r.title,mediaUrl(r.id),'strong'):r.title,
      [r.provider,r.kind,r.files>1?r.files+' files':null].filter(Boolean).join(' · '))},
    {label:'Creator',cell:r=>r.account?link(r.name,accountUrl(r.account)):r.name},
    {label:'Mission',cell:r=>r.mission?link(r.mission_name,missionUrl(r.mission)):dash},
    {label:'Published',cell:r=>r.provider==='site'?dash:time(r.published_at)},
    {label:'Status',cell:r=>status(r.status)},
    {label:'',cls:'end',cell:r=>manageButton(r,'Review')}
  ]:[
    {label:'When',cell:r=>time(r.at)},{label:'Area',cell:r=>note(r.category)},
    {label:'By',cell:r=>r.actor_id?link(r.actor,accountUrl(r.actor_id)):r.actor},
    {label:'Action',cell:r=>nameOfAction(r.action)},{label:'Target',cell:activityTarget},
    {label:'Details',cell:r=>r.detail?.length>115?el('details','',el('summary','','Read'),el('p','',r.detail)):r.detail}
  ];
  const privateColumns={accounts:['Status','Discord ID','Linked records'],activity:['Details'],media:[]};
  const visible=limited?cols.filter(c=>!privateColumns[view].includes(c.label)):cols;
  const links=view==='media'?link('Gallery','/media','text-link','external'):view==='accounts'?link('Player directory','/players','text-link','external'):null;
  const section=surface(bar,table(settings.name,visible,result.rows,{noRows:'No matching '+(view==='activity'?'activity':view)+'.'}));
  if(result.next!=null||offset) section.append(el('div','pager',
    muted(result.rows.length?(offset+1)+'–'+(offset+result.rows.length):''),
    actions(offset?link('Previous',path({offset:Math.max(0,offset-40)}),'admin-button'):null,
      result.next!=null?link('Next',path({offset:result.next}),'admin-button'):null)));
  work.replaceChildren(title(settings.name,links),section);
}
