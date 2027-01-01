(()=>{
 let cleanup;
 window.mountNavigation=()=>{
  const header=document.querySelector('.quiet-header');if(!header||header.querySelector('.site-navigation'))return;
  cleanup?.abort();cleanup=new AbortController();const signal=cleanup.signal;
  const nav=document.createElement('nav');nav.className='site-navigation';nav.setAttribute('aria-label','Website pages');
  nav.innerHTML='<button type="button" class="pages-toggle" aria-expanded="false" aria-controls="sitePages">Explore <span aria-hidden="true">☰</span></button><div id="sitePages" class="pages-panel" hidden></div>';
  const brand=document.createElement('a');brand.className='quiet-brand';brand.href='/';brand.textContent='Global Conflicts';
  brand.setAttribute('aria-label','Global Conflicts home');
  header.replaceChildren(brand,nav);const button=nav.querySelector('button'),panel=nav.querySelector('.pages-panel');let pinned=false,opened=false;
  // These public destinations ship with the header, so opening Explore needs no network round trip.
  const publicPages=[
    {label:'Events',href:'/events'}, {label:'Missions',href:'/missions'}, {label:'Mods',href:'/server-mods'},
    {label:'After Action Report',href:'/aar'}, {label:'Media',href:'/media'},
    {label:'Donations',href:'/donations.html'}, {label:'Account',href:'/account.html'}
  ];
  // The full-screen viewer has no visible brand link.
  if(document.body.matches('.playback-page:not(.briefing-page)'))publicPages.unshift({label:'Home',href:'/'});
  const icons={
    '/':'M3 10 12 3l9 7v11h-6v-7H9v7H3Z',
    '/server-mods':'M12 3 2 8l10 5 10-5-10-5ZM2 12l10 5 10-5M2 16l10 5 10-5',
    '/account/player':'M3 19h18M5 15v-5m7 5V3m7 12V7',
    '/account.html':'M16 7a4 4 0 1 1-8 0 4 4 0 1 1 8 0M4 21v-2a8 6 0 0 1 16 0v2',
    '/events':'M3 5h18v16H3ZM3 10h18M8 3v4m8-4v4',
    '/missions':'M2 5l7-2 6 3 7-2v15l-7 2-6-3-7 2ZM9 3v15m6-12v15',
    '/media':'M3 4h18v16H3ZM3 17l5-5 4 4 4-5 5 6M10 9a1 1 0 1 1-2 0 1 1 0 1 1 2 0',
    '/aar':'M4 3v18h17M9 16v-4m5 4V6m5 10V9',
    '/donations.html':'M12 21 3.6 12A5.5 5.5 0 0 1 12 5a5.5 5.5 0 0 1 8.4 7Z',
    '/admin':'M12 2 3 6v6q0 6 9 10 9-4 9-10V6ZM8 12l3 3 5-6'
  };
  function render(pages){
    const existing=new Map([...panel.children].map(link=>[link.getAttribute('href'),link]));
    pages.forEach((page,index)=>{
      let link=existing.get(page.href);
      if(!link){
        link=document.createElement('a');link.href=page.href;
        if(link.origin!==location.origin){link.target='_blank';link.rel='noopener';}
        const path=location.pathname;
        if(path===page.href)link.setAttribute('aria-current','page');
        else if((page.href==='/aar' && /^\/(sessions|players|playback)(\/|$)/.test(path)) ||
                (page.href!=='/' && path.startsWith(page.href+'/')))link.setAttribute('aria-current','location');
        const svg=document.createElementNS('http://www.w3.org/2000/svg','svg');
        svg.setAttribute('viewBox','0 0 24 24');svg.setAttribute('aria-hidden','true');
        const line=document.createElementNS(svg.namespaceURI,'path');
        line.setAttribute('d',icons[page.href] || 'M14 3h7v7M21 3 10 14m0-9H4v15h15v-6');
        svg.append(line);link.append(svg,document.createElement('span'));
      }
      if(link.lastChild.textContent!==page.label)link.lastChild.textContent=page.label;
      if(panel.children[index]!==link)panel.insertBefore(link,panel.children[index]||null);
      existing.delete(page.href);
    });
    for(const link of existing.values())link.remove();
    document.dispatchEvent(new CustomEvent('gc-navigation'));
  }
  // Reuse the last menu for this sign-in, including the first paint after a
  // break or in a new tab. This lifetime only controls the displayed links.
  // The much shorter refresh interval and server authorization are independent.
  const cacheKey='gc.menu.2';
  const displayLifetime=30*86400000;
  function displayCookie(key){
    try{return document.cookie.split(';').map(c=>c.trim()).find(c=>c.startsWith(key+'='))?.slice(key.length+1)||'';}
    catch{return '';}
  }
  function scope(){
    const id=displayCookie('__Host-GC.Menu');
    return /^[a-f0-9]{32}$/.test(id)?id:'';
  }
  let marker=scope(),checked=0,pending,version=0;
  function show(hints){
    const pages=publicPages.map(p=>p.href==='/account.html' && hints?.guest?{...p,label:'Sign in'}:p);
    if(hints?.stats)pages.splice(pages.length-1,0,{label:'My stats',href:'/account/player'});
    if(hints?.admin)pages.push({label:'Administration',href:'/admin'});
    render(pages);
  }
  function restore(){
    marker=scope();checked=0;version++;pending=null;
    let recent;
    if(marker)for(const key of ['sessionStorage','localStorage']){
      try{
        const saved=JSON.parse(window[key].getItem(cacheKey));
        if(saved?.marker===marker && Number.isFinite(saved.at) && saved.at<=Date.now() &&
          saved.at>Date.now()-displayLifetime && (!recent||saved.at>recent.at))
          recent=saved;
      }catch{ /* Storage may be disabled. */ }
    }
    if(recent){checked=recent.at;show(recent);return;}
    show({admin:!!marker && displayCookie('__Host-GC.FirstMenu')===marker});
  }
  async function refresh(force=false){
    if(marker!==scope())restore();
    if(pending || (!force && checked && Date.now()-checked<20000))return;
    const id=++version;
    try{
      pending=fetch('/api/navigation',{cache:'no-store',signal});
      const response=await pending;
      if(!response.ok)throw Error();
      const pages=await response.json();
      if(id!==version || signal.aborted)return;
      if(marker && marker!==scope()){restore();return;}
      checked=Date.now();marker=scope();
      const hints={at:checked,marker,stats:pages.some(p=>p.href==='/account/player'),admin:pages.some(p=>p.href==='/admin'),
        guest:pages.some(p=>p.href==='/account.html'&&p.label==='Sign in')};
      show(hints);
      for(const key of ['sessionStorage','localStorage']){
        try{
          if(marker)window[key].setItem(cacheKey,JSON.stringify(hints));
          else window[key].removeItem(cacheKey);
        }catch{ /* The current page can still use the server response. */ }
      }
    }catch{
      // A transient outage is not a sign-out. Preserve only this login's display hints.
      if(id===version && !signal.aborted && marker!==scope())restore();
    }finally{if(id===version)pending=null;}
  }
  function open(){
    if(opened)return;
    opened=true;refresh();panel.hidden=false;button.setAttribute('aria-expanded','true');
  }
  function close(){opened=false;pinned=false;panel.hidden=true;button.setAttribute('aria-expanded','false');}
  button.addEventListener('click',()=>{if(pinned)close();else{open();pinned=true;}});
  nav.addEventListener('pointerenter',event=>{if(event.pointerType==='mouse')open();});nav.addEventListener('pointerleave',()=>{if(!nav.contains(document.activeElement))close();});
  nav.addEventListener('focusout',event=>{if(!nav.contains(event.relatedTarget))close();});
  nav.addEventListener('keydown',event=>{
    if(event.key==='Escape'){close();button.focus();return;}
    if(!['ArrowDown','ArrowUp'].includes(event.key))return;
    event.preventDefault();open();
    const links=[...panel.children],i=links.indexOf(document.activeElement);
    const next=event.key==='ArrowDown'?i+1:(i<=0?links.length-1:i-1);
    links[next%links.length]?.focus();
  });
  document.addEventListener('click',event=>{if(!nav.contains(event.target))close();},{signal});
  window.addEventListener('pageshow',event=>{if(event.persisted){close();restore();refresh(true);}},{signal});
  document.addEventListener('visibilitychange',()=>{if(!document.hidden)refresh();},{signal});
  restore();refresh();
 };
 window.mountNavigation();
})();


