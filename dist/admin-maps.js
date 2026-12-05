(() => {

  const form = document.getElementById('mapUpload'), status = document.getElementById('mapStatus'), progress = document.getElementById('mapProgress');
  const packages = document.getElementById('mapPackage'), results = document.getElementById('mapUploadResults');
  const uploadButton = form.querySelector('button');
  const uploadLimit = 256 * 1024 * 1024;

  async function missingMaps() {

    const message = document.getElementById('missingMapStatus'), list = document.getElementById('missingMapList');

    list.replaceChildren(); message.textContent = 'Checking recorded worlds…';

    try {

      const response = await fetch('/api/admin/maps/missing');

      if (!response.ok) throw new Error('Could not check missing maps. Refresh to retry.');

      const missing = await response.json();

      message.textContent = missing.length ? `${missing.length} recorded world${missing.length === 1 ? " needs" : "s need"} attention.` : 'All recorded worlds have detailed maps.';

      const body=missing.length && GCTables.collection(list,['World','Replays','Status',''],'missing maps');
      for (const item of missing) {

        const row=body.insertRow();
        row.insertCell().textContent=item.world || 'World not recorded';
        row.insertCell().textContent=item.recordingCount;
        row.insertCell().textContent=item.status==='raster'?'Basic texture only':'No map background';
        const action=row.insertCell();
        if (item.world) {

          const upload = document.createElement('button'); upload.type = 'button'; upload.className = 'btn'; upload.textContent = 'Add map package';

          upload.onclick = () => { const target = document.getElementById('requestedMap'); target.hidden = false; target.dataset.world = item.world; target.textContent = `Map needed: ${item.world}`; form.scrollIntoView({block:'center'}); document.getElementById('mapPackage').focus(); };

          action.append(upload);

        }



      }

    } catch (error) { message.textContent = error.message; }

  }

  document.getElementById('refreshMissingMaps').onclick = missingMaps;

  const requested = new URLSearchParams(location.search).get('world');

  if (requested) { const target = document.getElementById('requestedMap'); target.hidden = false; target.dataset.world = requested; target.textContent = `Map needed: ${requested}`; }

  void missingMaps();

  async function list() {

    const response = await fetch('/api/admin/maps');

    if (!response.ok) throw new Error('Map administration is unavailable. Sign in with Admin or Developer access.');

    const maps = await response.json(), target = document.getElementById('mapList');

    target.replaceChildren();

    const body=maps.length && GCTables.collection(target,['Map','Quality','Imported',''],'installed maps');
    for (const item of maps) {
      const row=body.insertRow();
      row.insertCell().textContent=item.map.name;
      row.insertCell().textContent=item.map.quality==='raster'||!item.map.details?'Basic texture':'Detailed';
      const imported=row.insertCell();
      imported.textContent=new Date(item.installedAt).toLocaleString();imported.dataset.sort=Date.parse(item.installedAt);
      const action=row.insertCell();
      const controls=document.createElement('div');
      controls.className='map-package-actions';
      action.append(controls);
      if(item.canExport){
        const link=document.createElement('a');link.href='/api/admin/maps/'+encodeURIComponent(item.id)+'/export';
        link.textContent='Download package';controls.append(link);
      }
      const remove=document.createElement('button');
      remove.type='button';
      remove.className='btn';
      remove.textContent='Delete package';
      remove.setAttribute('aria-label', `Delete package for ${item.map.name}`);
      remove.onclick=()=>deletePackage(item,remove);
      controls.append(remove);
    }
    if (!maps.length) target.textContent = 'No uploaded packages yet. Bundled maps are still available.';

  }

  async function deletePackage(item, button) {
    if (uploadButton.disabled || !window.confirm(`Delete ${item.map.name} and all of its uploaded revisions from the website? Reloading playback may show a fallback until you upload a replacement.`)) return;
    button.disabled = packages.disabled = uploadButton.disabled = true;
    status.textContent = `Deleting ${item.map.name}�`;
    try {
      const tokenResponse = await fetch('/api/auth/csrf');
      if (!tokenResponse.ok) throw new Error('Please sign in again.');
      const {token} = await tokenResponse.json();
      const response = await fetch(`/api/admin/maps/${encodeURIComponent(item.id)}/${encodeURIComponent(item.revision)}`, {
        method: 'DELETE', headers: {'X-CSRF-TOKEN': token}
      });
      if (!response.ok) {
        const detail = await response.json().catch(() => null);
        if (response.status === 404 || response.status === 409) await list();
        throw new Error(detail?.error || detail?.detail || (response.status === 404
          ? 'This package has already been removed.' : `Could not delete the package (${response.status}).`));
      }
      const cleanupPending = response.status === 200 && (await response.json()).cleanupPending;
      status.textContent = `Deleted ${item.map.name}. You can upload the replacement now.`;
      if (cleanupPending) status.textContent += ' Storage cleanup is pending.';
      await Promise.all([list(), missingMaps()]).catch(() => {
        status.textContent += ' Refresh this page to see the updated list.';
      });
      packages.disabled = false;
      packages.focus();
    } catch (error) {
      status.textContent = error.message;
    } finally {
      button.disabled = packages.disabled = uploadButton.disabled = false;
    }
  }

  function upload(file, token, position) {
    return new Promise((resolve, reject) => {
      const xhr = new XMLHttpRequest();
      xhr.open('POST', '/api/admin/maps');
      xhr.setRequestHeader('X-CSRF-TOKEN', token);
      xhr.setRequestHeader('Content-Type', 'application/zip');
      xhr.upload.onprogress = e => { if (e.lengthComputable) progress.value = e.loaded / e.total * 100; };
      xhr.upload.onload = () => {
        status.textContent = `Checking and installing ${position}`;
        progress.removeAttribute('value');
      };
      xhr.onerror = xhr.onabort = () => reject(new Error('The connection ended before installation was confirmed.'));
      xhr.onload = () => {
        if (xhr.status >= 200 && xhr.status < 300) {
          resolve();
          return;
        }
        let message = `Upload failed (${xhr.status}).`;
        try { message = JSON.parse(xhr.responseText).error || message; } catch {}
        const authorizationFailed = xhr.status === 401 || xhr.status === 403;
        const error = new Error(authorizationFailed ? 'Sign in again with Admin or Developer access.' : message);
        error.stopBatch = authorizationFailed;
        reject(error);
      };
      xhr.send(file);
    });
  }

  function showFailure(file, message) {
    const item = document.createElement('li');
    item.textContent = `${file.name} — ${message}`;
    results.append(item);
    results.hidden = false;
  }

  form.addEventListener('submit', async event => {
    event.preventDefault();
    if (uploadButton.disabled) return;
    const files = Array.from(packages.files);
    if (!files.length) return;

    packages.disabled = uploadButton.disabled = true;
    results.replaceChildren();
    results.hidden = true;
    status.textContent = 'Preparing uploads…';
    try {
      const response = await fetch('/api/auth/csrf');
      if (!response.ok) throw new Error('Please sign in again.');
      const {token} = await response.json();
      let installed = 0, failed = 0, skipped = 0;
      for (const [index, file] of files.entries()) {
        const position = `${index + 1} of ${files.length}, ${file.name}`;
        try {
          if (!file.size || file.size > uploadLimit || !file.name.toLowerCase().endsWith('.zip'))
            throw new Error('Choose a nonempty map ZIP up to 256 MB.');
          status.textContent = `Uploading ${position}`;
          progress.hidden = false;
          progress.value = 0;
          await upload(file, token, position);
          installed++;
        } catch (error) {
          failed++;
          showFailure(file, error.message);
          if (error.stopBatch) {
            skipped = files.length - index - 1;
            break;
          }
        } finally {
          progress.hidden = true;
        }
      }

      const summary = [`${installed} of ${files.length} ${files.length === 1 ? 'map installed' : 'maps installed'}.`];
      if (failed) summary.push(`${failed} ${failed === 1 ? 'file needs' : 'files need'} attention.`);
      if (skipped) summary.push(`${skipped} ${skipped === 1 ? 'file was' : 'files were'} skipped.`);
      if (installed) summary.push('Reload playback to use the installed maps.');
      status.textContent = summary.join(' ');
      if (!failed) form.reset();
      if (installed) {
        await Promise.all([list(), missingMaps()]).catch(() => {
          status.textContent += ' Refresh this page to see the updated list.';
        });
      }
    } catch (error) {
      status.textContent = error.message;
    } finally {
      packages.disabled = uploadButton.disabled = false;
    }
  });

  list().catch(error => { status.textContent = error.message; });

})();

