// Everything about the local installation stays here. Only the opaque server key
// and a byte offset are sent over the network.
const folderId = name => /_([a-f0-9]{16})$/i.exec(name)?.[1].toUpperCase();
const partName = /^(?:data\d*\.pak|resourceDatabase\.rdb|[^/\\:]+\.gproj|thumbnail\.(?:png|jpg))$/i;
const sidecar = /^(.+)_(\d+(?:\.\d+){1,3})_manifest\.json$/i;
const marker = 'gc-addon-update.pending';
const safe = name => typeof name === 'string' && name.length && !/[\\/:*?"<>|\x00-\x1f]|[ .]$/.test(name);
const same = (a, b) => a.toLowerCase() === b.toLowerCase();

export const modSize = mod => mod.files.reduce((size, file) => size + file.size, 0);

function validate(mod) {
  if (!safe(mod.folder) || folderId(mod.folder) !== mod.id || !/^[A-F0-9]{64}$/.test(mod.key)
      || !/^\d+(?:\.\d+){1,3}$/.test(mod.version)) throw Error('Invalid server addon.');
  const names = new Set();
  for (const {name, size} of mod.files) {
    const manifest = sidecar.exec(name);
    if (!safe(name) || names.has(name.toLowerCase()) || !Number.isSafeInteger(size) || size <= 0 ||
        !(partName.test(name) || /^(meta|ServerData\.json)$/i.test(name) ||
          (manifest && manifest[2] === mod.version && partName.test(manifest[1]))))
      throw Error('Unexpected file in ' + mod.name + '.');
    names.add(name.toLowerCase());
  }
  if (!names.has('data.pak') || !names.has('meta') || !same(mod.files.at(-1).name, 'ServerData.json'))
    throw Error('Incomplete server addon.');
}

async function optionalFile(folder, name) {
  try { return await (await folder.getFileHandle(name)).getFile(); }
  catch (error) { if (error.name !== 'NotFoundError') throw error; }
}

async function metadata(folder, name) {
  const file = await optionalFile(folder, name);
  if (!file || file.size > 4194304) return null;
  try { return JSON.parse(await file.text()); }
  catch (error) { if (!(error instanceof SyntaxError)) throw error; }
}

const gamePath = ['Documents', 'My Games', 'ArmaReforger', 'addons'];
const checkedRows = new WeakMap();

function wrongFolder(workbench = false) {
  const reason = workbench ? 'This looks like a Workbench project folder. ' : '';
  const error = Error(reason + 'Choose ' + gamePath.join('\\') + ' or your custom game addons folder.');
  error.name = 'WrongFolderError';
  return error;
}

// Directory handles expose only the last path component. Both Workbench and
// the game call it "addons", so check the contents even for a saved handle.
async function addonIndex(root) {
  if (/^(?:arma\s*reforger\s*)?workbench$/i.test(root.name)) throw wrongFolder(true);
  if (folderId(root.name) || same(root.name, 'saves') || gamePath.slice(0, -1).some(p => same(p, root.name)))
    throw wrongFolder();
  const byId = new Map(), otherFolders = [];
  let empty = true, hasMods = false;
  for await (const entry of root.values()) {
    empty = false;
    if (/^\.gc-(launch-website|runtime-check)$/i.test(entry.name) ||
        (entry.kind === 'file' && /\.gproj$/i.test(entry.name))) throw wrongFolder(true);
    const id = folderId(entry.name);
    if (id) {
      if (entry.kind === 'directory') hasMods = true;
      byId.set(id, byId.has(id) || entry.kind !== 'directory' ? null : entry);
    } else if (entry.kind === 'directory' && !same(entry.name, 'saves')) otherFolders.push(entry);
  }
  if (!empty && !hasMods && !same(root.name, 'addons')) throw wrongFolder();
  // Projects contain a .gproj directly under an unsuffixed folder. Check
  // names one level down without reading files or traversing source trees.
  for (const folder of otherFolders) {
    for await (const child of folder.values()) {
      if (child.kind === 'file' && /\.gproj$/i.test(child.name)) throw wrongFolder(true);
    }
  }
  return byId;
}

// Accept the usual parent folders as well as an explicitly selected custom location.
export async function addonsFolder(picked) {
  const parent = gamePath.findIndex(part => same(part, picked.name));
  let dir = picked;
  if (parent >= 0) {
    try {
      for (const child of gamePath.slice(parent + 1)) dir = await dir.getDirectoryHandle(child);
    } catch (error) {
      if (error.name === 'NotFoundError' || error.name === 'TypeMismatchError') throw wrongFolder();
      throw error;
    }
  }
  await addonIndex(dir);
  return dir;
}

async function inspect(folder, mod) {
  const [data, info, pending] = await Promise.all([
    metadata(folder, 'ServerData.json'), metadata(folder, 'meta'), optionalFile(folder, marker)
  ]);
  const meta = info?.meta, selected = meta?.versions?.[meta.selectedRev];
  if ([data?.id, meta?.id].some(id => id && String(id).toUpperCase() !== mod.id)) return {status:'conflict'};
  let version = data?.revision?.version || selected?.version;
  if (!version) {
    for await (const entry of folder.values()) {
      const match = sidecar.exec(entry.name);
      if (match && /\.gproj$/i.test(match[1])) { version = match[2]; break; }
    }
  }
  if (!version && !pending && !await optionalFile(folder, 'data.pak')) {
    // Don't overwrite an unrelated, nonempty folder just because its suffix matches.
    for await (const entry of folder.values()) return {status:'conflict'};
  }
  if (pending || !data?.id || data.revision?.corrupted || !version || !meta?.id ||
      selected?.version !== version || data.revision?.version !== version || selected.corrupted ||
      !Array.isArray(selected.package?.files) || !selected.package.files.length ||
      selected.package.files.some(file => !file || file.isCorrupted || file.isDownloaded === false))
    return {status:'repair', version};
  if (version !== mod.version) return {status:'update', version};
  // Local metadata can legitimately differ (e.g. absolute vs relative paths).
  // Compare payload sizes without reading gigabytes of local content.
  const complete = await Promise.all(mod.files.map(async part => {
    const file = await optionalFile(folder, part.name);
    return file?.size > 0 && (!partName.test(part.name) || file.size === part.size);
  }));
  return {status:complete.every(Boolean) ? 'current' : 'repair', version};
}

export async function scanMods(root, mods) {
  checkedRows.delete(root);
  const byId = await addonIndex(root);
  const rows = [];
  // Bound the number of concurrent filesystem calls on large libraries.
  for (let i = 0; i < mods.length; i += 6) {
    rows.push(...await Promise.all(mods.slice(i, i + 6).map(async mod => {
      validate(mod);
      const dir = byId.get(mod.id);
      const state = dir === undefined ? {status:'missing'} : dir === null ? {status:'conflict'} : await inspect(dir, mod);
      return {mod, folder:dir?.name ?? mod.folder, ...state};
    })));
  }
  checkedRows.set(root, new WeakSet(rows));
  return rows;
}

function delay(ms, signal) {
  return new Promise((resolve, reject) => {
    signal.throwIfAborted();
    function abort() { clearTimeout(timer); reject(signal.reason); }
    const timer = setTimeout(() => { signal.removeEventListener('abort', abort); resolve(); }, ms);
    signal.addEventListener('abort', abort, {once:true});
  });
}

async function* download(mod, {signal, onBytes, onWait}) {
  const total = modSize(mod);
  let offset = 0, retries = 0;
  while (offset < total) {
    signal.throwIfAborted();
    let response, reader;
    try {
      response = await fetch('/server-mods/install/' + mod.key + '?offset=' + offset,
        {signal, cache:'no-store', redirect:'error'});
      if (response.status === 429) {
        const seconds = Math.max(1, Math.min(30, Number(response.headers.get('Retry-After')) || 5));
        onWait('All download slots are busy. Retrying in ' + seconds + 's…');
        await delay(seconds * 1000, signal);
        continue;
      }
      if (response.status === 404) throw Error('The server copy changed. Check again to get the latest version.');
      if (!response.ok) throw TypeError('Download unavailable.');
      const length = response.headers.get('Content-Length');
      if (!response.headers.get('Content-Type')?.startsWith('application/octet-stream') ||
          (length !== null && Number(length) !== total - offset))
        throw Error('Unexpected download size. Check again before updating.');
      reader = response.body.getReader();
      onWait('');
      while (offset < total) {
        const {value, done} = await reader.read();
        if (done) throw TypeError('Incomplete download.');
        if (offset + value.length > total) throw Error('Unexpected data from server.');
        offset += value.length;
        onBytes(value.length);
        yield value;
      }
    } catch (error) {
      signal.throwIfAborted();
      if (!(error instanceof TypeError)) throw error;
      if (++retries > 3) throw Error('Connection lost. Choose Update all to retry.');
      onWait('Connection interrupted. Resuming…');
      await delay(1000 * retries, signal);
    } finally {
      await (reader ?? response?.body)?.cancel().catch(() => {});
    }
  }
}

async function obsoleteFiles(folder, mod) {
  const keep = new Set(mod.files.map(file => file.name.toLowerCase()));
  const old = new Set();
  for await (const entry of folder.values()) {
    if (entry.kind !== 'file' || keep.has(entry.name.toLowerCase())) continue;
    const match = sidecar.exec(entry.name);
    if (!match || !safe(match[1]) || !partName.test(match[1])) continue;
    old.add(entry.name);
    // Only remove retired payloads identified by a matching Workshop sidecar.
    if (!keep.has(match[1].toLowerCase()) && await optionalFile(folder, match[1])) old.add(match[1]);
  }
  return old;
}

export async function installMod(root, row, {signal, onBytes = () => {}, onWait = () => {}}) {
  const {mod, folder} = row;
  validate(mod);
  if (!checkedRows.get(root)?.has(row) || !safe(folder) || folderId(folder) !== mod.id ||
      !['update','missing','repair'].includes(row.status))
    throw Error('Check the addons folder before updating.');
  const stream = download(mod, {signal, onBytes, onWait});
  try {
    // Wait for the first bytes before making any local changes.
    let chunk = (await stream.next()).value;
    const dir = await root.getDirectoryHandle(folder, {create:true});
    const state = await inspect(dir, mod);
    if (state.status === 'conflict') throw Error('Conflicting local addon. Check your folder.');
    const obsolete = await obsoleteFiles(dir, mod);
    await dir.getFileHandle(marker, {create:true});
    for (const part of mod.files) {
      signal.throwIfAborted();
      const target = await dir.getFileHandle(part.name, {create:true});
      const writable = await target.createWritable();
      try {
        // Batch small network chunks into bounded writes. A writable only replaces
        // the previous file on close. No archive or second addon directory is needed.
        let remaining = part.size;
        const rewrite = same(part.name, 'meta') && folder !== mod.folder;
        const buffer = new Uint8Array(rewrite ? remaining : Math.min(remaining, 512 * 1024));
        while (remaining) {
          const length = Math.min(buffer.length, remaining);
          let filled = 0;
          while (filled < length) {
            if (!chunk.length) chunk = (await stream.next()).value;
            const n = Math.min(chunk.length, length - filled);
            buffer.set(chunk.subarray(0, n), filled);
            chunk = chunk.subarray(n);
            filled += n;
          }
          signal.throwIfAborted();
          if (rewrite) {
            const data = JSON.parse(new TextDecoder().decode(buffer));
            for (const file of data.meta.versions[data.meta.selectedRev].package.files)
              file.filePath = '$profile:../addons/' + folder + '/' + file.name;
            await writable.write(new TextEncoder().encode(JSON.stringify(data)));
          } else await writable.write(buffer.subarray(0, length));
          remaining -= length;
        }
        await writable.close();
      } catch (error) {
        await writable.abort().catch(() => {});
        throw error;
      }
    }
    signal.throwIfAborted();
    for (const name of obsolete) await dir.removeEntry(name);
    await dir.removeEntry(marker);
  } finally {
    await stream.return();
  }
}
