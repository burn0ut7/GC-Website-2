export function addonGroups(metadata) {
  const terrain = metadata.repositoryFacts?.terrain;
  const captured = new Map(), required = new Map();
  const rows = metadata.generated?.loadedAddons ?? [];
  const labels = new Map([
    ['62D55563549DA97C', 'Global Conflicts Missions Dev'],
    ['623555110E2B2CA0', 'Global Conflicts Core'],
    ['6156F2F771D5D73D', 'Global Conflicts Units']
  ]);
  if (terrain?.addonId) labels.set(terrain.addonId, terrain.name);
  const vanilla = new Set();
  for (const row of rows) {
    const id = row.guid?.toUpperCase();
    if (!id) continue;
    if (row.vanilla) vanilla.add(id);
    if (row.title || row.id) labels.set(id, row.title || row.id);
  }
  function add(group, value) {
    if (!value) return;
    const id = /^[a-f0-9]{16}$/i.test(value) ? value.toUpperCase() : null;
    if (id && vanilla.has(id)) return;
    group.set(id || value.toLowerCase(), {id, name: labels.get(id) || value});
  }
  for (const row of rows) {
    const referenced = metadata.generated?.schemaVersion !== 3 && (row.referencedByPlacedPrefab || row.referencedByResource);
    add(referenced ? required : captured, row.guid);
  }
  for (const id of metadata.capturedAddonIds || []) add(captured, id);
  for (const id of metadata.requiredAddonIds || []) add(required, id);
  add(required, terrain?.addonId);
  const knownNames = new Set([...captured.values(), ...required.values()].map(a => a.name.toLowerCase()));
  for (const mod of metadata.mods || []) {
    if (!knownNames.has(mod.toLowerCase()) && !captured.has(mod.toUpperCase())) add(required, mod);
  }
  for (const key of required.keys()) captured.delete(key);
  const pack = new Map();
  for (const id of metadata.repositoryFacts?.packDependencies || []) add(pack, id);
  const sorted = group => [...group.values()].sort((a,b) => a.name.localeCompare(b.name));
  return {required: sorted(required), captured: sorted(captured), pack: sorted(pack)};
}
