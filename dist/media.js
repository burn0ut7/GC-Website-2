import {action,change,confirmAction,el,gallery,get,icon,link,mediaUrl,socials} from './media-gallery.mjs';

const $=id=>document.getElementById(id);
const types=[...document.querySelectorAll('[data-kind]')],input=$('mediaSearch'),context=$('mediaContext');
const url=new URLSearchParams(location.search),filters={};
for(const name of ['creator','mission','post']){
  const id=url.get(name);
  if(id&&/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(id))filters[name]=id;
}
if(types.some(t=>t.dataset.kind===url.get('kind'))&&url.get('kind'))filters.kind=url.get('kind');
input.value=(url.get('search')||'').slice(0,120);if(input.value.trim())filters.search=input.value.trim();
input.parentElement.prepend(icon('search'));
const access={};
const rights=get('/api/media/me').then(value=>{
  Object.assign(access,value);
  document.querySelector('[data-kind="live"]').hidden=!(access.twitch||access.youTubeLive||filters.kind==='live');
  if(access.publish){
    $('mediaUpload').href=access.uploadUrl;
    $('mediaTools').hidden=false;
  }
}).catch(()=>{});
async function creators(){
  const panel=$('mediaCreators'),query=new URLSearchParams();
  if(filters.search)query.set('search',filters.search);
  panel.textContent='Loading…';
  const serial=++directoryRequest;
  try{
    await rights;
    if(access.moderate)query.set('manage','true');
    const rows=await get('/api/media/creators?'+query);
    if(serial!==directoryRequest)return;
    panel.textContent=rows.length?'':filters.search?'No matches':'No creators';
    for(const profile of rows){
      const row=el('div','media-profile'),label=el('div','media-profile-title');
      label.append(link(profile.name,mediaUrl({creator:profile.id}),'media-author'),
        el('small',null,profile.posts+(profile.posts===1?' post':' posts')));
      row.append(label,socials(profile));
      if(access.moderate&&access.creatorId!==profile.id){
        const revoke=action('revoke','Revoke Media role',()=>{
          confirmAction('Revoke the Media role from '+profile.name+'?','Revoke role',async()=>{
            await change('creators/'+profile.id+'/role');revoke.replaceWith(el('span',null,'Media role revoked'));
          });
        },true);
        row.append(revoke);
      }
      panel.append(row);
    }
  }catch{
    if(serial===directoryRequest)panel.replaceChildren(action('next','Retry',creators,true));
  }
}
let directoryRequest=0;
const view=gallery($('mediaFeed'),{standalone:true,access,ready:rights,onPage(items){
  const item=items[0];
  for(const type of ['creator','mission','post']){
    if(!filters[type]||context.querySelector('[data-filter="'+type+'"]'))continue;
    const label=type==='post'?'Single post':item?.[type]||(type==='mission'?'Mission':'Creator');
    const chip=el('span','media-chip');chip.dataset.filter=type;
    const title=el('span',null,label);
    chip.append(title,action('close','Clear '+type,()=>{delete filters[type];chip.remove();update();}));
    if(type==='creator')void get('/api/media/creators?creator='+filters.creator).then(rows=>{
      if(rows[0]){title.textContent=rows[0].name;title.after(socials(rows[0]));}
    }).catch(()=>{});
    context.append(chip);
  }
  context.hidden=!context.children.length;
}});
function update(){
  const directory=filters.kind==='creators';
  $('mediaFeed').hidden=directory;
  $('mediaCreators').hidden=!directory;
  input.placeholder=directory?'Search creators':'Search media, missions, creators';
  input.setAttribute('aria-label',input.placeholder);
  if(directory){
    delete filters.creator;delete filters.mission;delete filters.post;
    context.replaceChildren();
  }
  for(const button of types)button.setAttribute('aria-pressed',String(button.dataset.kind===(filters.kind??'')));
  const params=new URLSearchParams(filters);
  history.replaceState(null,'','/media'+(params.size?'?'+params:''));
  context.hidden=!context.children.length;
  if(directory)return creators();
  ++directoryRequest;return view.load({...filters});
}
function clearPost(){
  delete filters.post;context.querySelector('[data-filter="post"]')?.remove();
}
for(const button of types){
  const kind=button.dataset.kind;
  if(kind)button.prepend(icon(kind));
  button.onclick=()=>{clearPost();if(kind)filters.kind=kind;else delete filters.kind;update();};
}
let timer;
input.oninput=()=>{
  clearTimeout(timer);clearPost();
  if(input.value.trim())filters.search=input.value.trim();else delete filters.search;
  timer=setTimeout(update,180);
};
await update();
document.addEventListener('visibilitychange',view.refresh);
if(!document.hidden)window.setInterval(view.refresh,60000);
