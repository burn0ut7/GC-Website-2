// node scripts/tests/server-mods.integration.mjs http://127.0.0.1:5000
// Uses a disposable directory, never the player's Reforger profile.
import assert from 'node:assert/strict';
import {spawnSync} from 'node:child_process';
import {createHash} from 'node:crypto';
import {mkdir, mkdtemp, readFile, readdir, rename, rm, stat, unlink, writeFile} from 'node:fs/promises';
import {tmpdir} from 'node:os';
import {basename, dirname, join, resolve} from 'node:path';
import {inflateRawSync} from 'node:zlib';
import {addonsFolder, installMod, scanMods} from '../../dist/server-mod-install.mjs';
import {reportRows} from '../../dist/server-mod-report.mjs';

const base = new URL(process.argv[2]);
const request = globalThis.fetch;
globalThis.fetch = (path, options) => {
  const url = new URL(path, base);
  assert.equal(url.origin, base.origin);
  return request(url, {...options, redirect:'error'});
};
async function get(path) {
  const response = await fetch(path);
  assert.equal(response.status, 200, `${path} returned HTTP ${response.status}`);
  return response;
}

// Model just the File System Access calls made by the updater. Buffer this small
// fixture's writes until close, so abort leaves an existing file untouched.
function child(path, name) {
  assert.ok(name && !/[\\/:\0]/.test(name) && !/[. ]$/.test(name), 'Expected a single safe name');
  return join(path, name);
}
function directory(path) {
  async function handle(name, kind, {create = false} = {}) {
    const target = child(path, name);
    const info = await stat(target).catch(error => {
      if (error.code !== 'ENOENT') throw error;
      if (!create) throw new DOMException(name, 'NotFoundError');
    });
    if (info && info.isDirectory() !== (kind === 'directory')) throw new DOMException(name, 'TypeMismatchError');
    if (kind === 'directory') {
      if (!info) await mkdir(target);
      return directory(target);
    }
    if (!info) await writeFile(target, '', {flag:'wx'});
    return {
      name, kind,
      async getFile() { return new File([await readFile(target)], name); },
      async createWritable() {
        const parts = [];
        return {
          async write(bytes) { parts.push(Buffer.from(bytes)); },
          async close() { await writeFile(target, Buffer.concat(parts)); },
          async abort() { parts.length = 0; }
        };
      }
    };
  }
  return {
    name:basename(path), kind:'directory',
    getDirectoryHandle:(name, options) => handle(name, 'directory', options),
    getFileHandle:(name, options) => handle(name, 'file', options),
    removeEntry:name => unlink(child(path, name)),
    async *values() {
      for (const item of await readdir(path, {withFileTypes:true}))
        yield await handle(item.name, item.isDirectory() ? 'directory' : 'file');
    }
  };
}

// Small non-ZIP64 fixture. Read the central directory because streamed ZIPs
// carry data descriptors instead of sizes in the local file headers.
async function compareZip(mod, path) {
  const response = await get(`/server-mods/0/${mod.key}`);
  assert.match(response.headers.get('content-type'), /application\/zip/);
  const zip = Buffer.from(await response.arrayBuffer());
  const end = zip.length - 22;
  assert.equal(zip.readUInt32LE(end), 0x06054b50);
  assert.equal(zip.readUInt16LE(end + 10), mod.files.length);
  let pos = zip.readUInt32LE(end + 16);
  const names = new Set(mod.files.map(file => file.name));
  for (let i = 0; i < mod.files.length; i++) {
    assert.equal(zip.readUInt32LE(pos), 0x02014b50);
    const method = zip.readUInt16LE(pos + 10);
    const length = zip.readUInt16LE(pos + 28);
    const member = zip.toString('utf8', pos + 46, pos + 46 + length);
    const name = member.slice(mod.folder.length + 1);
    assert.ok(member.startsWith(mod.folder + '/') && names.delete(name), member);
    const local = zip.readUInt32LE(pos + 42);
    const start = local + 30 + zip.readUInt16LE(local + 26) + zip.readUInt16LE(local + 28);
    const bytes = zip.subarray(start, start + zip.readUInt32LE(pos + 20));
    assert.ok(method === 0 || method === 8);
    const unpacked = method === 0 ? bytes : inflateRawSync(bytes, {maxOutputLength:524288});
    assert.ok(unpacked.equals(await readFile(child(path, name))), `ZIP differs for ${member}`);
    pos += 46 + length + zip.readUInt16LE(pos + 30) + zip.readUInt16LE(pos + 32);
  }
}

async function compareRanges(mod, folder) {
  const path = `/server-mods/install/${mod.key}`;
  const parts = await Promise.all(mod.files.map(file => readFile(child(folder, file.name))));
  const expected = Buffer.concat(parts);
  const total = expected.length;
  const meta = mod.files.findIndex(file => file.name.toLowerCase() === 'meta');
  const metaStart = parts.slice(0, meta).reduce((n, file) => n + file.length, 0);
  const insideMeta = metaStart + Math.floor(parts[meta].length / 2);
  // Split across physical files, inside rewritten metadata and at the final byte.
  const ranges = [[0, 1], [1, insideMeta - 1], [insideMeta, total - insideMeta - 1], [total - 1, 1]];
  const pieces = [];
  for (const [offset, length] of ranges) {
    const response = await fetch(path + '?' + (offset ? `offset=${offset}&` : '') + `length=${length}`);
    assert.equal(response.status, 206);
    assert.equal(response.headers.get('content-range'), `bytes ${offset}-${offset + length - 1}/${total}`);
    assert.equal(response.headers.get('content-length'), String(length));
    assert.match(response.headers.get('content-type'), /^application\/octet-stream/);
    const piece = Buffer.from(await response.arrayBuffer());
    assert.equal(piece.length, length);
    pieces.push(piece);
  }
  assert.ok(Buffer.concat(pieces).equals(expected), 'Bounded requests must reassemble the exact addon.');
  const tail = await get(path + '?offset=' + insideMeta);
  assert.equal(tail.headers.get('content-range'), null);
  assert.ok(Buffer.from(await tail.arrayBuffer()).equals(expected.subarray(insideMeta)), 'Legacy offset changed.');
  for (const query of ['length=0', 'length=-1', 'length=', 'length=1&length=2', 'offset=-1&length=1',
    `offset=${total}&length=1`, `offset=1&length=${total}`, 'offset=1&length=9223372036854775807',
    'offset=9223372036854775808&length=1']) {
    const invalid = await fetch(path + '?' + query);
    await invalid.body?.cancel();
    assert.equal(invalid.status, 400, query);
  }
}

const page = await (await get('/server-mods')).text();
assert.doesNotMatch(page, /<h1\b|class="game-label"|webkitdirectory|id="folderFiles"/i);
assert.match(page, /href="\/server-mods\/updater\.cmd"[^>]*download="GC-Mod-Updater\.cmd"/);
assert.match(page, /double-click <strong>GC-Mod-Updater\.cmd/i);
assert.doesNotMatch(page, /It uses Windows PowerShell/);
assert.equal(page.match(/class="source"/g)?.length, 1);
assert.match(page, /id="updaterSources"[^>]*data-launcher="https:\/\/github\.com\/burn0ut7\/GC-Website-2\/blob\/main\/scripts\/GC-Mod-Launcher\.cmd"[^>]*target="_blank"[^>]*>Updater sources<\/a>/);
assert.doesNotMatch(page, /Run with PowerShell/i);
assert.match(page, /press <strong>Enter<\/strong> again to install all missing mods and updates/i);
assert.match(page, /<details id="browserInstall" hidden>/);
assert.match(page, /<details id="manual">/);
assert.match(page, /<strong>M<\/strong>/);
assert.doesNotMatch(page, /data-filter=|id="(?:filters|unchecked)"|select <strong>All mods/i);
assert.match(page, /<input type="search" id="search"/);
assert.match(page, /<table id="modTable" hidden>/);
assert.match(page, /<button id="update"[^>]*\bhidden\b/);
assert.match(page, /href="https:\/\/github\.com\/burn0ut7\/GC-Website-2\/blob\/main\/scripts\/GC-Mod-Updater\.ps1"/);
const updater = await get('/server-mods/updater');
assert.match(updater.headers.get('content-disposition'), /attachment;.*GC-Mod-Updater\.ps1/i);
const script = await readFile(new URL('../GC-Mod-Updater.ps1', import.meta.url), 'utf8');
assert.ok((await updater.text()).replaceAll('\r\n','\n') === script.replaceAll('\r\n','\n'), 'Stale Windows updater');
const command = await get('/server-mods/updater.cmd');
assert.match(command.headers.get('content-disposition'), /attachment;.*GC-Mod-Updater\.cmd/i);
const header = await readFile(new URL('../GC-Mod-Launcher.cmd', import.meta.url), 'utf8');
assert.doesNotMatch(header, /Set-ExecutionPolicy|\s-ExecutionPolicy|Unblock-File|Invoke-WebRequest|RunAs/i);
assert.equal(await command.text(), (header.trimEnd() + '\n' + script).replace(/\r?\n/g, '\r\n'));
for (const asset of ['server-mods.css', 'server-mods.mjs', 'server-mod-install.mjs', 'server-mod-report.mjs']) {
  if (asset.startsWith('server-mods.')) assert.ok(page.includes('/' + asset), asset);
  const response = await get('/' + asset);
  assert.match(response.headers.get('content-type'), asset.endsWith('.css') ? /text\/css/ : /javascript/);
  const source = await readFile(new URL('../../dist/' + asset, import.meta.url), 'utf8');
  assert.ok((await response.text()).replaceAll('\r\n','\n') === source.replaceAll('\r\n','\n'), `Stale ${asset}`);
}
const {mods, downloadMbps} = await (await get('/server-mods/catalog')).json();
assert.ok(downloadMbps > 0);
assert.equal(new Set(mods.map(mod => mod.id.toUpperCase())).size, mods.length);
assert.ok(!mods.some(mod => /^saves$/i.test(mod.folder)));
const size = mod => mod.files.reduce((total, file) => total + file.size, 0);
const candidates = mods.filter(mod => size(mod) <= 524288 && mod.files.some(file => /^ServerData\.json$/i.test(file.name)));
const mod = candidates.find(mod => size(mod) >= 50000) ?? candidates[0];
assert.ok(mod, 'Need a small mod with ServerData.json');
const fingerprint = createHash('sha256').update(mods.map(m => m.id + '=' + m.version).join(',')).digest('hex').slice(0, 16);
const states = mods.map(m => m === mod ? 'm' : 'c').join('');
const report = await reportRows(`#mods=${fingerprint}.${states}`, mods);
assert.deepEqual(report.filter(row => row.status === 'missing'), [{mod, status:'missing'}]);
const temp = resolve(tmpdir());
const sandbox = await mkdtemp(join(temp, 'gc-mod-check-'));
try {
  if (process.platform === 'win32') {
    // Exercise the actual launcher with local test code and no access to player settings.
    const name = 'GC-Mod-Updater (1) & test!.cmd';
    const fixture = header.trimEnd() + '\n' + [
      "if ((Get-ExecutionPolicy -Scope Process) -ne 'Restricted') { exit 2 }",
      "if ((Read-Host 'Press Enter') -ne '') { exit 3 }",
      "Write-Host 'Launcher passed'"
    ].join('\n');
    await writeFile(join(sandbox, name), fixture.replace(/\r?\n/g, '\r\n'));
    const result = spawnSync(process.env.ComSpec, ['/d', '/s', '/c', '""' + name + '""'], {
      cwd: sandbox, windowsVerbatimArguments: true, timeout: 15000, encoding: 'utf8',
      input: '\r\n', env: {...process.env, PSExecutionPolicyPreference:'Restricted'}
    });
    assert.equal(result.status, 0, result.stderr + result.stdout);
    assert.match(result.stdout, /Launcher passed/);
  }
  const addons = join(sandbox, 'addons');
  await mkdir(addons);
  const root = directory(addons);
  assert.equal((await addonsFolder(root)).name, 'addons');
  const saves = join(sandbox, 'saves');
  await mkdir(saves);
  await assert.rejects(addonsFolder(directory(saves)));
  const scan = async () => (await scanMods(root, [mod]))[0];
  async function install(row) {
    let received = 0;
    await installMod(root, row, {
      signal:AbortSignal.timeout(60000),
      onBytes:delta => { received += delta; },
      onWait:() => {}
    });
    assert.equal(received, size(mod));
    assert.equal((await scan()).status, 'current');
  }
  const missing = await scan();
  assert.equal(missing.status, 'missing');
  // Even a matching manual report cannot be used as a local installation plan.
  const reported = report.find(row => row.mod === mod);
  await assert.rejects(installMod(root, {...reported, folder:mod.folder}, {signal:AbortSignal.abort()}),
    /Check the addons folder/);
  assert.deepEqual(await readdir(addons), []);
  await install(missing);
  const folder = child(addons, mod.folder);
  const data = child(folder, mod.files.find(file => /^ServerData\.json$/i.test(file.name)).name);
  const metadata = JSON.parse((await readFile(data, 'utf8')).replace(/^\uFEFF/, ''));
  assert.equal(metadata.revision.version, mod.version);
  metadata.revision.version = mod.version === '0.0.0' ? '0.0.1' : '0.0.0';
  await writeFile(data, JSON.stringify(metadata));
  const mismatch = await scan();
  assert.ok(['update','repair'].includes(mismatch.status), mismatch.status);
  await install(mismatch);
  assert.deepEqual(await readdir(addons), [mod.folder]);
  assert.deepEqual((await readdir(folder)).sort(), mod.files.map(file => file.name).sort());
  await compareZip(mod, folder);
  await compareRanges(mod, folder);
  // A different prefix with the same Workshop ID must update in place.
  const renamed = 'MyCopy_' + mod.id;
  const local = child(addons, renamed);
  await rename(folder, local);
  await writeFile(child(local, 'notes.txt'), 'keep');
  await writeFile(child(local, 'data.pak_99.99.99_manifest.json'), '{}');
  await writeFile(child(local, 'meta'), 'invalid');
  const repair = await scan();
  assert.equal(repair.status, 'repair');
  assert.equal(repair.folder, renamed);

  // Simulate an interrupted response and require a byte-exact continuation.
  const original = globalThis.fetch;
  let offset = 0;
  globalThis.fetch = async (path, options) => {
    assert.equal(Number(new URL(path, base).searchParams.get('offset')), offset);
    const response = await original(path, options);
    if (offset) return response;
    const bytes = await response.arrayBuffer();
    offset = Math.floor(bytes.byteLength / 2);
    return new Response(bytes.slice(0, offset), {headers:response.headers});
  };
  try { await install(repair); } finally { globalThis.fetch = original; }
  assert.ok(offset > 0);
  assert.deepEqual(await readdir(addons), [renamed]);
  assert.equal(await readFile(child(local, 'notes.txt'), 'utf8'), 'keep');
  assert.ok(!(await readdir(local)).includes('data.pak_99.99.99_manifest.json'));
  const {meta} = JSON.parse(await readFile(child(local, 'meta'), 'utf8'));
  assert.ok(meta.versions[meta.selectedRev].package.files.every(f => f.filePath.includes('/' + renamed + '/')));
  await mkdir(folder);
  assert.equal((await scan()).status, 'conflict');
  assert.equal((await get('/server-mods/catalog')).headers.get('x-robots-tag'), 'noindex, nofollow');
  console.log(`Verified ${mods.length} mods at ${downloadMbps} Mbps. Installed and updated ${mod.folder} (${size(mod)} bytes), matching the ZIP and bounded downloads.`);
} finally {
  assert.equal(dirname(sandbox), temp);
  assert.ok(basename(sandbox).startsWith('gc-mod-check-'));
  await rm(sandbox, {recursive:true, force:true});
}
