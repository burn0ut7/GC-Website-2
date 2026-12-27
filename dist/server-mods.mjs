import {addonsFolder, installMod, modSize, scanMods} from './server-mod-install.mjs';

const byId = id => document.getElementById(id);
const choose = byId('choose'), change = byId('change'), update = byId('update'), stop = byId('stop');
const search = byId('search'), filter = byId('filter'), summary = byId('summary'), notice = byId('notice');
const supported = typeof window.showDirectoryPicker === 'function';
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

function controls(working) {
  busy = working;
  choose.hidden = !supported;
  change.hidden = !supported || !saved;
  choose.disabled = change.disabled = working;
  choose.classList.toggle('secondary', Boolean(root));
  byId('chooseLabel').textContent = root ? 'Check again' : saved ? 'Allow folder access' : 'Choose folder';
  update.disabled = working || !root || !rows.some(pending);
  update.hidden = Boolean(controller);
  stop.hidden = !controller;
  filter.hidden = !root;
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
  const response = await fetch('/server-mods/catalog', {cache:'no-store'});
  if (!response.ok) throw Error('The server addon list is unavailable. Reload this page to retry.');
  mods = (await response.json()).mods;
  render();
}

function describe() {
  const needed = rows.filter(pending);
  const conflicts = rows.filter(row => row.status === 'conflict');
  const missing = needed.filter(row => row.status === 'missing').length;
  if (conflicts.length) message('Skipped ' + conflicts.map(row => row.mod.name).join(', ') +
    '. Check for duplicate folders or conflicting mod IDs, then choose Check again.');
  if (!rows.length) summary.textContent = 'No server addons available.';
  else if (!needed.length) summary.textContent = conflicts.length ? 'Check the skipped addons before playing.' :
    'Your addons match the server. You can start Arma Reforger.';
  else summary.textContent = missing + ' missing · ' + (needed.length - missing) + ' to update or repair · ' +
    bytes(needed.reduce((n, row) => n + modSize(row.mod), 0)) + ' to download. Files install directly into your folder.';
}

async function scan() {
  rows = [];
  summary.textContent = 'Checking installed versions…';
  rows = await scanMods(root, mods);
  for (const row of rows) showLocal(row);
  applyFilter();
  describe();
}

async function connect(pick) {
  if (busy) return;
  controls(true);
  message();
  try {
    let dir = saved;
    if (pick || !dir) {
      const selected = await window.showDirectoryPicker({id:'reforger-addons', startIn:saved || 'documents', ...access});
      dir = await addonsFolder(selected);
    }
    if (await dir.requestPermission(access) !== 'granted') throw new DOMException('', 'NotAllowedError');
    saved = root = dir;
    byId('folderStatus').textContent = 'Connected to ' + root.name + ' · Versions are checked on your PC.';
    byId('folderStatus').classList.add('connected');
    remembered(root).catch(() => {});
    filter.value = 'all';
    rows = [];
    await catalog();
    await scan();
  } catch (error) {
    if (error.name !== 'AbortError') {
      message(failure(error));
      if (root && !rows.length) summary.textContent = 'Check again to refresh your addons.';
    }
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
  if (busy || !root) return;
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
    await scan().catch(() => { summary.textContent = 'Choose your addons folder again.'; });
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
  try {
    if (!supported) {
      byId('folderStatus').textContent = 'Automatic installation needs desktop Chrome or Edge. You can install ZIPs manually below.';
      byId('manual').open = true;
    }
    await catalog();
    if (supported) {
      saved = await remembered().catch(() => null);
      if (saved && await saved.queryPermission(access) === 'granted') {
        root = saved;
        byId('folderStatus').textContent = 'Connected to ' + root.name + ' · Versions are checked on your PC.';
        byId('folderStatus').classList.add('connected');
        await scan();
      } else if (saved) byId('folderStatus').textContent = 'Allow access to your saved folder, or choose another one.';
    }
  } catch (error) {
    if (!mods.length) byId('totals').textContent = 'Could not load addons.';
    message(failure(error));
  } finally { controls(false); }
}
start();
