const states = new Set(['ready','reviewed','link','sign_in','restricted']);
const directions = ['up','down'];

export function mountReviews(root, missionId) {
  const view = root.ownerDocument.defaultView;
  const endpoint = '/api/catalog/'+encodeURIComponent(missionId)+'/reviews';
  const find = selector => root.querySelector(selector);
  const choices = find('.review-choices'), status = find('.review-status'), link = find('.review-link');
  const confirm = find('.review-confirm'), cancel = find('.review-cancel'), retry = find('.review-retry');
  const buttons = [...root.querySelectorAll('[data-vote]')];
  const note=find('.review-note'), body=note.querySelector('textarea'), add=find('.review-add'), count=find('.review-count');
  const feedback=view.document.getElementById('missionComments');
  const stream=feedback.querySelector('.comment-stream'), more=feedback.querySelector('.comment-more');
  const commentsStatus=feedback.querySelector('.comment-message');
  let current,selected,busy=false,sequence=0;

  async function token(){
    const response=await view.fetch('/api/auth/csrf',{cache:'no-store'});
    if(!response.ok)throw Error();
    const {token}=await response.json();
    if(!token)throw Error();
    return token;
  }

  function commentRow(item){
    const d=view.document;
    const article=d.createElement('article'), header=d.createElement('header');
    const author=d.createElement('strong'), when=d.createElement('time'), text=d.createElement('p');
    author.textContent=item.name;
    when.dateTime=item.at;
    when.textContent=new Date(item.at).toLocaleDateString();
    text.textContent=item.body;
    text.dir='auto';
    header.append(author,when);
    if(item.canRemove){
      const remove=d.createElement('button');
      remove.type='button';
      remove.title='Remove comment';
      remove.setAttribute('aria-label','Remove comment by '+item.name);
      const svg=d.createElementNS('http://www.w3.org/2000/svg','svg');
      const path=d.createElementNS(svg.namespaceURI,'path');
      svg.setAttribute('viewBox','0 0 24 24');
      svg.setAttribute('aria-hidden','true');
      path.setAttribute('d','M4 6h16M9 6V3h6v3M6 6l1 15h10l1-15M10 10v7m4-7v7');
      svg.append(path);remove.append(svg);
      remove.onclick=async()=>{
        if(!view.confirm('Remove this comment? The review stays permanent.'))return;
        remove.disabled=true;
        try{
          const result=await view.fetch(endpoint+'/comments/'+encodeURIComponent(item.id),{
            method:'DELETE',headers:{'X-CSRF-TOKEN':await token()}});
          if(!result.ok)throw Error();
          if(selected){current.comments--;render();await refreshComments();}
          else await load();
        }catch{
          commentsStatus.textContent='Couldn’t remove the comment.';
          remove.disabled=false;
        }
      };
      header.append(remove);
    }
    article.append(header,text);
    return article;
  }

  async function refreshComments(append=false){
    const serial=++sequence;
    feedback.hidden=!current?.comments;
    more.disabled=true;
    commentsStatus.textContent='';
    if(!append)stream.replaceChildren();
    if(feedback.hidden)return;
    try{
      const response=await view.fetch(endpoint+'/comments?offset='+stream.childElementCount,{cache:'no-store'});
      if(!response.ok)throw Error();
      const page=await response.json();
      if(serial!==sequence)return;
      stream.append(...page.items.map(commentRow));
      more.hidden=!page.more;more.disabled=false;
      more.textContent='More comments';
    }catch{
      if(serial!==sequence)return;
      more.textContent='Retry';more.hidden=more.disabled=false;
      commentsStatus.textContent='Feedback unavailable.';
    }
  }
  more.onclick=()=>refreshComments(true);
  body.addEventListener('input',()=>{confirm.disabled=busy || (selected==='comment' && !body.value.trim());});
  add.addEventListener('click',()=>{
    if(busy || !current?.canComment || current.state!=='reviewed')return;
    selected='comment';render();body.focus();
  });

  function render(message='') {
    root.hidden = false;
    root.setAttribute('aria-busy',String(busy));
    const state = current?.state;
    choices.hidden = !current;
    retry.hidden = !!current || busy;
    confirm.hidden = cancel.hidden = !selected;
    note.hidden=!selected || !current?.canComment;
    body.placeholder=selected==='comment'?'Write a comment':'Optional comment';
    body.disabled=busy || note.hidden;
    add.hidden=state!=='reviewed' || !current?.canComment || !!selected;
    add.disabled=busy;
    count.hidden=!current?.comments;
    count.querySelector('span').textContent=current?.comments??0;
    count.setAttribute('aria-label','Mission feedback, '+(current?.comments??0)+' comments');
    confirm.disabled=busy || (selected==='comment' && !body.value.trim());
    cancel.disabled=busy;
    link.hidden = state!=='sign_in' && state!=='link';
    if (!link.hidden) {
      link.href = state==='link' ? '/account.html#connections' :
        '/auth/discord?returnUrl='+encodeURIComponent('/missions?id='+missionId);
      link.textContent = state==='link' ? 'Connect Steam to review' : 'Sign in to review';
    }
    for (const button of buttons) {
      const vote = button.dataset.vote;
      const count = current?.[vote] ?? 0;
      const active = vote===(selected==='comment' ? current?.mine : selected || current?.mine);
      button.querySelector('span').textContent = count.toLocaleString();
      button.setAttribute('aria-pressed',String(active));
      const label = 'Thumbs '+vote;
      button.setAttribute('aria-label',label+', '+count+(active && state==='reviewed' ? ', your review' : ''));
      button.title = active && state==='reviewed' ? 'Your review' : label;
      button.disabled = busy || state!=='ready';
    }
    if (selected) {
      confirm.title=selected==='comment'?'Publish comment':'Confirm permanent thumbs '+selected;
      confirm.setAttribute('aria-label',confirm.title);
    }
    status.textContent = message || (selected==='comment' ? 'One comment per review.' : selected ? 'This review is permanent.' :
      state==='reviewed' ? (current.mine ? 'Reviewed' : 'Already reviewed') :
      state==='restricted' ? 'Reviews unavailable' : '');
  }

  async function read(response) {
    if (response.status===404) { busy=false; current=selected=null; root.hidden=true; await refreshComments(); return; }
    if (!response.ok && ![403,409].includes(response.status)) throw Error();
    const data = await response.json();
    if (!states.has(data?.state) || !directions.every(key=>Number.isSafeInteger(data[key]) && data[key]>=0)
        || (data.mine!=null && !directions.includes(data.mine))) throw Error();
    const commentConflict=response.status===409 && !!body.value.trim();
    current=data;
    if(response.status===201 || !current.canComment)body.value='';
    selected=null;
    busy=false;
    render(commentConflict ? 'Already reviewed. Comment not sent.' : '');
    await refreshComments();
  }

  async function load(recovering=false) {
    if (busy) return;
    busy=true;
    selected=null;
    if (current) render();
    try {
      const response=await view.fetch(endpoint,{cache:'no-store'});
      await read(response);
      if (recovering && (current?.state==='ready' || current?.canComment && body.value.trim())) render('Not saved. Try again.');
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
    body.value='';
    (chosen==='comment'?add:find('[data-vote="'+chosen+'"]')).focus();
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
    if (!selected || busy || (selected==='comment' ? !current?.canComment : current?.state!=='ready')) return;
    const comment=note.hidden ? '' : body.value.trim();
    if(selected==='comment' && !comment)return;
    busy=true;
    render('Saving…');
    try {
      const response=await view.fetch(endpoint,{method:'POST',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':await token()},
        body:JSON.stringify(comment ? {vote:selected,comment} : {vote:selected})});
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
