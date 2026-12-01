import english from './faction-names.en.json?v=faction-labels-1' with {type:'json'};

export const missionTypes = {COOP:'CO-OP',TVT:'TVT',COTVT:'COTVT',TRNG:'Training',LOL:'LOL',TEST:'Testing',BROKEN:'Broken'};

export function mapName(metadata, maps) {
  const catalogMap = metadata?.map || metadata?.repositoryFacts?.terrain?.name;
  if (catalogMap) return catalogMap;
  const world = (metadata?.world || '').replaceAll('\\', '/').toLowerCase();
  const matches = maps.filter(m => m.worldSuffix && world.endsWith(m.worldSuffix.replaceAll('\\', '/').toLowerCase()));
  const names = [...new Set(matches.map(m => m.name).filter(Boolean))];
  // An ambiguous or unknown world must not acquire a guessed terrain name.
  return names.length === 1 ? names[0] : null;
}

export function missionFactions(metadata) {
  const result = [], known = new Set();
  // Configured factions may include unused teams. Show observed world/slot keys only.
  for (const faction of [...(metadata.generated?.factions || []), ...(metadata.forces || []).map(f=>f.faction), ...(metadata.generated?.playerSlots || []).flatMap(s=>[s.faction,s.loadoutFaction])].filter(Boolean)) {
    if (!known.has(faction.toLowerCase())) { result.push(faction); known.add(faction.toLowerCase()); }
  }
  return result;
}

export function missionFactionName(key, metadata = {}, fallback = 'Unknown faction') {
  const labels = metadata.factionNames || {};
  const name = Object.hasOwn(labels, key) ? labels[key] : null;
  if (name && !name.startsWith('#')) return name;
  if (Object.hasOwn(english, name)) return english[name];
  return Object.hasOwn(english, key) ? english[key] : fallback;
}

export function slotLabel(slot) {
  if (slot.name && !slot.name.startsWith('#')) return slot.name;
  return (slot.prefab || '').split('/').pop()?.replace(/\.et$/i,'').replaceAll('_',' ') || 'Unknown loadout';
}

export function missionLabels(metadata = {}, tags = []) {
  const factions = new Set(missionFactions(metadata));
  const values = [...tags, metadata.startTime, metadata.era, ...(metadata.objectives || []),
    ...(metadata.assetTypes || []), ...factions, ...(metadata.mods || []),
    ...(metadata.tags || [])].filter(Boolean);
  const unique = new Map();
  for (const value of values) {
    const fallback = factions.has(value) || value.startsWith('#') ? 'Unknown faction' : value;
    const label = missionTypes[value] ?? missionFactionName(value, metadata, fallback);
    if (!unique.has(label.toLowerCase())) unique.set(label.toLowerCase(), label);
  }
  return [...unique.values()];
}

export const leadershipStatLabels = {commanderMissions:'CO', leaderMissions:'Leadership'};
