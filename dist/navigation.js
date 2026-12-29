(()=>{
 let cleanup;
 window.mountNavigation=()=>{
  const header=document.querySelector('.quiet-header');if(!header||header.querySelector('.site-navigation'))return;
  cleanup?.abort();cleanup=new AbortController();const signal=cleanup.signal;
  const nav=document.createElement('nav');nav.className='site-navigation';nav.setAttribute('aria-label','Website pages');
  nav.innerHTML='<button type="button" class="pages-toggle" aria-expanded="false" aria-controls="sitePages">Explore <span aria-hidden="true">☰</span></button><div id="sitePages" class="pages-panel" hidden></div>';
  const brand=document.createElement('a');brand.className='quiet-brand';brand.href='/';brand.textContent='Global Conflicts';
  header.replaceChildren(brand,nav);const button=nav.querySelector('button'),panel=nav.querySelector('.pages-panel');let request=0,pinned=false,opened=false;
  // These public destinations ship with the header, so opening Explore needs no network round trip.
  const publicPages=[
    {label:'Home',href:'/'}, {label:'Account',href:'/account.html'},
    {label:'Events',href:'/events'}, {label:'Media',href:'/media'}, {label:'After Action Report',href:'/aar'}, {label:'Donations',href:'/donations.html'},
    {label:'Wiki',href:'https://github.com/Global-Conflicts-ArmA/gc-reforger-missions/wiki'}
  ];
  function render(pages){
    const existing=new Map([...panel.children].map(link=>[link.getAttribute('href'),link]));
    pages.forEach((page,index)=>{
      let link=existing.get(page.href);
      if(!link){
        link=document.createElement('a');link.href=page.href;
        if(link.origin!==location.origin){link.target='_blank';link.rel='noopener';}
        const path=location.pathname;
        if(path===page.href)link.setAttribute('aria-current','page');
        else if((page.href==='/aar' && /^\/(missions|sessions|players|playback)(\/|$)/.test(path)) ||
                (page.href==='/admin' && path.startsWith('/admin/')))link.setAttribute('aria-current','location');
      }
      if(link.textContent!==page.label)link.textContent=page.label;
      if(panel.children[index]!==link)panel.insertBefore(link,panel.children[index]||null);
      existing.delete(page.href);
    });
    for(const link of existing.values())link.remove();
  }
  let pending;
  async function refresh(){
    const version=++request;
    try{
      pending ||= fetch('/api/navigation',{cache:'no-store',signal})
        .then(response=>{if(!response.ok)throw Error();return response.json();})
        .finally(()=>{pending=null;});
      const pages=await pending;
      if(version===request && !signal.aborted)render(pages);
    }catch{ /* Public links already work if the session check is unavailable. */ }
  }
  function open(){
    if(opened)return;
    opened=true;render(publicPages);panel.hidden=false;button.setAttribute('aria-expanded','true');refresh();
  }
  function close(){opened=false;++request;pinned=false;panel.hidden=true;button.setAttribute('aria-expanded','false');}
  button.addEventListener('click',()=>{if(pinned)close();else{open();pinned=true;}});
  nav.addEventListener('pointerenter',event=>{if(event.pointerType==='mouse')open();});nav.addEventListener('pointerleave',()=>{if(!nav.contains(document.activeElement))close();});
  nav.addEventListener('focusout',event=>{if(!nav.contains(event.relatedTarget))close();});
  nav.addEventListener('keydown',event=>{if(event.key==='Escape'){close();button.focus();}});
  document.addEventListener('click',event=>{if(!nav.contains(event.target))close();},{signal});
  window.addEventListener('pageshow',event=>{if(event.persisted){close();panel.replaceChildren();}},{signal});
 };
 window.mountNavigation();
})();


