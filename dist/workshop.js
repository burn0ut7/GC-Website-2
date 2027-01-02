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
  async function send(mod, action, job, notes, selection) {
    if (busy) return;
    if (action === 'stop' && !confirm('Stop further attempts for '+mod.key+'? An upload already sent may still finish.')) return;
    if (action === 'resume' && !confirm('Resume GC '+mod.key+' v'+job.target_version+' from '+job.revision.slice(0,12)+'? The publisher will check Workshop first and keep retrying this approved release.')) return;
    if (action === 'selected') {
      if (selection.some(d=>!d.notes?.trim())) {byId('notice').textContent='Add change notes for each selected draft.'; return;}
      const list=selection.map(d=>d.mod+' '+d.revision.slice(0,12)+(d.estimated?' (unconfirmed baseline)':'')).join('\n');
      if (!confirm('Publish these exact drafts to Workshop one at a time?\n\n'+list+'\n\nI reviewed these changes, including any unconfirmed baselines. Timed-out uploads will retry until stopped.')) return;
    }
    if (action === 'baseline' && !confirm('I verified GC ' + mod.key + ' ' + job.revision.slice(0,12) + ' matches Workshop v' + job.version + '. Save this starting point without uploading?')) return;
    if (action === 'sync' && !confirm('Update the game and Tools, fetch Lobby main and the other four dev branches and publish changed mods with generated notes? New commits since your last scan are included. Unconfirmed mods will be skipped. Timed-out uploads will retry until stopped.')) return;
    if (['scan','rehearse','sync'].includes(action) && edits.size && !confirm('A new scan replaces batch drafts, including your unsaved edits. Continue?')) return;
    if (action === 'publish' && job.baseline === job.revision && !confirm('No commits since the last Workshop update. This may replace newer content with an older build. Continue?')) return;
    if (action === 'publish' && !confirm('Publish GC ' + mod.key + ' from ' + job.revision.slice(0,12) + ' to the live Workshop? Timeouts will retry until stopped.')) return;
    if (action === 'abandon' && !confirm('I checked Workshop and confirmed that this upload did not publish. Close the release?')) return;
    busy = true;
    const feedback = byId('notice');
    feedback.textContent='Sending request…';
    try {
      const csrf = await fetch('/api/auth/csrf',{cache:'no-store'});
      const {token} = await csrf.json();
      const response = await fetch(endpoint,{method:'POST', headers:{'X-CSRF-TOKEN':token,'Content-Type':'application/json'},
        body:JSON.stringify({mod:mod.key, action, id:job?.id ?? '00000000-0000-0000-0000-000000000000', revision:job?.revision, notes,
          selection,website:true,steamUser:['scan','sync','rehearse','test','publish','selected','resume'].includes(action)
            ? byId('steam-user').value?.trim() || undefined : undefined})});
      if (!response.ok) throw Error(response.status === 409 ? 'Release or publisher changed. Refresh before retrying.' : 'Request failed (' + response.status + ').');
      edits.delete(job?.id);
      if (selection) {chosen.clear();for (const d of selection) edits.delete(d.id);}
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
  function labelFor(job) {
    if (!job) return 'Not checked';
    if (job.state==='verify' && job.stop_requested) return 'Retries stopped';
    if (job.state==='queued' && job.retry_at) return 'Restart scheduled';
    if (job.state === 'draft') return job.stale ? 'Older draft' : job.estimated ? 'Needs review' : 'Update available';
    if (['packing','uploading'].includes(job.state)) {
      if (job.upload_phase==='queued') return 'In queue';
      if (job.upload_phase==='checking') return 'Checking Workshop';
      if (job.upload_phase==='sending') return 'Uploading';
    }
    return ({current:'Up to date',published:'Up to date',requested:'Waiting',comparing:'Checking…',
      queued:'Queued',packing:'Building',uploading:'Uploading',verify:'Verify upload',
      failed:'Failed',cancelled:'Check again'})[job.state] || 'Unknown';
  }
  function draw({mods, status, installed = {}}) {
    const {agent,jobs,run,steamcmd} = status;
    const running=['requested','running'].includes(run?.state);
    const active=jobs.filter(j=>['queued','packing','uploading'].includes(j.state));
    const occupied=!!(running || status.dispatch || active.length || jobs.some(j=>['requested','comparing'].includes(j.state)));
    const locked=!!(occupied || (agent && (!steamcmd || !status.fullTest)));
    const timings=status.timings || {};
    const current=mods.map(m=>jobs.find(j=>j.mod===m.key));
    const drafts=current.filter(j=>j?.state==='draft');
    const estimated=drafts.filter(j=>j.estimated);
    const held=current.filter(j=>j?.state==='verify' || (j?.state==='draft' && !j.run_id));
    const ready=drafts.filter(j=>!j.estimated && j.run_id);
    const table=byId('versions');
    table.replaceChildren();
    for(const id of chosen)if(!drafts.some(j=>j.id===id))chosen.delete(id);
    const boxes=[];
    const allDrafts=byId('all-drafts');
    allDrafts.hidden=occupied || drafts.length<2;
    allDrafts.onchange=()=>{
      for (const [id,box] of boxes) {
        box.checked=allDrafts.checked;
        if (box.checked) chosen.add(id); else chosen.delete(id);
      }
      selection();
    };
    function selection() {
      const selected=drafts.filter(j=>chosen.has(j.id));
      allDrafts.checked=selected.length>0 && selected.length===drafts.length;
      allDrafts.indeterminate=selected.length>0 && selected.length<drafts.length;
      const button=byId('selected');
      button.hidden=!selected.length;
      button.disabled=occupied || agent==='test';
      button.textContent='Publish selected ('+selected.length+')';
      button.onclick=()=>send({key:'all'},'selected',null,null,selected.map(j=>({
        id:j.id,mod:j.mod,revision:j.revision,notes:edits.get(j.id)??j.notes,estimated:j.estimated
      })));
      byId('sync').hidden=selected.length>0;
    }
    for(const mod of mods){
      const job=jobs.find(j=>j.mod===mod.key);
      const version=installed[mod.key];
      const live=jobs.find(j=>j.mod===mod.key && j.version)?.version;
      const row=add(table,'tr');
      const name=add(row,'td');
      if(job?.state==='draft' && !occupied) {
        const check=add(name,'input');
        boxes.push([job.id,check]);
        check.type='checkbox';
        check.setAttribute('aria-label','Select '+mod.key+' for publishing');
        check.checked=chosen.has(job.id);
        check.onchange=()=>{if(check.checked)chosen.add(job.id);else chosen.delete(job.id);selection();};
      }
      const link=add(name,'button',mod.key,'mod-link');
      link.onclick=()=>{
        const card=byId('release-'+mod.key);
        card.open=true;
        card.scrollIntoView({block:'start'});
      };
      add(row,'td',version||'Unavailable',!version || (live && version!==live)?'warning':'');
      add(row,'td',live||'Unknown');
      const state=job?.state;
      const action=add(row,'td',null,'status-cell');
      const retry=job?.retry_at && ['queued','packing','uploading'].includes(state);
      const confirming=['packing','uploading'].includes(state) && job.recovery_mode==='confirm' &&
        (job.upload_phase==='waiting' || job.upload_evidence?.includes('Files sent.'));
      const label=job?.stop_requested && ['packing','uploading'].includes(state)?'Stopping retries':
        confirming?'Waiting for Workshop':retry && state!=='queued'?'Waiting to check':labelFor(job);
      const success=['current','published'].includes(state);
      const warn=['failed','verify'].includes(state) || (job?.estimated || job?.stale) && state==='draft' || retry;
      add(action,'strong',label,success?'current':warn?'warning':'');
      if(state==='draft' && job.stale)add(action,'small','Check for updates before publishing.');
      else if(state==='draft' && job.detail?.includes('refreshed draft'))add(action,'small',job.detail);
      if(['packing','uploading','verify','failed','queued','comparing'].includes(state)){
        add(action,'small',job.detail);
        if((['failed','verify'].includes(state) || job.upload_phase==='sending') && job.upload_evidence)add(action,'small',job.upload_evidence);
        if(retry && !job.stop_requested)add(action,'small',(state==='queued'?'Restart at ':'Next check at ')+new Date(job.retry_at).toLocaleTimeString());
        if(job.attempt_deadline && !job.stop_requested && ['packing','uploading'].includes(state))
          add(action,'small','If unconfirmed by '+new Date(job.attempt_deadline).toLocaleTimeString()+', restart from the approved files.');
        if(job.processing_until && !job.stop_requested && new Date(job.processing_until)>new Date())
          add(action,'small','Workshop is processing. No resend before '+new Date(job.processing_until).toLocaleTimeString());
      }
      const status=add(row,'td',null,'attempt');
      if(['queued','packing','uploading'].includes(state) && !job.dry_run){
        if(job.upload_attempt)add(status,'span','#'+job.upload_attempt+' · '+duration(job.elapsed||0));
        if(!job.stop_requested){
          const stop=add(status,'button','Stop retries');
          stop.onclick=()=>send(mod,'stop',job);
        }
      }else if(state==='verify'){
        if(job.stop_requested && job.upload_attempt && job.target_version && job.revision && job.recovery_mode!=='blocked' && !job.dry_run){
          const resume=add(status,'button','Resume retries');
          resume.disabled=locked || job.detail==='Checking Workshop…';
          resume.onclick=()=>send(mod,'resume',job);
        }
        const verify=add(status,'button','Recheck');
        verify.disabled=job.detail==='Checking Workshop…';
        verify.onclick=()=>send(mod,'recheck',job);
      }else if(job?.updated_at)add(status,'small',new Date(job.updated_at).toLocaleString());
    }
    selection();
    const allLive=current.every(j=>['current','published'].includes(j?.state));
    const oldDrafts=drafts.some(j=>j.stale) || current.some(j=>j?.state==='failed' && j.detail?.includes('GitHub changed'));
    byId('recommendation').textContent=occupied?'':oldDrafts?
      'Check for updates to refresh old drafts. Then review the new GitHub commits and select the mods to publish.':[
      !jobs.length?'Check for updates to compare all five GitHub branches with Workshop.':'',
      allLive?'All five matched Workshop at the last check.':'',
      ready.length?ready.length+' ready for automatic publishing.':'',
      estimated.length?'Needs review means the last published commit is unknown. Review the notes before selecting these drafts.':'',
      drafts.length>1?'Use the checkbox beside Mod to select all '+drafts.length+' drafts, or choose them individually.':
        drafts.length?'Select the draft to publish it.':'',
      held.length?'Individual drafts and uploads awaiting verification are skipped by automatic publishing.':''
    ].filter(Boolean).join(' ');
    byId('scan').disabled=locked || held.length===mods.length;
    byId('sync').disabled=byId('scan').disabled || agent==='test';
    byId('rehearse').disabled=locked || held.length>0;
    for(const action of ['scan','sync','rehearse'])byId(action).onclick=()=>send({key:'all'},action);
    const progress=byId('progress');
    progress.replaceChildren();
    byId('run').textContent=running?run.detail:run && !active.length?'Last run · '+run.detail:'';
    byId('run').className=run?.state==='failed'?'warning':'';
    byId('runDetail').textContent=run?[new Date(run.created_at).toLocaleString(),run.state,duration(run.elapsed)].join(' · '):'';
    if(active.length){
      const sending=active.filter(j=>j.upload_phase==='sending' || (!j.upload_phase && j.state==='uploading' && !j.retry_at)).length;
      const queued=active.filter(j=>j.upload_phase==='queued').length;
      const waiting=active.filter(j=>j.retry_at && !j.stop_requested).length;
      add(progress,'strong',[sending && sending+' uploading',queued && queued+' in queue',waiting && waiting+' waiting',active.length+' active'].filter(Boolean).join(' · '));
    }
    byId('timeline').replaceChildren();
    timeline(byId('timeline'),run?.activity,run?.id);
    byId('availability').textContent=occupied?'Progress refreshes automatically. You can leave this page.':
      locked?'Disconnect the older desktop publisher before starting a batch.':'';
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
      if(job?.upload_evidence && job.state!=='published')add(card,'p',(job.upload_phase==='sending'?'This attempt · ':'Last attempt · ')+job.upload_evidence);
      if(/^[a-f0-9]{32}$/.test(job?.build_directory||'')){
        const project=add(card,'div');
        add(project,'small','Workbench project on the server · Build snapshot');
        add(project,'p','%LOCALAPPDATA%\\GC Workshop\\'+mod.key+'\\'+job.build_directory+'\\addon\\addon.gproj','project-path');
      }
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
      if (occupied) { if (field) field.readOnly = true; continue; }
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
      add(d,'p',job.detail);
      if(job.upload_evidence && job.state!=='published')add(d,'small',job.upload_evidence);
      add(d,'pre',job.notes);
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
