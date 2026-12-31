(() => {
  const byId = id => document.getElementById(id);
  const endpoint = '/api/admin/workshop';
  const edits = new Map();
  let busy = false, last = '';
  function add(parent, tag, text, cls) {
    const el = document.createElement(tag);
    if (text) el.textContent = text;
    if (cls) el.className = cls;
    parent.append(el);
    return el;
  }
  function link(parent, text, href) {
    const a = add(parent, 'a', text);
    a.href = href; a.target = '_blank'; a.rel = 'noopener noreferrer';
  }
  async function send(mod, action, job, notes) {
    if (busy) return;
    if (action === 'baseline' && !confirm('I verified GC ' + mod.key + ' ' + job.revision.slice(0,12) + ' matches Workshop v' + job.version + '. Save this starting point without uploading?')) return;
    if (action === 'sync' && !confirm('Update the game and Tools, fetch the latest dev commits and publish changed mods with generated notes? New commits since your last scan are included. Unconfirmed mods will be skipped.')) return;
    if (['scan','rehearse','sync'].includes(action) && edits.size && !confirm('A new scan replaces batch drafts, including your unsaved edits. Continue?')) return;
    if (action === 'publish' && job.baseline === job.revision && !confirm('No commits since the last Workshop update. This may replace newer content with an older build. Continue?')) return;
    if (action === 'publish' && !confirm('Publish GC ' + mod.key + ' from ' + job.revision.slice(0,12) + ' to the live Workshop?')) return;
    if (action === 'abandon' && !confirm('I checked Workshop and confirmed that this upload did not publish. Close the release?')) return;
    busy = true;
    try {
      const csrf = await fetch('/api/auth/csrf',{cache:'no-store'});
      const {token} = await csrf.json();
      const response = await fetch(endpoint,{method:'POST', headers:{'X-CSRF-TOKEN':token,'Content-Type':'application/json'},
        body:JSON.stringify({mod:mod.key, action, id:job?.id ?? '00000000-0000-0000-0000-000000000000', revision:job?.revision, notes,
          website:true,steamUser:byId('steam-user').value?.trim() || undefined})});
      if (!response.ok) throw Error(response.status === 409 ? 'Release or publisher changed. Refresh before retrying.' : 'Request failed (' + response.status + ').');
      edits.delete(job?.id);
      if (['scan','rehearse','sync'].includes(action)) edits.clear();
      byId('notice').textContent = '';
      last = '';
    } catch (e) { byId('notice').textContent = e.message; }
    finally { busy = false; }
    await refresh();
  }
  function draw({mods, status}) {
    const {agent,jobs,run,steamcmd} = status;
    const running = ['requested','running'].includes(run?.state);
    const blocked = jobs.some(j=>['requested','comparing','queued','packing','uploading','verify'].includes(j.state) || (j.state==='draft' && !j.run_id));
    const occupied = running || status.dispatch || jobs.some(j=>['queued','packing','uploading'].includes(j.state));
    byId('scan').disabled = !!(occupied || blocked || (agent && (!steamcmd || !status.fullTest)));
    byId('rehearse').disabled = byId('scan').disabled;
    byId('rehearse').onclick = () => send({key:'all'},'rehearse');
    byId('sync').disabled = byId('scan').disabled || agent === 'test';
    byId('scan').onclick = () => send({key:'all'},'scan');
    byId('sync').onclick = () => send({key:'all'},'sync');
    byId('run').textContent = run ? [new Date(run.created_at).toLocaleString(),run.publish?'Publish':run.test_packages?'Test':'Scan',run.state,run.detail].join(' · ') : '';
    byId('availability').textContent = occupied ? 'Follow progress here. This page refreshes automatically.' :
      agent && (!steamcmd || !status.fullTest) ? 'An older or desktop-only publisher is connected. Disconnect it to use website startup.' :
      blocked ? 'Finish individual drafts or resolve pending jobs first.' :
      'Each run refreshes batch drafts. For custom notes, use Publish update on an individual draft.';
    byId('agent').textContent = agent === 'publish' ? 'Publisher connected · approvals enabled' :
      agent === 'test' ? 'Test mode · uploads disabled' : status.dispatch ? 'Website job in progress' : 'Publisher starts on demand';
    byId('mods').replaceChildren(); byId('history').replaceChildren();
    for (const mod of mods) {
      const job = jobs.find(j => j.mod === mod.key);
      const card = add(byId('mods'),'section');
      const bar = add(card,'div',null,'bar');
      add(bar,'h2','GC ' + mod.key);
      link(bar,'Workshop ↗','https://reforger.armaplatform.com/workshop/' + mod.id + '/changelog');
      const repo = 'https://github.com/' + mod.repository;
      const source = add(card,'p');
      link(source, mod.repository + ' · ' + mod.branch, repo + '/tree/' + mod.branch);
      if (job?.revision) link(source, ' / ' + job.revision.slice(0,12), repo + '/commit/' + job.revision);
      if (job?.baseline && job.baseline !== job.revision) link(source, ' · Compare changes', repo + '/compare/' + job.baseline + '...' + job.revision);
      if (job) add(card,'p',(job.version ? 'v' + job.version + ' · ' : '') + job.state + ' — ' + job.detail,
        (job.estimated && job.state === 'draft') || ['failed','verify'].includes(job.state) ? 'warning' : '');
      let field;
      if (job?.state === 'draft') {
        if(job.estimated) add(card,'small',job.baseline === job.revision
          ? 'No commits since the Workshop release. This branch may be older than the live mod. Verify the exact source before confirming or publishing.'
          : 'First comparison is approximate. Confirm the changes against the previous Workshop release.');
        field = add(card,'textarea');
        field.setAttribute('aria-label',mod.key + ' change notes');
        field.maxLength = 1800;
        field.value = edits.get(job.id) ?? job.notes;
        field.rows = Math.min(18,field.value.split('\n').length+1);
        field.oninput = () => edits.set(job.id,field.value);
      }
      const actions = add(card,'div',null,'actions');
      if (running) { if (field) field.readOnly = true; continue; }
      function button(text,action,disabled=false,primary=false) {
        const b = add(actions,'button',text,primary?'primary':'');
        b.disabled = disabled;
        b.onclick = () => send(mod,action,job,field?.value);
      }
      if (field) {
        if (job.estimated) button('Mark commit as already live','baseline');
        button('Test package','test',occupied);
        button('Publish update','publish',occupied || agent==='test',true);
      }
      if (['draft','requested','queued'].includes(job?.state)) button('Discard','cancel');
      if (job?.state === 'verify') {
        button('Recheck Workshop','recheck');
        button('Confirm upload failed','abandon');
      }
      if (!job || ['published','current','cancelled','failed'].includes(job.state)) button('Prepare draft','prepare');
    }
    for (const job of jobs.filter(j=>['published','failed','verify'].includes(j.state))) {
      const d = add(byId('history'),'details');
      add(d,'summary',[new Date(job.created_at).toLocaleString(),'GC '+job.mod,job.state,job.version,job.revision?.slice(0,12)].filter(Boolean).join(' · '));
      add(d,'p',job.detail); add(d,'pre',job.notes);
    }
    if (!byId('history').children.length) add(byId('history'),'p','No completed releases yet.');
  }
  async function refresh() {
    if (busy || document.activeElement?.tagName === 'TEXTAREA') return;
    busy = true;
    try {
      const r = await fetch(endpoint,{cache:'no-store'});
      if (!r.ok) throw Error('Could not load releases (' + r.status + ').');
      const text = await r.text();
      if (last !== text && document.activeElement?.tagName !== 'TEXTAREA') { draw(JSON.parse(text)); last = text; }
    } catch(e) { byId('notice').textContent = e.message; }
    finally { busy = false; }
  }
  byId('reload').onclick = refresh;
  refresh();
  setInterval(()=>{ if (!document.hidden) refresh(); },6000);
})();
