import {change,confirmAction,el,get,link,preview} from './media-gallery.mjs';

const $=id=>document.getElementById(id);

function connectForm(provider,label,feedback,buttonLabel){
  const form=el('form');form.method='post';form.action='/api/media/connect/'+provider;
  const connect=el('button','connection-button connection-button-primary',buttonLabel);
  connect.setAttribute('aria-label',label+' · '+buttonLabel);
  form.onsubmit=async event=>{
    event.preventDefault();connect.disabled=true;
    try{
      const csrf=await get('/api/auth/csrf');
      const field=el('input');field.type='hidden';field.name='__RequestVerificationToken';field.value=csrf.token;
      form.append(field);form.submit();
    }catch(error){feedback.textContent=error.message;connect.disabled=false;}
  };
  form.append(connect);return form;
}

export async function mount(){
  const choice=new URLSearchParams(location.search).get('mediaChoice');
  const account=await get('/api/media/me'+(choice?'?choice='+encodeURIComponent(choice):'')),controls=$('accountChannels');
  const visible=account.publish||!!account.creatorId;
  $('accountMediaLink').hidden=!visible;
  $('mediaConnectionsLink').hidden=!account.publish&&!account.channels.length;
  controls.replaceChildren();
  if(!visible){controls.textContent='Media role required';return;}
  const error=new URLSearchParams(location.search).get('mediaError');
  const feedback=el('div','media-feedback');feedback.setAttribute('role','status');
  if(choice){
    history.replaceState(null,'','/account.html#media');
    if(!account.selection)feedback.textContent='Channel selection expired';
    else activate(account,choice);
  }
  if(error){
    if(error==='youtube'||error==='twitch'){
      const provider=error==='youtube'?'YouTube':'Twitch';
      feedback.append(link('Connect '+provider+' in Discord ↗','https://discord.com/settings/connections','media-all',true));
    }else feedback.textContent=({linked:'Channel already linked',access:'Media role required',cancelled:'Connection cancelled'})[error]||'Connection failed';
    history.replaceState(null,'','/account.html#media');
  }
  const channels=el('div','connection-list');
  for(const [provider,label] of [['youtube','YouTube'],['twitch','Twitch']]){
    const connected=account.channels.find(ch=>ch.provider===provider);
    if(!account.publish&&!connected)continue;
    const row=el('div','media-channel'),heading=el('div');
    heading.append(el('strong',null,label));
    if(connected){
      const url=provider==='youtube'?'https://www.youtube.com/channel/'+encodeURIComponent(connected.key):
        'https://www.twitch.tv/'+encodeURIComponent(connected.label);
      heading.append(link(connected.label+' ↗',url,'media-all',true));
      const state=!account.publish||connected.failure==='role'?'Paused':!connected.alertsEnabled?'Profile link only':connected.failure==='unavailable'?'Sync unavailable':
        provider==='twitch'&&!account.twitch?'Alerts unavailable':
        provider==='youtube'&&!account.youTubeLive?'Uploads only':'Uploads & live alerts';
      heading.append(el('small',null,state));
      const disconnect=el('button','connection-button','Disconnect');disconnect.type='button';
      disconnect.onclick=()=>confirmAction('Disconnect '+label+' and remove its posts and alerts?','Disconnect',async()=>{
        await change('channels/'+connected.id);await mount();
      });
      row.append(heading);
      if(account.publish&&!connected.alertsEnabled&&(provider==='youtube'||account.twitch))
        row.append(connectForm(provider,label,feedback,'Enable alerts via Discord'));
      row.append(disconnect);
    }else{
      const profileOnly=provider==='twitch'&&!account.twitch;
      if(profileOnly)heading.append(el('small',null,'Profile link only'));
      row.append(heading,connectForm(provider,label,feedback,profileOnly?'Link profile via Discord':'Connect via Discord'));
    }
    channels.append(row);
  }
  controls.append(feedback,channels);
  if(account.publish){
    const upload=link('Post in #media',account.uploadUrl,'media-link',true);
    const mark=el('img');mark.alt='';mark.src='/discord.svg';mark.width=20;mark.height=20;
    upload.prepend(mark);controls.append(upload);
  }
  if(account.creatorId)await preview($('accountMedia'),{creator:account.creatorId},true,account);
}

function activate(account,choice){
  const {channels,provider}=account.selection;
  const youtube=provider==='youtube',name=youtube?'YouTube':'Twitch';
  const profileOnly=!youtube&&!account.twitch;
  const box=el('dialog','media-confirm');box.setAttribute('aria-label','Publish '+name);
  const select=el('select');select.setAttribute('aria-label',name+' channel');
  channels.forEach(({name:label,key},index)=>{
    const duplicate=channels.some((other,i)=>i!==index&&other.name===label);
    const item=el('option',null,duplicate?label+' · '+key:label);item.value=String(index);select.append(item);
  });
  const selected=link('','#','media-all',true);
  const taken=new Set();
  select.onchange=()=>{
    const channel=channels[Number(select.value)];
    selected.textContent=channel.name+' ↗';
    selected.href=youtube?'https://www.youtube.com/channel/'+encodeURIComponent(channel.key):
      'https://www.twitch.tv/'+encodeURIComponent(channel.name);
    publish.disabled=taken.has(select.value);
    feedback.textContent=publish.disabled?'Channel already linked':'';
  };
  box.append(el('h2',null,name));if(channels.length>1)box.append(select);box.append(selected);
  const scope=el('ul','media-scope');
  if(profileOnly)scope.append(el('li',null,'Public profile link · no alerts'));
  else{
    scope.append(el('li',null,'New uploads · “Reforger” in title'));
    if(!youtube||account.youTubeLive)scope.append(el('li',null,'Live · '+(youtube?'“Reforger” in title':'Arma Reforger category')));
  }
  const tools=el('div','media-tools'),cancel=el('button','media-link','Cancel');
  const publish=el('button','media-link media-primary',profileOnly?'Add to profile':'Publish to Media & Discord');
  const feedback=el('div','media-feedback');feedback.setAttribute('role','alert');
  select.onchange();
  cancel.onclick=()=>box.close();
  publish.onclick=async()=>{
    select.disabled=cancel.disabled=publish.disabled=true;
    try{await change('activate/'+choice+'/'+select.value+(profileOnly?'?profileOnly=true':''),'POST');box.close();await mount();}
    catch(error){
      if(error.status===409)taken.add(select.value);
      feedback.textContent=error.status===404?'Selection expired · reconnect':error.status===409?'Channel already linked':
        error.status===403?'Media role required':'Couldn’t connect channel';
      select.disabled=[403,404].includes(error.status);
      cancel.disabled=false;publish.disabled=[403,404,409].includes(error.status);
    }
  };
  tools.append(cancel,publish);box.append(scope,feedback,tools);
  box.onclose=()=>box.remove();document.body.append(box);box.showModal();
}
