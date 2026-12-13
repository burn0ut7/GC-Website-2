export const missionTypes = {__proto__:null,COOP:'CO-OP',TVT:'TVT',COTVT:'COTVT',TRNG:'Training',LOL:'LOL',TEST:'Testing',BROKEN:'Broken'};

export function orderedMissionTags(type, era, factions, startTime, extras) {
  const labels = new Map();
  for (const value of [missionTypes[type] ?? type, era, ...factions.slice().sort(), startTime, ...extras]) {
    const label = value?.trim();
    if (label && !labels.has(label.toLowerCase())) labels.set(label.toLowerCase(), label);
  }
  return [...labels.values()];
}
