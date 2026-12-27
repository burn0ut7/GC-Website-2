import test from 'node:test';
import assert from 'node:assert/strict';
import {selectedFolder} from '../../dist/server-mod-folder.mjs';
import {scanMods} from '../../dist/server-mod-install.mjs';

const id = 'ABCD000000000001';
const mod = {
  id, name:'Example', folder:'Example_' + id, version:'2.0.0', key:'A'.repeat(64),
  files:[{name:'data.pak',size:42}, {name:'meta',size:1}, {name:'ServerData.json',size:1}]
};
function file(path, data) {
  const item = new File([data ? JSON.stringify(data) : new Uint8Array(42)], path.split('/').at(-1));
  Object.defineProperty(item, 'webkitRelativePath', {value:path});
  if (!data) item.text = async () => assert.fail('Unexpected file read: ' + path);
  return item;
}
function installed(path, version = mod.version, localId = id) {
  const revision = {version, package:{files:[{name:'data.pak', isDownloaded:true}]}};
  return [
    file(path + '/DATA.pak'),
    file(path + '/meta', {meta:{id:localId, selectedRev:0, versions:[revision]}}),
    file(path + '/ServerData.json', {id:localId, revision:{version}})
  ];
}
async function scan(files) {
  return (await scanMods(selectedFolder(files), [mod]))[0];
}

test('the read-only snapshot recognizes a renamed addon and does not read payloads or unrelated data', async () => {
  const folder = 'Old Name_' + id.toLowerCase();
  const files = [...installed('addons/' + folder), file('addons/saves/ServerData.json'),
    file('addons/Other_123456789ABCDEF0/meta'), file('addons/' + folder + '/nested/meta')];
  const root = selectedFolder(files);
  files.length = 0; // The UI can clear the input after selection.
  assert.equal(root.name, 'addons');
  assert.equal(root.getDirectoryHandle, undefined);
  const [row] = await scanMods(root, [mod]);
  assert.equal(row.status, 'current');
  assert.equal(row.folder, folder);
  assert.equal(row.version, '2.0.0');
});

test('parent selections use only ArmaReforger/addons, and custom folders support old versions', async () => {
  for (const parent of ['ArmaReforger', 'My Games/ArmaReforger', 'Documents/My Games/ArmaReforger']) {
    const root = selectedFolder([file(parent + '/profile/meta'), ...installed(parent + '/Addons/' + mod.folder)]);
    assert.equal(root.name, 'Addons');
    assert.equal((await scanMods(root, [mod]))[0].status, 'current');
  }
  const row = await scan(installed('Custom Mods/' + mod.folder, '1.0.0'));
  assert.equal(row.status, 'update');
  assert.equal(row.version, '1.0.0');
});

test('genuine addons folders report missing mods and incomplete installs need repair', async () => {
  assert.equal((await scan([file('addons/saves/game.save')])).status, 'missing');
  assert.equal((await scan([file('addons/' + mod.folder + '/data.pak')])).status, 'repair');
});

test('duplicate IDs, ambiguous file names, and conflicting metadata stay conflicts', async () => {
  const files = installed('addons/' + mod.folder);
  assert.equal((await scan([...files, ...installed('addons/Other_' + id)])).status, 'conflict');
  assert.equal((await scan([...files, file('addons/' + mod.folder + '/META')])).status, 'conflict');
  assert.equal((await scan(installed('addons/' + mod.folder, mod.version, 'FFFFFFFFFFFFFFFF'))).status, 'conflict');
});

test('empty, invalid, and unrelated selections do not mark the whole catalog missing', () => {
  assert.throws(() => selectedFolder([]), /No files.*addons folder/);
  for (const files of [
    installed(mod.folder), installed('saves/' + mod.folder), [file('Downloads/notes.txt')],
    [file('Custom/' + mod.folder + '/notes.txt')], [file('My Games/Elsewhere/addons/example')],
    [file('ArmaReforger/profile/notes')], [file('addons/../meta')], [file('meta')],
    [file('addons/saves/notes'), file('other/data.pak')]
  ]) assert.throws(() => selectedFolder(files), /Choose the addons folder/);
});
