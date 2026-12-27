// A directory input gives us a snapshot of Files, never permission to write.
// Keep only direct addon files. scanMods reads the two metadata files on demand.
const addon = /_[a-f0-9]{16}$/i;
const usualPath = ['documents', 'my games', 'armareforger', 'addons'];
const wrongFolder = 'Choose the addons folder that contains all your mod folders.';

function directory(name, files) {
  return {
    name, kind:'directory',
    async *values() {
      for (const file of files.values()) yield {name:file.name, kind:'file'};
    },
    async getFileHandle(name) {
      const file = files.get(name.toLowerCase());
      if (!file) throw new DOMException('File not found.', 'NotFoundError');
      return {name:file.name, kind:'file', getFile:async () => file};
    }
  };
}

export function selectedFolder(files) {
  if (!files?.length) throw Error('No files selected. Choose your addons folder. For an empty folder, use the Windows updater below.');
  const picked = files[0].webkitRelativePath?.split('/')[0];
  if (!picked || addon.test(picked) || /^saves$/i.test(picked)) throw Error(wrongFolder);
  const parent = usualPath.indexOf(picked.toLowerCase());
  const path = parent < 0 ? [picked.toLowerCase()] : usualPath.slice(parent);
  const folders = new Map();
  let name, recognized = false;
  for (const file of files) {
    const parts = file.webkitRelativePath?.split('/');
    if (parts?.[0] !== picked || parts.at(-1) !== file.name || parts.some(p => !p || p === '.' || p === '..'))
      throw Error(wrongFolder);
    if (parts.length <= path.length || !path.every((p, i) => parts[i].toLowerCase() === p)) continue;
    name = parts[path.length - 1];
    const folder = parts[path.length];
    if (!addon.test(folder)) continue;
    if (!folders.has(folder)) folders.set(folder, new Map());
    const entries = folders.get(folder);
    if (!entries || parts.length !== path.length + 2) continue;
    const key = file.name.toLowerCase();
    if (/^(serverdata\.json|meta|data\.pak|.+\.gproj_[\d.]+_manifest\.json)$/.test(key)) recognized = true;
    if (entries.has(key)) folders.set(folder, null);
    else entries.set(key, file);
  }
  if (!name || (parent < 0 && !recognized)) throw Error(wrongFolder);
  return {
    name,
    async *values() {
      // Keep distinct folder names, even for the same ID. scanMods reports
      // duplicates and non-directory entries as conflicts rather than missing.
      for (const [folder, entries] of folders)
        yield entries?.size ? directory(folder, entries) : {name:folder, kind:'file'};
    }
  };
}
