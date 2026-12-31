import {action,icon,hydrate} from './event-controls.mjs';

const $=id=>document.getElementById(id);
export function orderBook(data) {
  const original=new Map((data.initialPages||[]).map(p=>[p.order,p]));
  data.pages??=[];
  const get=order=>data.pages.find(p=>p.order===order)||original.get(order);
  const list=()=>[...new Set([...original.keys(),...data.pages.map(p=>p.order)])].sort((a,b)=>a-b);
  const changed=order=>data.pages.some(p=>p.order===order);
  function update(order,title,content) {
    const saved=original.get(order);
    data.pages=data.pages.filter(p=>p.order!==order);
    if(!saved || title!==saved.title || content!==saved.content)
      data.pages.push({order,title,content});
  }
  function next(){
    for(let i=100;i<108;i++) if(!get(i)) return i;
    return null;
  }
  function error(){
    const encoder=new TextEncoder();
    let size=0;
    for(const p of data.pages){
      if(!p.title.trim() || !p.content.trim()) return 'Give each page a title and orders.';
      if(/[<>]/.test(p.title+p.content)) return 'Use plain text without < or >.';
      if(encoder.encode(p.title).length>128) return 'Shorten the page title.';
      const length=encoder.encode(p.content).length;
      if(length>16384) return 'Shorten the orders on “'+p.title+'”.';
      size+=length;
    }
    return size>65536?'Keep the briefing under 64 KiB.':'';
  }
  return {list,get,changed,update,next,error,reset(order){data.pages=data.pages.filter(p=>p.order!==order);}};
}

export function planning(data,{change,write,canAct,save,refresh}) {
  const tools=$('briefingTools'),orders=$('orderDialog'),access=$('accessDialog');
  hydrate(tools);
  for(const el of tools.querySelectorAll('[data-close]'))el.onclick=()=>el.closest('dialog').close();
  const book=orderBook(data),pages=$('orderPages'),title=$('orderTitle'),content=$('orderContent');
  const add=$('addPage'),reset=$('resetPage'),note=$('orderNote');
  let selected=book.list()[0]??null;
  function renderPage(order){
    selected=order;
    const entry=book.get(order);
    $('orderFields').hidden=!entry;
    title.value=entry?.title||'';content.value=entry?.content||'';
    title.readOnly=content.readOnly=!data.canEdit;
    pageList();
  }
  function pageList(){
    pages.replaceChildren();
    for(const order of book.list()){
      const tab=document.createElement('button');
      tab.type='button';
      tab.textContent=book.get(order).title||'Untitled';
      tab.setAttribute('aria-pressed',String(order===selected));
      tab.onclick=()=>{renderPage(order);pages.querySelector('[aria-pressed=true]').focus();};
      pages.append(tab);
    }
    add.hidden=!data.canEdit;add.disabled=book.next()==null;
    reset.hidden=!data.canEdit || !book.changed(selected);
    if(!reset.hidden) {
      const custom=selected>=100;
      icon(reset,custom?'trash':'undo',custom?'Delete page':'Restore mission page');
      reset.classList.toggle('danger',custom);
    }
    note.textContent=selected==null?'No briefing pages.':!data.canEdit?'View only':
      selected>=100?'Event page':book.changed(selected)?'CO edit':'Mission page';
  }
  $('openOrders').hidden=false;
  $('openOrders').onclick=()=>{renderPage(selected);orders.showModal();};
  $('ordersTitle').textContent=data.factionName||data.faction;
  $('saveBriefing').hidden=$('saveOrders').hidden=!data.canEdit;
  $('saveOrders').onclick=async()=>{
    if(await save()) orders.close();
    else note.textContent=$('briefingStatus').textContent;
  };
  if(data.canEdit){
    add.onclick=()=>{
      const id=book.next();if(id==null)return;
      book.update(id,'','');renderPage(id);change();title.focus();
    };
    reset.onclick=()=>{
      if(!confirm(selected>=100?'Remove this briefing page?':'Restore the mission author’s text?'))return;
      book.reset(selected);renderPage(book.get(selected)?selected:book.list()[0]??null);change();
    };
    title.oninput=content.oninput=()=>{
      if(selected==null)return;
      book.update(selected,title.value,content.value);
      change();pageList();
    };
  }
  const list=$('accessList'),search=$('accessSearch'),status=$('accessNote');
  let applying=false;
  async function assign(index) {
    if(applying || !canAct()) {status.textContent='Save your briefing edits first.';return;}
    if(!confirm(index===-1?'Restore the mission commander?':'Give command to this slot?'))return;
    applying=true;list.inert=true;
    try { await write('/commander',{slot:index});location.reload(); }
    catch(error){status.textContent=error.message;}
    finally {applying=false;list.inert=false;}
  }
  function members(){
    if(!data.canGrant)return;
    const filter=search.value.trim().toLowerCase();
    list.replaceChildren();
    const slots=data.slots.filter(slot=>slot.holder || data.canAssign || slot.index===data.commander || slot.granted);
    slots.sort((a,b)=>Number(b.index===data.commander)-Number(a.index===data.commander)||Number(!!b.holder)-Number(!!a.holder)||a.index-b.index);
    const count=slots.filter(s=>s.holder && (s.index===data.commander || s.granted)).length;
    status.textContent=count+' with access · '+slots.filter(s=>s.holder).length+' reserved';
    $('resetCommand').hidden=!data.canAssign || data.commander===data.catalogCommander;
    $('resetCommand').onclick=()=>assign(-1);
    for(const slot of slots){
      const command=slot.index===data.commander;
      const name=slot.holder||'Vacant';
      const role=[slot.callsign,slot.name,'#'+(slot.index+1)].filter(Boolean).join(' · ');
      if(filter && !(name+' '+role).toLowerCase().includes(filter))continue;
      const row=document.createElement('div'),identity=document.createElement('div');
      const player=document.createElement('strong'),details=document.createElement('small');
      player.textContent=name;details.textContent=role;
      identity.append(player,details);row.append(identity);
      if(command) {
        const badge=document.createElement('strong');badge.textContent='CO';badge.className='co-badge';row.append(badge);
      }else{
        if(data.canAssign)row.append(action('command','Assign CO · '+name+' · '+role,()=>assign(slot.index)));
        if(slot.holder || slot.granted) {
          const toggle=action(slot.granted?'view':'hidden',(slot.granted?'Revoke access for ':'Grant access to ')+name+' · '+role,async()=>{
            if(applying)return;
            applying=true;list.inert=true;
            try{
              const path='/roster/'+slot.index+'/briefing-access?revision='+data.eventRevision+'&granted='+!slot.granted+
                (slot.claimId?'&claimId='+encodeURIComponent(slot.claimId):'');
              await write(path,null);
              slot.granted=!slot.granted;members();
              list.querySelector('[data-holder="'+slot.index+'"]')?.focus({preventScroll:true});
            }catch(error){status.textContent=error.message;}
            finally{applying=false;list.inert=false;}
          });
          toggle.dataset.holder=slot.index;
          toggle.setAttribute('aria-pressed',String(slot.granted));row.append(toggle);
        }
      }
      list.append(row);
    }
    if(!list.childElementCount) status.textContent=filter?'No matching players or slots.':'No other players have reserved a slot.';
  }
  if(data.canGrant){
    $('openAccess').hidden=false;
    $('openAccess').onclick=()=>{search.value='';members();access.showModal();search.focus();refresh();};
    search.oninput=members;
    if(location.hash==='#access')$('openAccess').click();
  }
  return {
    error:book.error,
    update(){if(access.open && !applying)members();},
    busy(value){orders.inert=value;access.inert=value;},
    close(){
      if(orders.open)orders.close();if(access.open)access.close();
      title.value='';content.value='';pages.replaceChildren();list.replaceChildren();
    }
  };
}
