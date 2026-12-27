import test from 'node:test';
import assert from 'node:assert/strict';
import {addonsFolder, installMod, scanMods} from '../../dist/server-mod-install.mjs';

const id = 'ABCD000000000001';
const mod = {
  id, name:'Example', folder:'Example_' + id, version:'2.0.0', key:'A'.repeat(64),
  files:[{name:'data.pak',size:42}, {name:'meta',size:1}, {name:'ServerData.json',size:1}]
};
function file(name, data) {
  const item = new File([data ? JSON.stringify(data) : new Uint8Array(42)], name);
  if (!data) item.text = async () => assert.fail('Unexpected file read: ' + name);
  return {name, kind:'file', getFile:async () => item};
}

function directory(name, ...entries) {
  async function lookup(name, options) {
    assert.ok(!options?.create, 'A scan must never create files or directories.');
    const match = entries.find(entry => entry.name.toLowerCase() === name.toLowerCase());
    if (!match) throw new DOMException('Missing entry.', 'NotFoundError');
    return match;
  }
  return {
    name, kind:'directory', entries, getDirectoryHandle:lookup, getFileHandle:lookup,
    async *values() { yield* entries; }
  };
}

function installed(name = mod.folder, version = mod.version, localId = id) {
  const revision = {version, package:{files:[{name:'data.pak', isDownloaded:true}]}};
  return directory(name, file('DATA.pak'), file('dev.gproj'),
    file('meta', {meta:{id:localId, selectedRev:0, versions:[revision]}}),
    file('ServerData.json', {id:localId, revision:{version}}));
}

async function scan(root) {
  return (await scanMods(root, [mod]))[0];
}

const wrong = {name:'WrongFolderError', message:/Documents\\My Games\\ArmaReforger\\addons/};
const workbench = {...wrong, message:/Workbench.*Documents\\My Games\\ArmaReforger\\addons/};

test('rejects Workbench markers, projects and mixed folders on selection and saved-handle scans', async () => {
  for (const root of [
    directory('ArmaReforgerWorkbench'),
    directory('addons', installed(), directory('.gc-launch-website')),
    directory('ADDONS', file('.GC-RUNTIME-CHECK')),
    directory('MyProject', file('dev.gproj')),
    directory('addons', directory('gc-reforger-core', file('addon.gproj'))),
    directory('addons', installed(), directory('AnotherProject', file('Custom.GPROJ')))
  ]) {
    await assert.rejects(addonsFolder(root), workbench);
    await assert.rejects(scan(root), workbench);
  }
});

test('saved handles are rechecked and install plans stay bound to the scanned folder', async () => {
  const root = directory('addons');
  const row = await scan(root);
  const options = {signal:AbortSignal.abort()};
  await assert.rejects(installMod(root, row, options), {name:'AbortError'});
  await assert.rejects(installMod(directory('addons'), row, options), /Check the addons folder/);
  root.entries.push(directory('.gc-runtime-check'));
  await assert.rejects(scan(root), workbench);
  await assert.rejects(installMod(root, row, options), /Check the addons folder/);
});

test('game folders allow saves, unrelated subfolders and Workshop .gproj files without reading payloads', async () => {
  const folder = 'Old Name_' + id.toLowerCase();
  const root = directory('addons', installed(folder), directory('saves', file('game.save')),
    directory('Other_123456789ABCDEF0', file('meta')), directory('notes', file('readme.txt')));
  assert.equal(await addonsFolder(root), root);
  const row = await scan(root);
  assert.equal(row.status, 'current');
  assert.equal(row.folder, folder);
  assert.equal(row.version, '2.0.0');
});

test('parent selections resolve the game folder, and custom locations can contain old versions', async () => {
  const root = directory('Addons', installed());
  const game = directory('ArmaReforger', root);
  const games = directory('My Games', directory('ArmaReforgerWorkbench', directory('addons')), game);
  for (const parent of [game, games, directory('Documents', games)]) assert.equal(await addonsFolder(parent), root);
  const custom = directory('Custom Mods', installed(mod.folder, '1.0.0'));
  assert.equal(await addonsFolder(custom), custom);
  const row = await scan(custom);
  assert.equal(row.status, 'update');
  assert.equal(row.version, '1.0.0');
});

test('genuine addons folders report missing mods and incomplete installs need repair', async () => {
  for (const root of [directory('addons', directory('saves')), directory('Empty custom')]) {
    assert.equal(await addonsFolder(root), root);
    assert.equal((await scan(root)).status, 'missing');
  }
  assert.equal((await scan(directory('addons', directory(mod.folder, file('data.pak'))))).status, 'repair');
  const interrupted = installed();
  interrupted.entries.push(file('gc-addon-update.pending'));
  assert.equal((await scan(directory('addons', interrupted))).status, 'repair');
});

test('duplicate IDs and conflicting metadata stay conflicts', async () => {
  assert.equal((await scan(directory('addons', installed(), installed('Other_' + id)))).status, 'conflict');
  const mismatch = installed(mod.folder, mod.version, 'FFFFFFFFFFFFFFFF');
  assert.equal((await scan(directory('addons', mismatch))).status, 'conflict');
});

test('wrong selections point players to the game addons folder', async () => {
  for (const root of [installed(), directory('saves'), directory('Downloads', file('notes.txt')),
    directory('My Games', directory('ArmaReforgerWorkbench')), directory('ArmaReforger', directory('profile'))]) {
    await assert.rejects(addonsFolder(root), wrong);
    await assert.rejects(scan(root), wrong);
  }
});
