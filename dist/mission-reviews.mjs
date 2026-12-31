const states = new Set(['ready','reviewed','link','sign_in','restricted']);
const directions = ['up','down'];

export function mountReviews(root, missionId) {
  const view = root.ownerDocument.defaultView;
  const endpoint = '/api/catalog/'+encodeURIComponent(missionId)+'/reviews';
  const find = selector => root.querySelector(selector);
  const choices = find('.review-choices'), status = find('.review-status'), link = find('.review-link');
  const confirm = find('.review-confirm'), cancel = find('.review-cancel'), retry = find('.review-retry');
  const buttons = [...root.querySelectorAll('[data-vote]')];
  let current, selected, busy = false;

  function render(message='') {
    root.hidden = false;
    root.setAttribute('aria-busy',String(busy));
    const state = current?.state;
    choices.hidden = !current;
    retry.hidden = !!current || busy;
    confirm.hidden = cancel.hidden = !selected;
    confirm.disabled = cancel.disabled = busy;
    link.hidden = state!=='sign_in' && state!=='link';
    if (!link.hidden) {
      link.href = state==='link' ? '/account.html#connections' :
        '/auth/discord?returnUrl='+encodeURIComponent('/missions?id='+missionId);
      link.textContent = state==='link' ? 'Connect Steam to review' : 'Sign in to review';
    }
    for (const button of buttons) {
      const vote = button.dataset.vote;
      const count = current?.[vote] ?? 0;
      const active = vote===(selected || current?.mine);
      button.querySelector('span').textContent = count.toLocaleString();
      button.setAttribute('aria-pressed',String(active));
      const label = 'Thumbs '+vote;
      button.setAttribute('aria-label',label+', '+count+(active && state==='reviewed' ? ', your review' : ''));
      button.title = active && state==='reviewed' ? 'Your review' : label;
      button.disabled = busy || state!=='ready';
    }
    if (selected) confirm.setAttribute('aria-label','Confirm permanent thumbs '+selected);
    status.textContent = message || (selected ? 'This review is permanent.' :
      state==='reviewed' ? (current.mine ? 'Reviewed' : 'Already reviewed') :
      state==='restricted' ? 'Reviews unavailable' : '');
  }

  async function read(response) {
    if (response.status===404) { busy=false; current=selected=null; root.hidden=true; return; }
    if (!response.ok && ![403,409].includes(response.status)) throw Error();
    const data = await response.json();
    if (!states.has(data?.state) || !directions.every(key=>Number.isSafeInteger(data[key]) && data[key]>=0)
        || (data.mine!=null && !directions.includes(data.mine))) throw Error();
    current=data;
    selected=null;
    busy=false;
    render();
  }

  async function load(recovering=false) {
    if (busy) return;
    busy=true;
    selected=null;
    if (current) render();
    try {
      const response=await view.fetch(endpoint,{cache:'no-store'});
      await read(response);
      if (recovering && current?.state==='ready') render('Review not saved. Try again.');
    } catch {
      busy=false;
      current=null;
      render(recovering ? 'Couldn’t verify your review.' : 'Reviews unavailable.');
    }
  }

  function abandon() {
    if (!selected || busy) return;
    const chosen=selected;
    selected=null;
    render();
    find('[data-vote="'+chosen+'"]').focus();
  }
  for (const button of buttons) button.addEventListener('click',()=>{
    if (busy || current?.state!=='ready') return;
    selected=button.dataset.vote;
    render();
  });
  root.addEventListener('keydown',event=>{
    if (event.key==='Escape' && selected) { event.preventDefault(); abandon(); }
  });
  cancel.addEventListener('click',abandon);
  retry.addEventListener('click',()=>load());
  confirm.addEventListener('click',async()=>{
    if (!selected || busy || current?.state!=='ready') return;
    busy=true;
    render('Saving…');
    try {
      const csrf=await view.fetch('/api/auth/csrf',{cache:'no-store'});
      if (!csrf.ok) throw Error();
      const {token}=await csrf.json();
      if (!token) throw Error();
      const response=await view.fetch(endpoint,{method:'POST',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':token},
        body:JSON.stringify({vote:selected})});
      await read(response);
    } catch {
      // Never repeat a write after a timeout. A different client might also have voted.
      busy=false;
      await load(true);
    }
  });
  view.addEventListener('pageshow',event=>{ if (event.persisted) void load(); });
  view.document.addEventListener('visibilitychange',()=>{
    if (!view.document.hidden && !busy && !selected) void load();
  });
  return load();
}
