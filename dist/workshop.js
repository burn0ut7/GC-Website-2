(() => {
  const byId = id => document.getElementById(id);
  const endpoint = '/api/admin/workshop';
  const edits = new Map();
  const chosen = new Set();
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
    if (action === 'activate' && !confirm('Make build ' + job.id.slice(0,8) + ' available to everyone on Server mods? Confirm the server and a PC client have tested this build.')) return;
    if (action === 'disable' && !confirm('Stop manual downloads and show Workshop instructions only? Players should remove their manual launch options.')) return;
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
  function duration(seconds) {
    const n = Math.max(1,Math.round(seconds));
    const h = Math.floor(n/3600), m = Math.floor(n/60)%60, s = n%60;
    return [h && h+'h',m && m+'m',s && s+'s'].filter(Boolean).join(' ');
  }
  function timeline(parent,entries,key) {
    if (!entries?.length) return;
    const details = add(parent,'details',null,'events');
    details.open = openLogs.has(key);
    details.ontoggle = () => {
      if (details.isConnected) details.open ? openLogs.add(key) : openLogs.delete(key);
    };
    add(details,'summary','Recent activity');
    for (const entry of entries.slice().reverse()) {
      const line = add(details,'div');
      add(line,'time',new Date(entry.at).toLocaleTimeString());
      add(line,'span',entry.message);
    }
  }
  const openLogs = new Set();
  function draw({mods, status}) {
    const {agent,jobs,run,steamcmd} = status;
    const running = ['requested','running'].includes(run?.state);
    const blocked = jobs.some(j=>['requested','comparing','queued','packing','uploading','verify'].includes(j.state) || (j.state==='draft' && !j.run_id));
    const occupied = running || status.dispatch || jobs.some(j=>['queued','packing','uploading'].includes(j.state));
    const channel = status.manual || {packages:[]};
    const previous = channel.active || '00000000-0000-0000-0000-000000000000';
    byId('channel').textContent = channel.active ? 'Manual downloads enabled · ' + previous.slice(0,8) : 'Workshop only · Default';
    const selection = byId('selection');
    if (!selection.datasetReady) {
      selection.datasetReady = true;
      for (const mod of mods) {
        const label = add(selection,'label');
        const check = add(label,'input');
        check.type = 'checkbox';
        check.checked = true;
        chosen.add(mod.key);
        add(label,'span',' '+mod.key);
        check.onchange = () => {
          if (check.checked) chosen.add(mod.key); else chosen.delete(mod.key);
          byId('manual').disabled = !chosen.size;
        };
      }
    }
    selection.disabled = !!(occupied || (agent && (!steamcmd || !status.fullTest)));
    byId('manual').disabled = selection.disabled || !chosen.size;
    byId('manual').onclick = () => send({key:[...chosen].join(',')},'manual');
    byId('disable').hidden = !channel.active;
    byId('disable').onclick = () => send({key:'all'},'disable',{revision:previous});
    const list = byId('packages');
    list.replaceChildren();
    for (const p of channel.packages) {
      const card = add(list,'article');
      add(card,'h3', (p.id === previous ? 'Active · ' : '') + p.id.slice(0,8) + ' · ' + new Date(p.built_at).toLocaleString());
      const revisions = add(card,'p');
      for (const mod of mods) {
        const sha = p.revisions[mod.key];
        if (!sha) { add(revisions,'span',mod.key+' installed · '); continue; }
        link(revisions,mod.key+' '+sha.slice(0,8)+' ', 'https://github.com/'+mod.repository+'/commit/'+sha);
      }
      const checksum = add(card,'small','SHA-256 '+p.sha256);
      checksum.style.overflowWrap = 'anywhere';
      add(card,'pre','.\\GC-Mod-Updater.ps1 -PreviewZip ".\\GC-PC-'+p.id.replaceAll('-','')+'.zip" -PreviewDigest '+p.sha256);
      const actions = add(card,'div','','actions');
      link(actions,'Download private ZIP · '+(p.bytes/1048576).toFixed(1)+' MiB',endpoint+'/manual/'+p.id);
      if (p.id !== previous) add(actions,'button',channel.active ? 'Switch to this build' : 'Enable manual downloads').onclick =
        () => send({key:'all'},'activate',{id:p.id,revision:previous});
    }
    byId('scan').disabled = !!(occupied || blocked || (agent && (!steamcmd || !status.fullTest)));
    byId('rehearse').disabled = byId('scan').disabled;
    byId('rehearse').onclick = () => send({key:'all'},'rehearse');
    byId('sync').disabled = byId('scan').disabled || agent === 'test';
    byId('scan').onclick = () => send({key:'all'},'scan');
    byId('sync').onclick = () => send({key:'all'},'sync');
    const timings = status.timings || {};
    const active = jobs.find(j=>['packing','uploading','queued'].includes(j.state));
    const progress = byId('progress');
    progress.replaceChildren();
    byId('run').textContent = run && (!active || running) ? [new Date(run.created_at).toLocaleString(),
      run.manual?'Manual PC build':run.publish?'Publish':run.test_packages?'Test':'Scan',run.state,run.elapsed!=null && duration(run.elapsed),run.detail].filter(Boolean).join(' · ') : '';
    if (active) {
      const average = timings[active.mod]?.average_seconds;
      const parts = ['GC '+active.mod,active.detail];
      if (active.elapsed != null) {
        parts.push(duration(active.elapsed)+' elapsed');
        if (!active.dry_run && average) parts.push(average>active.elapsed ?
          'About '+duration(average-active.elapsed)+' remaining for this mod' : 'Taking longer than average');
      }
      add(progress,'strong',parts.join(' · '));
    }
    const pending = jobs.filter(j=>j.run_id===run?.id && run?.id && !j.estimated &&
      (j.state==='draft' || (['packing','uploading'].includes(j.state) && !j.dry_run)));
    if (pending.length && (!running || (run.publish && !jobs.some(j=>j.run_id===run.id && j.state==='comparing')))) {
      const known = pending.filter(j=>timings[j.mod]?.average_seconds);
      const total = known.reduce((sum,j)=>sum+Math.max(0,timings[j.mod].average_seconds-(j.elapsed||0)),0);
      const overdue = known.some(j=>j.elapsed>=timings[j.mod].average_seconds);
      const partial = known.length!==pending.length || overdue;
      if (!overdue || total>0) add(progress,'p',total ? 'Estimated publish time for '+known.length+' of '+pending.length+' pending mods · about '+duration(total)+
        (partial?' (partial estimate)':'') : 'Publish estimate pending timed releases for these mods.');
    }
    byId('timeline').replaceChildren();
    if (!active || running) timeline(byId('timeline'),run?.activity,run?.id);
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
      const stats = timings[mod.key] || {};
      const metrics = add(card,'div',null,'timings');
      function metric(title,value) {
        const item = add(metrics,'div');
        add(item,'small',title);
        add(item,'strong',value);
      }
      metric('Estimated publish time',stats.samples ? 'About '+duration(stats.average_seconds) : 'Awaiting first timed publish');
      metric('Last published',stats.last_published ? new Date(stats.last_published).toLocaleString() : 'Awaiting Workshop check');
      metric('Last timed publish',stats.last_seconds!=null ? duration(stats.last_seconds) : 'No timing yet');
      if (stats.last_test!=null) metric('Last test build',duration(stats.last_test));
      if (stats.samples) add(card,'small','Average of '+stats.samples+' verified '+(stats.samples===1?'publish':'publishes')+' · Includes build, upload and confirmation. Excludes Steam updates and queue time.');
      const repo = 'https://github.com/' + mod.repository;
      const source = add(card,'p');
      link(source, mod.repository + ' · ' + mod.branch, repo + '/tree/' + mod.branch);
      if (job?.revision) link(source, ' / ' + job.revision.slice(0,12), repo + '/commit/' + job.revision);
      if (job?.baseline && job.baseline !== job.revision) link(source, ' · Compare changes', repo + '/compare/' + job.baseline + '...' + job.revision);
      if (job) add(card,'p',(job.version ? 'v' + job.version + ' · ' : '') + job.state + ' — ' + job.detail,
        (job.estimated && job.state === 'draft') || ['failed','verify'].includes(job.state) ? 'warning' : '');
      timeline(card,job?.activity,job?.id);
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
      const at = job.state==='published' && job.workshop_at ? job.workshop_at : job.updated_at || job.created_at;
      add(d,'summary',[new Date(at).toLocaleString(),'GC '+job.mod,job.state,job.version,job.revision?.slice(0,12),
        job.publish_seconds!=null && duration(job.publish_seconds)].filter(Boolean).join(' · '));
      add(d,'p',job.detail); add(d,'pre',job.notes);
    }
    if (!byId('history').children.length) add(byId('history'),'p','No completed releases yet.');
  }
  async function refresh() {
    const editing = () => document.activeElement?.tagName === 'TEXTAREA' && !document.activeElement.readOnly;
    if (busy || editing()) return;
    busy = true;
    try {
      const r = await fetch(endpoint,{cache:'no-store'});
      if (!r.ok) throw Error('Could not load releases (' + r.status + ').');
      const text = await r.text();
      if (last !== text && !editing()) { draw(JSON.parse(text)); last = text; }
    } catch(e) { byId('notice').textContent = e.message; }
    finally { busy = false; }
  }
  byId('reload').onclick = refresh;
  refresh();
  setInterval(()=>{ if (!document.hidden) refresh(); },6000);
})();
