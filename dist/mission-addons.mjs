// Workshop IDs also identify core entries while mission metadata is still loading.
const coreModNames = new Map([
  ['65AD7BE594439A52', 'ACE All in One Dev'],
  ['65AD7C139EB4C1A1', 'ACE Backblast Dev'],
  ['68F77A54920B80AF', 'ACE Ballistics Dev'],
  ['65AD7C249E4ECDFB', 'ACE Captives Dev'],
  ['65AD7C379CBD394D', 'ACE Carrying Dev'],
  ['65AD7BCC9F6B3B4E', 'ACE Chopping Dev'],
  ['65AD7CF69FAF1FDD', 'ACE Compass Dev'],
  ['664AFDC993C9CE1A', 'ACE Cook-Off Dev'],
  ['65AD7D0D9941A380', 'ACE Core Dev'],
  ['65AD7D1E9EEAFA53', 'ACE Explosives Dev'],
  ['68EAA4B96976D557', 'ACE Facepaint Dev'],
  ['65AD7D2E9866FA6E', 'ACE Finger Dev'],
  ['65AD7D4099944EBD', 'ACE Magazine Repack Dev'],
  ['671F73D99978B4F2', 'ACE Medical Breathing Dev'],
  ['65AD7D4F994EA327', 'ACE Medical Circulation Dev'],
  ['6586079789278413', 'ACE Medical Core Dev'],
  ['65B343F799FB521B', 'ACE Medical Hitzones Dev'],
  ['65B8EA178A3E94E3', 'ACE Overheating Dev'],
  ['65AD7C75826B46C6', 'ACE Radio Dev'],
  ['68FC0EDE9F677A3C', 'ACE Scopes Dev'],
  ['65AD7CB89F219E38', 'ACE Tactical Ladder Dev'],
  ['65AD7CD09CAEC4E2', 'ACE Tactical Periscope Dev'],
  ['65AD7CE59E8DB349', 'ACE Trenches Dev'],
  ['667B230F9505C8BA', 'ACE Weather Dev'],
  ['5B0D1E4380971EBD', 'COALITION Squad Interface'],
  ['6A4AF7AA127CC8A1', 'GC Line of Sight'],
  ['0315131312150201', 'GC Lobby'],
  ['668694557A25D236', 'GC Splints'],
  ['684CE8AA3B1D6573', 'GC Suppression'],
  ['623555110E2B2CA1', 'Global Conflicts CORE Dev'],
  ['623555110E2B2CA0', 'Global Conflicts Core'],
  ['6A115D5DFF7ED870', 'Global Conflicts Lobby - Dev'],
  ['62D55563549DA97C', 'Global Conflicts Missions Dev'],
  ['6579047172DCEBB4', 'Global Conflicts Training'],
  ['6156F2F771D5D73D', 'Global Conflicts Units'],
  ['6156F2F771D5D73E', 'Global Conflicts Units Dev']
]);
const coreLabels = new Set([...coreModNames.values(), 'CSI - COALITION Squad Interface'].map(name => name.toLowerCase()));

export function isMissionSpecificMod(mod) {
  return !coreModNames.has((mod.id || mod.name).toUpperCase()) && !coreLabels.has(mod.name.toLowerCase());
}

export function addonGroups(metadata) {
  // Editor scans can include entire faction catalogues. Once a runtime list
  // exists, use the scan for labels only, regardless of its schema version.
  const runtime = metadata.addonCoverage === 'runtime';
  const terrain = metadata.repositoryFacts?.terrain;
  const captured = new Map(), required = new Map();
  const rows = metadata.generated?.loadedAddons ?? [];
  const labels = new Map([
    ['62D55563549DA97C', 'Global Conflicts Missions Dev'],
    ['623555110E2B2CA0', 'Global Conflicts Core'],
    ['6156F2F771D5D73D', 'Global Conflicts Units']
  ]);
  if (terrain?.addonId) labels.set(terrain.addonId, terrain.name);
  const vanilla = new Set(['5614BBCCBB55ED1C','58D0FB3206B6F859','6566A2D70498DA6B']);
  for (const row of rows) {
    const id = row.guid?.toUpperCase();
    if (!id) continue;
    if (!runtime && row.vanilla) vanilla.add(id);
    if (row.title || row.id) labels.set(id, row.title || row.id);
  }
  function add(group, value) {
    if (!value) return;
    const id = /^[a-f0-9]{16}$/i.test(value) ? value.toUpperCase() : null;
    if (id && vanilla.has(id)) return;
    group.set(id || value.toLowerCase(), {id, name: labels.get(id) || value});
  }
  for (const row of rows) {
    const referenced = !runtime && metadata.generated?.schemaVersion !== 3 &&
      (row.referencedByPlacedPrefab || row.referencedByResource);
    add(referenced ? required : captured, row.guid);
  }
  for (const id of metadata.requiredAddonIds || []) add(required, id);
  add(required, metadata.repositoryFacts?.ownerId);
  for (const id of metadata.repositoryFacts?.packDependencies || []) add(required, id);
  add(required, terrain?.addonId);
  if (!runtime && metadata.addonCoverage !== 'editorCapture') {
    const knownNames = new Set([...captured.values(), ...required.values()].map(a => a.name.toLowerCase()));
    for (const mod of metadata.mods || []) {
      if (!knownNames.has(mod.toLowerCase()) && !captured.has(mod.toUpperCase())) add(required, mod);
    }
  }
  for (const key of required.keys()) captured.delete(key);
  const sorted = group => [...group.values()].sort((a,b) => a.name.localeCompare(b.name));
  return {required: sorted(required), captured: sorted(captured)};
}
