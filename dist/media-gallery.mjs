const paths={
  close:'M6 6l12 12M18 6 6 18',
  next:'m9 5 7 7-7 7',prev:'m15 5-7 7 7 7',
  play:'M7 4v16l13-8z',
  photo:'M3 4h18v16H3z M3 16l6-6 5 5 3-3 4 4 M15 8h.01',
  video:'M3 6h12v12H3z M15 10l6-4v12l-6-4',
  live:'M10 12a2 2 0 1 0 4 0 2 2 0 1 0-4 0 M7.8 7.8a6 6 0 0 0 0 8.4m8.4-8.4a6 6 0 0 1 0 8.4M5 5a10 10 0 0 0 0 14M19 5a10 10 0 0 1 0 14',
  search:'M17 10a7 7 0 1 1-14 0 7 7 0 1 1 14 0 M15 15l6 6',
  creators:'M14 21a6 6 0 0 0-12 0 M12 7a4 4 0 1 1-8 0 4 4 0 1 1 8 0 M16 4a4 4 0 0 1 0 7.5 M18 15a6 6 0 0 1 4 6',
  share:'M9 15l6-6 M11 6l2-2a5 5 0 0 1 7 7l-2 2 M13 18l-2 2a5 5 0 0 1-7-7l2-2',
  tag:'M3 3h9l9 9-9 9-9-9z M7 7h.1',
  edit:'M15 5l4 4M4 16 17 3l4 4L8 20l-5 1z',
  remove:'M3 6h18 M9 6V3h6v3 M5 6l1 15h12l1-15 M10 10v7m4-7v7',
  revoke:'M14 21a6 6 0 0 0-12 0 M12 7a4 4 0 1 1-8 0 4 4 0 1 1 8 0 M16 12h6',
  open:'M14 3h7v7 M21 3 10 14 M10 5H4v15h15v-6',
  check:'m4 12 5 5L20 6',down:'m5 9 7 7 7-7'
};

export function icon(name){
  const ns='http://www.w3.org/2000/svg',svg=document.createElementNS(ns,'svg'),path=document.createElementNS(ns,'path');
  svg.setAttribute('viewBox','0 0 24 24');svg.setAttribute('aria-hidden','true');svg.setAttribute('class','media-icon');
  svg.setAttribute('fill','none');svg.setAttribute('stroke','currentColor');
  svg.setAttribute('stroke-width','1.8');svg.setAttribute('stroke-linecap','round');svg.setAttribute('stroke-linejoin','round');
  path.setAttribute('d',paths[name]);svg.append(path);return svg;
}
export function el(tag,cls,text){
  const node=document.createElement(tag);
  if(cls)node.className=cls;
  if(text)node.textContent=text;
  return node;
}
export function link(label,href,cls,external=false){
  const a=el('a',cls,label);a.href=href;
  if(external){a.target='_blank';a.rel='noopener noreferrer';}
  return a;
}
export function action(name,label,handle,showLabel=false){
  const button=el('button','media-action');button.type='button';button.title=label;
  button.setAttribute('aria-label',label);button.append(icon(name));
  if(showLabel)button.append(label);
  button.onclick=handle;return button;
}
export async function get(url,options={}){
  const response=await fetch(url,{cache:'no-store',...options});
  if(!response.ok)throw Error(response.status===403?'Permission denied':response.status===401?'Sign in again':
    response.status===404?'Media unavailable':'Couldn’t load media');
  return response.json();
}
export async function change(path,method='DELETE',body){
  const {token}=await get('/api/auth/csrf');
  const options={method,headers:{'X-CSRF-TOKEN':token}};
  if(body!==undefined){options.headers['Content-Type']='application/json';options.body=JSON.stringify(body);}
  const r=await fetch('/api/media/'+path,options);
  if(!r.ok)throw Object.assign(Error(r.status===403?'Permission denied':r.status===404?'Post or mission unavailable':
    r.status===409?'Discord denied the change':'Couldn’t save changes'),{status:r.status});
}
export function mediaUrl(params){return '/media?'+new URLSearchParams(params);}
export function socials(profile){
  const links=el('div','media-socials');
  if(profile?.youTube)links.append(link('YouTube ↗','https://www.youtube.com/channel/'+encodeURIComponent(profile.youTube),'media-all',true));
  if(profile?.twitch)links.append(link('Twitch ↗','https://www.twitch.tv/'+encodeURIComponent(profile.twitch),'media-all',true));
  return links;
}
export function sources(item){
  const id=encodeURIComponent(item.key),live=item.kind==='live';
  if(item.provider==='discord'){
    const file='/api/media/'+item.id+'/file';
    return {thumbnail:file,file,original:file};
  }
  if(item.provider==='site' && item.kind==='photo'){
    const file='/'+id+'.jpg';return {file,thumbnail:file,original:file};
  }
  if(item.provider==='twitch'){
    const channel=encodeURIComponent(item.channel);
    const target=live?'channel='+channel:'video=v'+id;
    return {
      thumbnail:live?'https://static-cdn.jtvnw.net/previews-ttv/live_user_'+channel+'-640x360.jpg':null,
      embed:'https://player.twitch.tv/?'+target+'&parent='+encodeURIComponent(location.hostname)+'&autoplay=false',
      original:'https://www.twitch.tv/'+(live?channel:'videos/'+id)
    };
  }
  return {
    thumbnail:item.provider==='site'?'/intro-thumbnail.jpg':'https://i.ytimg.com/vi/'+id+'/hqdefault.jpg',
    embed:'https://www.youtube-nocookie.com/embed/'+id,
    original:'https://www.youtube.com/watch?v='+id
  };
}

function image(src,alt){
  const img=el('img');img.alt=alt;img.loading='lazy';img.decoding='async';img.referrerPolicy='no-referrer';img.src=src;
  return img;
}
function credits(item){
  const meta=el('div','media-credits');
  if(item.creatorId)meta.append(link(item.creator,mediaUrl({creator:item.creatorId}),'media-author'));
  else meta.append(el('span','media-author',item.creator));
  if(item.missionId)meta.append(link(item.mission,'/missions?id='+item.missionId,'media-mission'));
  if(item.publishedAt){
    const date=new Date(item.publishedAt);
    const time=el('time',null,date.toLocaleDateString(undefined,{day:'numeric',month:'short',year:'numeric'}));
    time.dateTime=item.publishedAt;time.title=date.toLocaleString();meta.append(time);
  }
  return meta;
}

function tile(item,open,access){
  const article=el('article','media-tile');
  article.dataset.source=item.provider;
  if(item.provider==='site')article.dataset.original=item.key;
  const button=el('button','media-thumb');button.type='button';
  const type=item.kind==='photo'?'photo':item.kind==='live'?'live stream':'video';
  const description=item.title||type+' by '+item.creator;
  button.setAttribute('aria-label',(item.kind==='photo'?'Open ':'Play ')+description);
  const src=sources(item);
  if(src.thumbnail){
    const thumbnail=src.file && item.kind==='video'?el('video'):image(src.thumbnail,'');
    if(thumbnail.tagName==='VIDEO'){
      thumbnail.muted=true;thumbnail.playsInline=true;thumbnail.preload='metadata';thumbnail.src=src.file+'#t=0.1';
      thumbnail.setAttribute('aria-hidden','true');
    }
    thumbnail.onerror=()=>{thumbnail.remove();if(item.kind==='photo')button.append(el('span',null,'Photo unavailable'));};
    button.append(thumbnail);
  }
  if(item.kind!=='photo'){
    const play=el('span','media-play');play.append(icon('play'));button.append(play);
    const badge=el('span',item.kind==='live'?'media-badge is-live':'media-badge',
      item.kind==='live'?'Live':item.provider==='twitch'?'Twitch':item.provider==='discord'?'Video':'YouTube');
    button.append(badge);
  }
  button.onclick=open;
  article.append(button);
  if(access.moderate){
    const manage=el('button','media-manage','Manage');
    manage.type='button';manage.onclick=open;article.append(manage);
  }
  if(item.title){
    const title=el('div','media-title',item.title);title.title=item.title;article.append(title);
  }
  if(item.provider!=='site')article.append(credits(item));return article;
}

export function confirmAction(title,label,submit){
  const dialog=el('dialog','media-confirm');dialog.setAttribute('aria-label',title);
  const buttons=el('div','media-tools');
  const cancel=el('button','media-link','Cancel');cancel.type='button';cancel.autofocus=true;
  const accept=el('button','media-link media-danger',label);accept.type='button';
  const status=el('div','media-feedback');status.setAttribute('role','alert');
  cancel.onclick=()=>dialog.close();
  accept.onclick=async()=>{
    cancel.disabled=accept.disabled=true;
    try{await submit();dialog.close();}
    catch(error){status.textContent=error.message;cancel.disabled=accept.disabled=false;}
  };
  buttons.append(cancel,accept);
  dialog.append(el('h2',null,title),status,buttons);
  dialog.onclose=()=>dialog.remove();
  document.body.append(dialog);dialog.showModal();
}

function editCaption(item,done){
  const dialog=el('dialog','media-confirm'),form=el('form'),input=el('input');
  dialog.setAttribute('aria-label','Website caption');
  input.type='text';input.value=item.title;input.maxLength=240;input.autofocus=true;
  input.setAttribute('aria-label','Website caption');input.className='media-caption';
  const buttons=el('div','media-tools'),cancel=el('button','media-link','Cancel');
  cancel.type='button';cancel.onclick=()=>dialog.close();
  const save=el('button','media-link media-primary','Save');save.type='submit';
  const status=el('div','media-feedback');status.setAttribute('role','alert');
  form.onsubmit=async event=>{
    event.preventDefault();save.disabled=cancel.disabled=true;
    const caption=input.value.trim();
    try{await change(item.id+'/caption','PUT',{caption});dialog.close();done(caption);}
    catch(error){status.textContent=error.message;save.disabled=cancel.disabled=false;}
  };
  buttons.append(cancel,save);
  form.append(el('h2',null,'Website caption'),input,status,buttons);dialog.append(form);
  dialog.onclose=()=>dialog.remove();document.body.append(dialog);dialog.showModal();
}

function missionPicker(item,done){
  const box=el('dialog','media-picker');box.setAttribute('aria-label','Tag mission');
  const label=item.files>1?'Tag mission · all '+item.files+' files':'Tag mission';
  const header=el('div','media-heading');header.append(el('h2',null,label),action('close','Close',()=>box.close()));
  const input=el('input');input.type='search';input.maxLength=100;input.placeholder='Search missions or maps';
  input.setAttribute('aria-label',input.placeholder);input.autofocus=true;
  const rows=el('div','media-options'),status=el('div','media-feedback');status.setAttribute('role','status');
  box.append(header,input,status,rows);
  let timer,request=0,busy=false;
  async function select(mission){
    if(busy)return;
    busy=true;
    try{
      await change(item.id+'/mission'+(mission?'/'+mission.id:''),mission?'PUT':'DELETE');
      box.close();done(mission);
    }catch(error){status.textContent=error.message;busy=false;}
  }
  if(item.missionId)box.append(action('close','Remove tag',()=>select(null),true));
  async function load(){
    const current=++request;
    try{
      const list=await get('/api/media/missions?search='+encodeURIComponent(input.value.trim()));
      if(request!==current||!box.open)return;
      rows.replaceChildren();
      status.textContent=!list.length?'No missions found':input.value?'':'Recent missions';
      for(const mission of list){
        const option=el('button',null,mission.name);option.type='button';
        const date=mission.lastPlayed?new Date(mission.lastPlayed*1000):null;
        const when=date?.toDateString()===new Date().toDateString()?'Today':date?.toLocaleDateString();
        const info=[mission.map,when].filter(Boolean).join(' · ');
        if(info)option.append(el('small',null,info));
        option.onclick=()=>select(mission);rows.append(option);
      }
    }catch(error){if(request===current)status.textContent=error.message;}
  }
  input.oninput=()=>{clearTimeout(timer);++request;timer=setTimeout(load,200);};
  box.onclose=()=>{clearTimeout(timer);box.remove();};
  document.body.append(box);box.showModal();load();
}

function player(item,src){
  if(item.kind==='photo'){
    const img=image(src.file,item.title||'Photo by '+item.creator);img.loading='eager';return img;
  }
  if(src.file){
    const video=el('video');video.controls=true;video.playsInline=true;video.preload='metadata';video.src=src.file;
    return video;
  }
  if(item.provider==='twitch' && (window.innerWidth<430||window.innerHeight<430))
    return link('Watch on Twitch ↗',src.original,'media-link media-primary',true);
  const iframe=el('iframe');iframe.title=item.title||item.creator;
  if(item.provider==='twitch')iframe.className='media-twitch';
  iframe.referrerPolicy='strict-origin-when-cross-origin';iframe.allowFullscreen=true;
  iframe.allow='encrypted-media; picture-in-picture; fullscreen';iframe.src=src.embed;
  return iframe;
}

function viewer(items,start,access,refresh){
  const dialog=el('dialog','media-viewer');dialog.setAttribute('aria-label','Media viewer');
  const bar=el('div','media-viewer-bar'),stage=el('div','media-stage'),footer=el('div','media-viewer-footer');
  const actions=el('div','media-tools'),notice=el('div','media-feedback');notice.setAttribute('role','status');
  const close=action('close','Close',()=>dialog.close());close.autofocus=true;
  const previous=action('prev','Previous',()=>show(at-1)),next=action('next','Next',()=>show(at+1));
  const count=el('span','media-count');
  bar.append(previous,count,next,close);dialog.append(bar,stage,footer,notice);
  let at=start,dirty=false;
  function show(index){
    at=(index+items.length)%items.length;
    const item=items[at],src=sources(item);
    previous.hidden=next.hidden=count.hidden=items.length<2;
    count.textContent=(at+1)+' / '+items.length;notice.textContent='';
    stage.replaceChildren(player(item,src));
    stage.firstChild.onerror=()=>{notice.textContent='Media unavailable';};
    const details=el('div','media-description');
    if(item.title)details.append(el('strong',null,item.title));
    details.append(credits(item));actions.replaceChildren();
    const own=!!access.creatorId && access.creatorId===item.creatorId;
    if(item.creatorId && (access.moderate||own&&access.publish)){
      if(item.provider==='discord')actions.append(action('edit','Edit caption',()=>editCaption(item,caption=>{
        item.title=caption;dirty=true;show(at);
      }),true));
      actions.append(action('tag',item.missionId?'Change mission':'Tag mission',()=>missionPicker(item,mission=>{
        for(const file of items){
          if(file===item||item.groupId&&item.groupId===file.groupId){file.mission=mission?.name;file.missionId=mission?.id;}
        }
        dirty=true;show(at);
      }),true));
    }
    const original=link('',src.original,'media-action',true);
    original.title=src.file?'Open original':item.provider==='twitch'?'Open on Twitch':'Open on YouTube';
    original.setAttribute('aria-label',original.title);original.append(icon('open'));
    const share=action('share','Copy link',async()=>{
      const url=location.origin+mediaUrl({post:item.id});
      try{await navigator.clipboard.writeText(url);notice.textContent='Link copied';}
      catch{notice.replaceChildren(link('Post link',url));}
    });
    actions.append(original,share);
    if(access.moderate&&item.creatorId&&!own)actions.append(action('revoke','Revoke Media role',()=>{
      confirmAction('Revoke the Media role from '+item.creator+'?','Revoke role',async()=>{
        await change('creators/'+item.creatorId+'/role');notice.textContent='Media role revoked';
      });
    },true));
    if(own||access.moderate)actions.append(action('remove','Remove post',()=>{
      const title=item.provider==='discord'?'Delete the entire Discord message and its website posts'+(item.files>1?' ('+item.files+' files)':'')+'?':
        item.provider==='site'?'Remove from the gallery?':'Remove this post and its Discord alert?';
      confirmAction(title,'Remove post',async()=>{await change(item.id);dirty=true;dialog.close();});
    },true));
    footer.replaceChildren(details,actions);
  }
  dialog.onkeydown=event=>{
    if(event.target.tagName==='VIDEO')return;
    if(event.key==='ArrowLeft')show(at-1);
    if(event.key==='ArrowRight')show(at+1);
  };
  dialog.onclick=event=>{if(event.target===dialog)dialog.close();};
  dialog.onclose=()=>{dialog.remove();if(dirty)refresh();};
  document.body.append(dialog);show(at);dialog.showModal();
}

export function gallery(container,{access={},ready=Promise.resolve(),limit=24,standalone=false,onPage=()=>{},onError=()=>{}}={}){
  const grid=el('div','media-grid'),status=el('div','media-feedback');
  status.setAttribute('role','status');
  const more=action('down','Show more',()=>load(filters,next),true);more.classList.add('media-more');more.hidden=true;
  container.replaceChildren(grid,status,more);
  let request=0,items=[],filters={},next=null,opened=false;
  async function load(params={},offset=0){
    const current=++request;filters=params;
    if(!offset){grid.replaceChildren();items=[];next=null;more.hidden=true;}
    status.textContent='Loading…';more.disabled=true;
    try{
      const query=new URLSearchParams({...params,offset,limit});
      const data=await get('/api/media?'+query);
      await ready;
      if(current!==request)return;
      for(const item of data.items){
        if(items.some(x=>x.id===item.id))continue;
        const index=items.push(item)-1;
        grid.append(tile(item,()=>viewer(items,index,access,()=>load(filters)),access));
      }
      grid.classList.toggle('media-originals',standalone&&items.length>1&&items.every(p=>p.provider==='site'));
      next=data.next;more.hidden=next==null;
      status.textContent=items.length?'':params.post?'Post unavailable':params.search?'No matches':params.kind==='live'?'No live streams':'No media';
      onPage(items,next);
      if(standalone&&params.post&&items.length&&!opened){opened=true;viewer(items,0,access,()=>load(filters));}
    }catch(error){
      if(current!==request)return;
      onError();
      status.replaceChildren(el('span',null,error.message+' '),action('next','Retry',()=>load(params,offset),true));
    }finally{if(current===request)more.disabled=false;}
  }
  async function refresh(){
    if(!standalone||document.hidden||container.hidden||document.querySelector('dialog[open]')||
      container.contains(document.activeElement)||items.length>limit||more.disabled||filters.post)return;
    const current=request;
    try{
      const data=await get('/api/media?'+new URLSearchParams({...filters,offset:0,limit}));
      if(current===request&&!document.querySelector('dialog[open]')&&
        JSON.stringify(data.items)!==JSON.stringify(items))await load(filters);
    }catch{/* Keep the last visible page during a brief outage. */}
  }
  return {load,refresh};
}

export async function preview(container,filters,showEmpty=false,access=null){
  const header=el('div','media-heading'),feed=el('div');
  container.classList.add('media-preview');
  header.append(el('h2',null,'Media'),link('View all ↗',mediaUrl(filters),'media-all'));
  container.replaceChildren(header,feed);
  if(filters.creator){
    void get('/api/media/creators?creator='+filters.creator).then(rows=>{
      const links=socials(rows[0]);
      if(links.children.length){container.hidden=false;header.before(links);}
    }).catch(()=>{});
  }
  const rights=access??{};
  const ready=access?Promise.resolve():get('/api/media/me').then(result=>Object.assign(rights,result)).catch(()=>{});
  const view=gallery(feed,{access:rights,ready,limit:4,onError:()=>{container.hidden=false;},onPage:items=>{
    container.hidden=!items.length&&!showEmpty&&!container.querySelector('.media-socials');header.hidden=!items.length;
  }});
  await view.load(filters);
}
