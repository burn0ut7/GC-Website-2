export function workshopId(value){
  const match=value.trim().match(/^(?:([a-f0-9]{16})|https?:\/\/reforger\.armaplatform\.com\/workshop\/([a-f0-9]{16})(?:[-/?#]\S*)?)$/i);
  if(!match)throw Error('Enter a 16-character Workshop ID or a Reforger Workshop link.');
  return (match[1] || match[2]).toUpperCase();
}

export function workshopIds(value) {
  let mods=value;
  if(typeof mods==='string') {
    const text=mods.trim();
    if(text.startsWith('[')) {
      try { mods=JSON.parse(text); }
      catch { throw Error('Check the JSON mods array for missing commas or brackets.'); }
    } else mods=text.split(/[\s,;]+/).filter(Boolean).map(workshopId);
  }
  if(!Array.isArray(mods))throw Error('Expected an array of Workshop mods.');
  const ids=mods.map(mod=>typeof mod==='string'?mod:mod?.modId);
  if(ids.some(id=>typeof id!=='string'||!/^[a-f0-9]{16}$/i.test(id.trim())))
    throw Error('Each Workshop ID must have 16 hexadecimal characters.');
  return [...new Set(ids.map(id=>id.trim().toUpperCase()))];
}

// Never send or persist the source config. It may contain server credentials.
export function readMissionConfig(text) {
  let config;
  try { config=JSON.parse(text.trim()); }
  catch { throw Error('Paste valid JSON from a Reforger server configuration or its game section.'); }
  const game=config?.game ?? config;
  const scenarioId=game?.scenarioId;
  if(typeof scenarioId!=='string'||!/^\{[0-9a-f]{16}\}.+\.conf$/i.test(scenarioId.trim()))
    throw Error('The configuration needs a scenarioId with a resource GUID and .conf path.');
  const modIds=workshopIds(game.mods ?? []);
  const maxPlayers=game.maxPlayers;
  if(maxPlayers!=null && (!Number.isInteger(maxPlayers)||maxPlayers<1||maxPlayers>10000))
    throw Error('Check maxPlayers in the configuration.');
  return {scenarioId:scenarioId.trim(),modIds,maxPlayers:maxPlayers??''};
}
