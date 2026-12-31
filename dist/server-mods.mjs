import {addonsFolder, installMod, modSize, scanMods} from './server-mod-install.mjs';
import {reportRows} from './server-mod-report.mjs';

const byId = id => document.getElementById(id);
// Leave the updater as a normal link even if the browser blocks the extra tab.
byId('updaterSources').addEventListener('click', event => {
  window.open(event.currentTarget.dataset.launcher, '_blank', 'noopener');
});
const choose = byId('choose'), change = byId('change'), update = byId('update'), stop = byId('stop');
const search = byId('search'), summary = byId('summary'), notice = byId('notice');
const folderStatus = byId('folderStatus');
const canInstall = typeof window.showDirectoryPicker === 'function';
const access = {mode:'readwrite'};
const pending = row => ['missing', 'update', 'repair'].includes(row.status);
const labels = {current:'Up to date', update:'Update', repair:'Repair', missing:'Missing', conflict:'Check folder'};
let mods = [], rows = [], root, saved, controller, busy = false;
const cells = new Map();

function bytes(n) {
  const unit = Math.max(0, Math.min(3, Math.floor(Math.log2(n) / 10)));
  return (n / 1024 ** unit).toLocaleString(undefined, {maximumFractionDigits:1}) + ' ' + ['B','KiB','MiB','GiB'][unit];
}

function message(text = '') {
  notice.textContent = text;
  notice.hidden = !text;
}

function failure(error) {
  const reason = {
    NotAllowedError:'Allow read and write access to your addons folder, then try again.',
    NotFoundError:'Folder or file not found. Choose the addons folder again.',
    NoModificationAllowedError:'Close Arma Reforger and check that the folder is writable.',
    QuotaExceededError:'Free up disk space, then try again.',
    TypeMismatchError:'A file or folder has an unexpected name. Check the addons folder.'
  };
  return reason[error.name] || error.message || 'Check your connection and try again.';
}

// FileSystemDirectoryHandle is structured-cloneable. A browser can remember the
// handle but still require a user gesture to grant access again on a later visit.
async function remembered(handle) {
  const db = await new Promise((resolve, reject) => {
    const request = indexedDB.open('gc-server-mods', 1);
    request.onupgradeneeded = () => request.result.createObjectStore('settings');
    request.onsuccess = () => resolve(request.result);
    request.onerror = () => reject(request.error);
  });
  try {
    return await new Promise((resolve, reject) => {
      const tx = db.transaction('settings', handle === undefined ? 'readonly' : 'readwrite');
      const store = tx.objectStore('settings');
      const request = handle === null ? store.delete('addons') : handle ? store.put(handle, 'addons') : store.get('addons');
      tx.oncomplete = () => resolve(request.result);
      tx.onabort = () => reject(tx.error);
    });
  } finally { db.close(); }
}

function disconnect() {
  root = null;
  rows = [];
  folderStatus.classList.remove('connected');
  folderStatus.textContent = saved ? 'Allow access to your saved folder, or choose another one.' :
    'Choose your addons folder to check installed versions.';
  render();
}

function controls(working) {
  busy = working;
  choose.hidden = !canInstall;
  change.hidden = !saved;
  choose.disabled = change.disabled = working;
  choose.classList.toggle('secondary', Boolean(root));
  byId('chooseLabel').textContent = root ? 'Check again' : saved ? 'Allow folder access' : 'Choose folder';
  update.disabled = !canInstall || working || !root || !rows.some(pending);
  update.hidden = update.disabled;
  stop.hidden = !controller;
  summary.classList.remove('current');
  if (working) summary.textContent = root ? 'Checking installed versions…' : 'Waiting for folder access…';
  else describe();
}

function applySearch() {
  const q = search.value.trim().toLowerCase();
  let count = 0, size = 0;
  for (const {tr, text, mod} of cells.values()) {
    tr.hidden = !text.includes(q);
    if (!tr.hidden) { count++; size += modSize(mod); }
  }
  byId('modTable').hidden = !count;
  byId('empty').hidden = count > 0 || !mods.length;
  byId('totals').textContent = !mods.length ? 'No server mods available.' :
    (q ? count + ' of ' : '') + mods.length + ' mods · ' + bytes(size);
}
search.oninput = applySearch;

function showLocal(row) {
  const {local} = cells.get(row.mod.id);
  local.dataset.state = row.status;
  local.textContent = [row.version, labels[row.status]].filter(Boolean).join(' · ');
}

function render() {
  const list = document.createDocumentFragment();
  cells.clear();
  for (const mod of mods) {
    const tr = document.createElement('tr');
    const name = tr.insertCell();
    const title = document.createElement('strong');
    title.textContent = mod.name;
    const id = document.createElement('small');
    id.textContent = mod.id;
    name.append(title, id);
    tr.insertCell().textContent = mod.version;
    const local = tr.insertCell();
    local.className = 'local';
    local.textContent = 'Not checked';
    tr.insertCell().textContent = bytes(modSize(mod));
    const link = document.createElement('a');
    link.href = '/server-mods/0/' + mod.key;
    link.download = mod.folder + '.zip';
    link.textContent = 'Download ZIP';
    link.setAttribute('aria-label', 'Download ZIP for ' + mod.name);
    tr.insertCell().append(link);
    list.append(tr);
    cells.set(mod.id, {tr, mod, text:[mod.name, mod.folder, mod.id].join(' ').toLowerCase(), local});
  }
  byId('list').replaceChildren(list);
  applySearch();
}

async function catalog() {
  const load = () => fetch('/server-mods/catalog', {cache:'no-store'});
  let response = await load();
  if (response.status === 429) {
    const seconds = Math.max(1, Math.min(30, Number(response.headers.get('Retry-After')) || 5));
    summary.textContent = 'Server busy. Checking again in ' + seconds + 's…';
    await new Promise(resolve => setTimeout(resolve, seconds * 1000));
    response = await load();
  }
  if (!response.ok) throw Error('The server addon list is unavailable. Reload this page to retry.');
  mods = (await response.json()).mods;
  const builds = mods.filter(mod=>mod.serverBuild);
  byId('serverFiles').hidden = !builds.length;
  byId('localProjects').textContent = 'Server builds · '+builds.map(m=>m.name+' '+m.version).join(', ');
  render();
}

function describe() {
  if (!rows.length) {
    summary.textContent = root ? 'Couldn’t check your addons. Choose Check again in the browser installer.' : '';
    return;
  }
  const needed = rows.filter(pending);
  const conflicts = rows.filter(row => row.status === 'conflict');
  const missing = needed.filter(row => row.status === 'missing').length;
  if (conflicts.length) message('Check for duplicate folders or conflicting IDs for ' +
    conflicts.map(row => row.mod.name).join(', ') + '. Resolve these before installing.');
  const prefix = root ? '' : 'Windows updater report · ';
  if (rows.every(row => row.status === 'current')) {
    summary.classList.add('current');
    summary.textContent = prefix + (rows.length === 1 ? 'Your server addon is' : 'All ' + rows.length + ' server addons are') +
      ' up to date.';
  } else if (!needed.length) summary.textContent = prefix + 'Resolve the folder conflicts before checking again.';
  else summary.textContent = prefix + missing + ' missing · ' + (needed.length - missing) + ' to update or repair · ' +
    bytes(needed.reduce((n, row) => n + modSize(row.mod), 0)) + (root ? ' to download with Update all.' : ' to download.');
}

async function scan() {
  rows = [];
  summary.textContent = 'Checking installed versions…';
  rows = await scanMods(root, mods);
  for (const row of rows) showLocal(row);
}

function folderError(error) {
  if (error.name === 'WrongFolderError') {
    saved = null;
    remembered(null).catch(() => {});
  }
  if (error.name === 'NotAllowedError' || error.name === 'WrongFolderError') disconnect();
  message(failure(error));
}

async function connect(pick) {
  if (busy || !canInstall) return;
  controls(true);
  message();
  try {
    let dir = saved;
    if (pick || !dir) {
      const selected = await window.showDirectoryPicker({id:'reforger-addons', startIn:saved || 'documents', ...access});
      dir = await addonsFolder(selected);
    }
    if (await dir.requestPermission(access) !== 'granted') throw new DOMException('', 'NotAllowedError');
    root = dir;
    rows = [];
    await catalog();
    await scan();
    saved = root;
    remembered(root).catch(() => {});
    folderStatus.textContent = 'Connected to ' + root.name + ' · Versions are checked on your PC.';
    folderStatus.classList.add('connected');
  } catch (error) {
    if (error.name !== 'AbortError') folderError(error);
  } finally { controls(false); }
}
choose.onclick = () => connect(false);
change.onclick = () => connect(true);

function meter(total) {
  const start = performance.now();
  let last = start, previous = 0, received = 0, rate = 0;
  const progress = byId('progress');
  progress.max = total;
  progress.value = 0;
  byId('speed').textContent = 'Connecting…';
  const timer = setInterval(() => {
    const now = performance.now();
    const sample = (received - previous) * 1000 / (now - last);
    rate = rate ? rate * .7 + sample * .3 : sample;
    last = now;
    previous = received;
    progress.value = received;
    const seconds = Math.ceil((total - received) / rate);
    const eta = seconds >= 3600 ? Math.ceil(seconds / 3600) + ' hr' : seconds >= 60 ? Math.ceil(seconds / 60) + ' min' : seconds + 's';
    byId('speed').textContent = Math.floor(100 * received / total) + '% · ' + bytes(received) + ' of ' + bytes(total) +
      (rate > 0 && received < total ? ' · ' + bytes(rate) + '/s · about ' + eta + ' left' : '');
  }, 500);
  return {onBytes:delta => { received += delta; }, finish:() => clearInterval(timer)};
}

async function run(signal) {
  if (await root.requestPermission(access) !== 'granted') throw new DOMException('', 'NotAllowedError');
  // Refresh the plan under the tab lock to avoid writing a mod another tab just installed.
  await scan();
  const plan = rows.filter(pending);
  if (!plan.length) return;
  const {onBytes, finish} = meter(plan.reduce((n, row) => n + modSize(row.mod), 0));
  byId('transfer').hidden = false;
  summary.textContent = 'Keep this tab open and the game closed.';
  try {
    for (const [i, row] of plan.entries()) {
      signal.throwIfAborted();
      const active = byId('active');
      const title = (i + 1) + ' of ' + plan.length + ' · ' + row.mod.name;
      active.textContent = title;
      await installMod(root, row, {signal, onBytes, onWait:text => { active.textContent = text || title; }});
      row.status = 'current';
      row.version = row.mod.version;
      showLocal(row);
    }
  } finally {
    finish();
    byId('transfer').hidden = true;
  }
  await catalog();
  await scan();
}

update.onclick = async () => {
  if (!canInstall || busy || !root || !rows.some(pending)) return;
  controller = new AbortController();
  controls(true);
  message();
  try {
    const {signal} = controller;
    if (navigator.locks) {
      await navigator.locks.request('gc-update-addons', {ifAvailable:true}, lock => {
        if (!lock) throw Error('An update is already running in another tab.');
        return run(signal);
      });
    } else await run(signal);
  } catch (error) {
    const reason = controller.signal.aborted ? 'Update stopped.' : failure(error);
    if (error.name === 'NotAllowedError' || error.name === 'WrongFolderError') folderError(error);
    else {
      await scan().catch(() => { rows = []; });
      message(reason + ' Keep the game closed until all updates finish.');
    }
  } finally {
    controller = null;
    controls(false);
  }
};
stop.onclick = () => controller?.abort();
window.addEventListener('beforeunload', event => {
  if (controller) { event.preventDefault(); event.returnValue = true; }
});

async function start() {
  controls(true);
  summary.textContent = 'Loading server addons…';
  const hash = location.hash.startsWith('#mods=') ? location.hash : '';
  if (hash) history.replaceState(null, '', location.pathname + location.search);
  byId('browserInstall').hidden = !canInstall;
  if (!canInstall) {
    const browser = /Firefox\//.test(navigator.userAgent) ? 'Firefox' : 'This browser';
    byId('browserHelp').hidden = false;
    byId('browserHelp').textContent = browser + ' can show your results and download ZIPs. It can’t install mods directly. Use the Windows updater above.';
  }
  try {
    await catalog();
    if (hash) {
      // A snapshot is only for viewing manual downloads. Never authorize an install from a URL.
      rows = await reportRows(hash, mods) ?? [];
      if (rows.length) {
        for (const row of rows) showLocal(row);
      } else message('This report doesn’t match the current server list. Run the updater again and press M.');
      byId('downloads').scrollIntoView?.({block:'start'});
    } else if (canInstall) {
      saved = await remembered().catch(() => null);
      if (saved && await saved.queryPermission(access) === 'granted') {
        root = saved;
        folderStatus.textContent = 'Connected to ' + root.name + ' · Versions are checked on your PC.';
        folderStatus.classList.add('connected');
        await scan();
      } else if (saved) folderStatus.textContent = 'Allow access to your saved folder, or choose another one.';
    }
  } catch (error) {
    if (!mods.length) byId('totals').textContent = 'Could not load addons.';
    folderError(error);
  } finally { controls(false); }
}
start();

async function showManualBuild() {
  const response = await fetch('/server-mods/manual', {cache:'no-store'});
  if (response.status !== 200) return;
  const build = await response.json();
  if (!/^[a-f0-9-]{36}$/i.test(build.id)) return;
  const names = ['Core','Lobby','Units','Missions','Workshop'];
  const ids = ['623555110E2B2CA1','6A115D5DFF7ED870','6156F2F771D5D73E','62D55563549DA97C','6B8E05204D634FA9'];
  byId('manualId').textContent = build.id.slice(0,8)+' · '+names.filter((_,i)=>build.addons.includes(ids[i])).join(', ');
  byId('manualZip').href = '/server-mods/manual/' + build.id;
  byId('manualHash').textContent = 'SHA-256 ' + build.sha256;
  byId('manualPack').hidden = false;
}
showManualBuild().catch(() => { /* Workshop downloads remain independent. */ });
