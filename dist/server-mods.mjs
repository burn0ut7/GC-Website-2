import {addonsFolder, installMod, modSize, scanMods} from './server-mod-install.mjs';
import {selectedFolder} from './server-mod-folder.mjs';

const byId = id => document.getElementById(id);
const choose = byId('choose'), change = byId('change'), update = byId('update'), stop = byId('stop');
const search = byId('search'), filter = byId('filter'), summary = byId('summary'), notice = byId('notice');
const folderFiles = byId('folderFiles'), folderStatus = byId('folderStatus');
const canInstall = typeof window.showDirectoryPicker === 'function';
const canSelect = canInstall || 'webkitdirectory' in folderFiles;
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
      const tx = db.transaction('settings', handle ? 'readwrite' : 'readonly');
      const store = tx.objectStore('settings');
      const request = handle ? store.put(handle, 'addons') : store.get('addons');
      tx.oncomplete = () => resolve(request.result);
      tx.onabort = () => reject(tx.error);
    });
  } finally { db.close(); }
}

function disconnect() {
  root = null;
  rows = [];
  filter.value = 'all';
  folderStatus.classList.remove('connected');
  folderStatus.textContent = saved ? 'Allow access to your saved folder, or choose another one.' :
    'Choose your addons folder to check installed versions.';
  render();
}

function controls(working) {
  busy = working;
  choose.hidden = !canSelect;
  change.hidden = !saved;
  choose.disabled = change.disabled = working;
  choose.classList.toggle('secondary', Boolean(root));
  byId('chooseLabel').textContent = root ? 'Check again' : saved ? 'Allow folder access' : 'Choose folder';
  update.disabled = !canInstall || working || !root || !rows.some(pending);
  update.hidden = update.disabled;
  stop.hidden = !controller;
  filter.hidden = !root;
  summary.classList.remove('current');
  byId('browserHelp').hidden = canInstall || working || (rows.length > 0 && !rows.some(pending));
  if (working) summary.textContent = root ? 'Checking installed versions…' : 'Waiting for folder access…';
  else describe();
}

function applyFilter() {
  const q = search.value.trim().toLowerCase();
  let count = 0;
  for (const {tr, text, local} of cells.values()) {
    const current = local.dataset.state === 'current';
    tr.hidden = !text.includes(q) || (filter.value === 'needed' && current) || (filter.value === 'current' && !current);
    if (!tr.hidden) count++;
  }
  byId('empty').hidden = count > 0 || !mods.length;
}
search.oninput = filter.onchange = applyFilter;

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
    cells.set(mod.id, {tr, text:[mod.name, mod.folder, mod.id].join(' ').toLowerCase(), local});
  }
  byId('list').replaceChildren(list);
  byId('totals').textContent = mods.length ? mods.length + ' addons · ' + bytes(mods.reduce((n, m) => n + modSize(m), 0))
    : 'No addons available right now.';
  applyFilter();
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
  render();
}

function describe() {
  if (!mods.length) {
    summary.textContent = 'No server addons available to check.';
    return;
  }
  if (!canSelect) {
    summary.textContent = 'This browser can’t select a folder. The Windows updater can check it for you.';
    return;
  }
  if (!root) {
    summary.textContent = saved ? 'Allow folder access in step 2 to check for updates.' :
      'Choose your addons folder in step 2 to check for updates.';
    return;
  }
  if (!rows.length) {
    summary.textContent = 'Couldn’t check your addons. Select Check again in step 2.';
    return;
  }
  const needed = rows.filter(pending);
  const conflicts = rows.filter(row => row.status === 'conflict');
  const missing = needed.filter(row => row.status === 'missing').length;
  if (conflicts.length) message('Skipped ' + conflicts.map(row => row.mod.name).join(', ') +
    '. Check for duplicate folders or conflicting mod IDs, then choose Check again.');
  if (rows.every(row => row.status === 'current')) {
    summary.classList.add('current');
    summary.textContent = (rows.length === 1 ? 'Your server addon is' : 'All ' + rows.length + ' server addons are') +
      ' up to date. You can start Arma Reforger.';
  } else if (!needed.length) summary.textContent = 'Resolve the folder conflicts below, then check again.';
  else summary.textContent = missing + ' missing · ' + (needed.length - missing) + ' to update or repair · ' +
    bytes(needed.reduce((n, row) => n + modSize(row.mod), 0)) + ' to download.' +
    (canInstall ? ' Files install directly into your folder.' : '');
}

async function scan() {
  rows = [];
  summary.textContent = 'Checking installed versions…';
  rows = await scanMods(root, mods);
  for (const row of rows) showLocal(row);
  applyFilter();
}

async function connect(pick) {
  if (busy) return;
  controls(true);
  message();
  try {
    if (canInstall) {
      let dir = saved;
      if (pick || !dir) {
        const selected = await window.showDirectoryPicker({id:'reforger-addons', startIn:saved || 'documents', ...access});
        dir = await addonsFolder(selected);
      }
      if (await dir.requestPermission(access) !== 'granted') throw new DOMException('', 'NotAllowedError');
      saved = root = dir;
      remembered(root).catch(() => {});
    } else {
      const files = Array.from(folderFiles.files);
      folderFiles.value = '';
      root = selectedFolder(files);
    }
    folderStatus.textContent = (canInstall ? 'Connected to ' : 'Selected ') + root.name + ' · Versions are checked on your PC.';
    folderStatus.classList.add('connected');
    filter.value = 'all';
    rows = [];
    await catalog();
    await scan();
  } catch (error) {
    if (error.name !== 'AbortError') {
      if (!canInstall || error.name === 'NotAllowedError') disconnect();
      message(failure(error));
    }
  } finally { controls(false); }
}
choose.onclick = () => canInstall ? connect(false) : folderFiles.click();
folderFiles.onchange = () => connect(false);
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
      if (filter.value === 'needed') cells.get(row.mod.id).tr.hidden = true;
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
    if (error.name === 'NotAllowedError') disconnect();
    else await scan().catch(() => { rows = []; });
    message(reason + ' Keep the game closed until all updates finish.');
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
  try {
    if (!canInstall) {
      const browser = /Firefox\//.test(navigator.userAgent) ? 'Firefox' : 'This browser';
      byId('browserHelp').textContent = (canSelect ? browser + ' can check versions only. ' : '') +
        'To install directly, use the Windows updater below or open this page in desktop Chrome or Edge.';
      folderStatus.textContent = canSelect ? 'If the browser says “Upload”, confirm to scan locally. No files are uploaded.' :
        'Use desktop Chrome or Edge to check and install mods automatically.';
    }
    await catalog();
    if (canInstall) {
      saved = await remembered().catch(() => null);
      if (saved && await saved.queryPermission(access) === 'granted') {
        root = saved;
        folderStatus.textContent = 'Connected to ' + root.name + ' · Versions are checked on your PC.';
        folderStatus.classList.add('connected');
        await scan();
      } else if (saved) folderStatus.textContent = 'Allow access to your saved folder, or choose another one.';
    }
  } catch (error) {
    if (error.name === 'NotAllowedError') disconnect();
    if (!mods.length) byId('totals').textContent = 'Could not load addons.';
    message(failure(error));
  } finally { controls(false); }
}
start();
