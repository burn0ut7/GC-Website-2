(()=>{
 let cleanup;
 window.mountNavigation=()=>{
  const header=document.querySelector('.quiet-header');if(!header||header.querySelector('.site-navigation'))return;
  cleanup?.abort();cleanup=new AbortController();const signal=cleanup.signal;
  const nav=document.createElement('nav');nav.className='site-navigation';nav.setAttribute('aria-label','Website pages');
  nav.innerHTML='<button type="button" class="pages-toggle" aria-expanded="false" aria-controls="sitePages">Explore pages <span aria-hidden="true">☰</span></button><div id="sitePages" class="pages-panel" hidden></div>';
  const brand=document.createElement('a');brand.className='quiet-brand';brand.href='/';brand.textContent='Global Conflicts';
  header.replaceChildren(brand,nav);const button=nav.querySelector('button'),panel=nav.querySelector('.pages-panel');let request=0,pinned=false,opened=false;
  async function refresh(){
    const version=++request;
    const message=document.createElement('p');
    try{
      const response=await fetch('/api/navigation',{cache:'no-store'});
      if(!response.ok)throw Error();
      const pages=await response.json();
      if(version!==request)return;
      panel.replaceChildren();
      for(const page of pages){
        const link=document.createElement('a');
        link.href=page.href;
        if(link.origin!==location.origin){
          link.target='_blank';
          link.rel='noopener';
        }
        link.textContent=page.label;
        const path=location.pathname;
        if(path===page.href)link.setAttribute('aria-current','page');
        else if((page.href==='/aar' && /^\/(missions|sessions|players|playback)(\/|$)/.test(path)) ||
                (page.href==='/admin' && path.startsWith('/admin/')))link.setAttribute('aria-current','location');
        panel.append(link);
      }
      panel.hidden=false;
    }catch{
      if(version!==request)return;
      message.textContent='Pages unavailable. Close and try again.';
      panel.replaceChildren(message);panel.hidden=false;
    }
  }
  function open(){if(opened)return;opened=true;button.setAttribute('aria-expanded','true');refresh();}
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


