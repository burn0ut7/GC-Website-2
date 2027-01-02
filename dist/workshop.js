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
    if (action === 'build-install' && !confirm('Build '+mod.key.split(',').join(', ')+' and replace these server add-on folders? The original Workshop files will be saved. Players will receive the new versions through the updater.')) return;
    if (action === 'install' && !confirm('Replace the selected server add-on folders with this local build? Originals will be saved. Players will receive it through the normal updater. Standard Workshop hosting cannot use this build.')) return;
    if (action === 'restore' && !confirm('Restore the saved Workshop folders? Players must rerun the updater afterwards.')) return;
    if (action === 'disable' && !confirm('Stop manual downloads and show Workshop instructions only? Players should remove their manual launch options.')) return;
    if (action === 'baseline' && !confirm('I verified GC ' + mod.key + ' ' + job.revision.slice(0,12) + ' matches Workshop v' + job.version + '. Save this starting point without uploading?')) return;
    if (action === 'sync' && !confirm('Update the game and Tools, fetch Lobby main and the other four dev branches and publish changed mods with generated notes? New commits since your last scan are included. Unconfirmed mods will be skipped.')) return;
    if (['scan','rehearse','sync'].includes(action) && edits.size && !confirm('A new scan replaces batch drafts, including your unsaved edits. Continue?')) return;
    if (action === 'publish' && job.baseline === job.revision && !confirm('No commits since the last Workshop update. This may replace newer content with an older build. Continue?')) return;
    if (action === 'publish' && !confirm('Publish GC ' + mod.key + ' from ' + job.revision.slice(0,12) + ' to the live Workshop?')) return;
    if (action === 'abandon' && !confirm('I checked Workshop and confirmed that this upload did not publish. Close the release?')) return;
    busy = true;
    const feedback = byId(['build-install','install','restore'].includes(action)?'buildError':'notice');
    feedback.textContent = action==='build-install'?'Requesting a server build…':'';
    try {
      const csrf = await fetch('/api/auth/csrf',{cache:'no-store'});
      const {token} = await csrf.json();
      const response = await fetch(endpoint,{method:'POST', headers:{'X-CSRF-TOKEN':token,'Content-Type':'application/json'},
        body:JSON.stringify({mod:mod.key, action, id:job?.id ?? '00000000-0000-0000-0000-000000000000', revision:job?.revision, notes,
          website:true,steamUser:byId('steam-user').value?.trim() || undefined})});
      if (!response.ok) throw Error(response.status === 409 ? 'Release or publisher changed. Refresh before retrying.' : 'Request failed (' + response.status + ').');
      edits.delete(job?.id);
      if (['scan','rehearse','sync'].includes(action)) edits.clear();
      feedback.textContent = '';
      last = '';
    } catch (e) { feedback.textContent = e.message; }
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
  function mode(server) {
    byId('normalPanel').hidden = byId('normalDetails').hidden = server;
    byId('filesPanel').hidden = !server;
    byId('normalMode').setAttribute('aria-pressed',String(!server));
    byId('filesMode').setAttribute('aria-pressed',String(server));
  }
  byId('normalMode').onclick = () => mode(false);
  byId('filesMode').onclick = () => mode(true);
  let initial = true;
  function labelFor(job) {
    if (!job) return 'Not checked';
    if (job.state === 'draft') return job.estimated ? 'Needs review' : 'Update available';
    return ({current:'Up to date',published:'Up to date',requested:'Waiting',comparing:'Checking…',
      queued:'Queued',packing:'Building',uploading:'Publishing',verify:'Verify upload',
      failed:'Check failed',cancelled:'Check again'})[job.state] || 'Unknown';
  }
  function showBuild(build,channel,files) {
    const box=byId('buildStatus'), log=byId('buildLog');
    box.replaceChildren();
    log.replaceChildren();
    box.hidden=!build;
    if(!build)return;
    const saved=channel.packages.find(p=>p.id===build.id);
    const ready=build.state==='complete' && saved;
    const installing=ready && files.target===saved.id && ['requested','applying'].includes(files.state);
    const installed=ready && files.installed===saved.id;
    const title=installing?'Installing build '+saved.build_number:ready?'Build '+saved.build_number+(installed?' installed':' saved but not installed'):({
      requested:'Build queued',running:'Building server files',failed:'Build failed',
      complete:'Build finished · files unavailable'
    })[build.state] || 'Build status unknown';
    box.className=installing?'':installed?'current':['failed','complete'].includes(build.state)?'warning':'';
    add(box,'strong',title);
    add(box,'small',[(build.manual_mods||[]).join(', '),new Date(build.created_at).toLocaleString(),
      build.elapsed!=null && duration(build.elapsed)].filter(Boolean).join(' · '));
    const steps=build.activity||[];
    if(build.state==='failed'){
      const prior=steps.at(-2)?.message;
      if(prior)add(box,'p','Last step: '+prior);
    }
    const legacy=build.detail==='Stopped while building the manual package. No further uploads.';
    add(box,'p',installing?'Replacing the selected server folders. Keep the server stopped.':ready?(installed?'Server folders replaced. Check updater status below.':
      files.state==='failed'?files.detail:'The updater still uses the previous files.'):
      build.state==='requested'?'Waiting for the publisher to start.':
      build.state==='complete'?'Refresh to check the saved builds below.':
      legacy?'This earlier attempt did not record a detailed error. Retry with Lobby selected for Missions.':build.detail);
    if(build.state==='failed')add(box,'p','No files were installed. Any builds below are from earlier attempts.');
    timeline(log,steps,'build-'+build.id);
  }
  function draw({mods, status, installed = {}, serverBuilds = []}) {
    const {agent,jobs,run,steamcmd} = status;
    const running = ['requested','running'].includes(run?.state);
    const blocked = jobs.some(j=>['requested','comparing','queued','packing','uploading','verify'].includes(j.state) || (j.state==='draft' && !j.run_id));
    const files = status.files || {};
    const switching = files.state === 'applying' || (files.state === 'requested' && Date.now()-Date.parse(files.updated)<120000);
    const occupied = switching || running || status.dispatch || jobs.some(j=>['queued','packing','uploading'].includes(j.state));
    const channel = status.manual || {packages:[]};
    showBuild(status.lastBuild,channel,files);
    const previous = channel.active || '00000000-0000-0000-0000-000000000000';
    const deployed = channel.packages.find(p=>p.id===files.installed);
    if (initial) {mode(!!files.installed || !!channel.active || !!run?.manual);initial=false;}
    byId('channel').textContent = files.installed ? 'Server files · Local build '+(deployed?.build_number ?? '') :
      channel.active ? 'Legacy manual downloads enabled' : 'Workshop · Standard distribution';
    const table = byId('versions');
    table.replaceChildren();
    let updates=0,review=0,unknown=0,different=0;
    for (const mod of mods) {
      const job=jobs.find(j=>j.mod===mod.key);
      const label=labelFor(job);
      const version=installed[mod.key];
      const live=jobs.find(j=>j.mod===mod.key && j.version)?.version;
      const mismatch=version && live && version!==live;
      if (mismatch) different++;
      if (label==='Update available') updates++;
      else if(label==='Needs review') review++;
      else if(label!=='Up to date') unknown++;
      const row=add(table,'tr');
      const open=add(add(row,'th'),'button',mod.key,'mod-link');
      open.onclick=()=>{
        mode(false);
        const card=byId('release-'+mod.key);
        card.open=true;
        card.scrollIntoView({block:'start'});
      };
      add(row,'td',version||'Unavailable',mismatch?'warning':'');
      add(row,'td',live||'Unknown');
      add(row,'td',label,label==='Up to date'?'current':'warning');
      add(row,'td',job?.updated_at?new Date(job.updated_at).toLocaleString():'—');
    }
    byId('recommendation').textContent = !jobs.length ? 'Select Check for updates to compare GitHub with Workshop.' : (updates?updates+' with changes. ':'')+
      (review?'Select a mod marked Needs review. We could not verify which GitHub version was last published. ':'')+
      (unknown||updates||review?'':'All five matched Workshop at the last check. ')+
      (different?different+' server versions differ from Workshop.':'');
    const expired = files.state==='requested' && !switching;
    byId('fileStatus').className=expired||files.state==='failed'?'warning':'';
    byId('fileStatus').textContent = [expired?'The worker did not pick up the request. Check the worker and retry.':files.detail,files.offline?'Server stopped.':'Installation and restore require a stopped server with a recent status check.'].filter(Boolean).join(' ');
    const delivery=byId('delivery');
    delivery.replaceChildren();
    if(deployed && !switching){
      const expected='0.0.'+deployed.build_number;
      const missing=Object.keys(deployed.revisions).filter(k=>installed[k]!==expected || !serverBuilds.includes(k));
      add(delivery,'strong',missing.length?'Updater has not confirmed build '+deployed.build_number:
        'Updater ready for build '+deployed.build_number,missing.length?'warning':'current');
      add(delivery,'p',missing.length?'Waiting for '+missing.join(', ')+'. Allow 15 seconds for the catalog to refresh. If files are still missing, stop the server and choose Build and install to repair them from the saved originals.':
        'All selected mods are available. Players can run the regular Server mods updater.');
    }else if(!switching && channel.packages.length){
      add(delivery,'p','The updater still offers the installed versions. Choose Install on server to replace the selected folders and save the originals.');
    }
    const selection = byId('selection');
    const canBuild=!!files.offline && !channel.active && !occupied && !(agent && (!steamcmd || !status.fullTest));
    selection.canBuild=canBuild;
    const selectionKey=deployed?.id||'new';
    if (selection.datasetReady!==selectionKey) {
      selection.replaceChildren();
      chosen.clear();
      selection.datasetReady = selectionKey;
      for (const mod of mods) {
        const label = add(selection,'label');
        const check = add(label,'input');
        check.type = 'checkbox';
        check.checked = !deployed || !!deployed.revisions[mod.key];
        if(check.checked)chosen.add(mod.key);
        add(label,'span',' '+mod.key+' ('+mod.branch+')');
        check.onchange = () => {
          if (check.checked) chosen.add(mod.key); else chosen.delete(mod.key);
          byId('manual').disabled = !chosen.size || !selection.canBuild;
        };
      }
    }
    selection.disabled = !!(occupied || deployed);
    byId('manual').disabled = !canBuild || !chosen.size;
    if(deployed)byId('fileStatus').textContent+=' Restore Workshop files to change the selection.';
    byId('manual').textContent=run?.manual && running?'Build in progress…':switching?'Updating server files...':'Build and install';
    byId('manual').onclick = () => send({key:[...chosen].join(',')},'build-install');
    byId('disable').hidden = !channel.active;
    byId('disable').onclick = () => send({key:'all'},'disable',{revision:previous});
    const list = byId('packages');
    list.replaceChildren();
    const visible=channel.packages.filter(p=>p.id===files.installed || p===channel.packages[0]);
    const older=channel.packages.filter(p=>!visible.includes(p));
    let history;
    for (const p of [...visible,...older]) {
      if(!visible.includes(p) && !history){
        history=add(list,'details');
        add(history,'summary','Earlier builds');
      }
      const card = add(history||list,'article');
      const activeBuild = files.installed===p.id;
      add(card,'h3',(activeBuild?'Installed · ':'')+'Build '+p.build_number+' · '+new Date(p.built_at).toLocaleString());
      add(card,'p',Object.keys(p.revisions).join(', ')+' · '+(p.bytes/1048576).toFixed(1)+' MiB');
      const actions=add(card,'div','','actions');
      if (!files.installed || activeBuild) {
        const action=add(actions,'button',activeBuild?'Restore Workshop files':'Install on server','primary');
        action.disabled=!!(occupied || !files.offline || channel.active);
        action.onclick=()=>send({key:'all'},activeBuild?'restore':'install',{id:p.id});
      }
      const detail=add(card,'details');
      add(detail,'summary','Source commits and checksum');
      for (const mod of mods) {
        const sha=p.revisions[mod.key];
        if(sha)link(detail,mod.key+' '+sha.slice(0,8)+' ', 'https://github.com/'+mod.repository+'/commit/'+sha);
      }
      add(detail,'pre','SHA-256 '+p.sha256);
    }
    if (!channel.packages.length) add(list,'p','No server builds yet.');
    byId('scan').disabled = !!(occupied || blocked || (agent && (!steamcmd || !status.fullTest)));
    byId('rehearse').disabled = byId('scan').disabled;
    byId('rehearse').onclick = () => send({key:'all'},'rehearse');
    byId('sync').disabled = !!files.installed || byId('scan').disabled || agent === 'test';
    byId('scan').onclick = () => send({key:'all'},'scan');
    byId('sync').onclick = () => send({key:'all'},'sync');
    const timings = status.timings || {};
    const active = jobs.find(j=>['packing','uploading','queued'].includes(j.state));
    const progress = byId('progress');
    progress.replaceChildren();
    byId('run').textContent = run?.manual ? '' : running || run?.state==='failed' ? run.detail :
      run?.state==='complete' && run.test_packages && !run.publish && !run.manual && !active ? 'Last test completed. Nothing was published.' : '';
    byId('runDetail').textContent = run && (!active || running) ? [new Date(run.created_at).toLocaleString(),
      run.manual?'Server build':run.publish?'Publish':run.test_packages?'Test':'Scan',run.state,run.elapsed!=null && duration(run.elapsed),run.detail].filter(Boolean).join(' · ') : '';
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
    if (!run?.manual && (running || run?.state==='failed')) timeline(byId('timeline'),run?.activity,run?.id);
    byId('availability').textContent = files.installed ? 'Restore Workshop files before publishing normal updates.' : occupied ? 'Follow progress here. This page refreshes automatically.' :
      agent && (!steamcmd || !status.fullTest) ? 'An older or desktop-only publisher is connected. Disconnect it to use website startup.' :
      blocked ? 'Open Individual releases to resolve pending Workshop jobs. Server builds are separate.' :
      '';
    byId('agent').textContent = agent === 'publish' ? 'Publisher connected · approvals enabled' :
      agent === 'test' ? 'Test mode · uploads disabled' : status.dispatch ? 'Website job in progress' : 'Publisher starts on demand';
    byId('mods').replaceChildren(); byId('history').replaceChildren();
    for (const mod of mods) {
      const job = jobs.find(j => j.mod === mod.key);
      const card = add(byId('mods'),'details');
      card.id='release-'+mod.key;
      add(card,'summary','GC '+mod.key+' · '+labelFor(job));
      card.open=openLogs.has(mod.key);
      card.ontoggle=()=>{if(card.isConnected)card.open?openLogs.add(mod.key):openLogs.delete(mod.key);};
      const bar = add(card,'div',null,'bar');
      add(bar,'strong',job?.version?'Workshop v'+job.version:'Workshop version unknown');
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
        button('Publish update','publish',!!files.installed || occupied || agent==='test',true);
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
