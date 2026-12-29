// A missing timestamp is unknown. The original server scan is never a new arrival.
export const needsReview=m=>m.playCount===0 && (m.nativeRecords>0 || m.chartSamples>0);
export const noRecordedPlays=m=>m.playCount===0 && !needsReview(m);
export const addonsPresent=p=>p?.installed && !p.identityChanged && p.missingAddons?.length===0;
const recent=(date,now)=>!!date && Date.parse(date)>=now-30*86400000 && Date.parse(date)<=now;

export const newMission=(m,now=Date.now())=>m.regularMission && m.afterInitialSync && !m.hasLegacyEntry &&
  !m.availability && m.playCount===0 && recent(m.catalogSince,now);

export const updatedMission=(m,now=Date.now())=>m.regularMission && !m.availability && recent(m.lastUpdated,now);

export function historyMatches(m,p,history,server,now=Date.now()){
  if(history==='updated' && !updatedMission(m,now))return false;
  if(history==='new' && !newMission(m,now))return false;
  if(history==='first' && !(m.regularMission && noRecordedPlays(m) && addonsPresent(p)))return false;
  if(history==='none' && !noRecordedPlays(m))return false;
  if(history==='played' && !m.playCount)return false;
  if(history==='review' && !needsReview(m))return false;
  if(history==='legacy' && !m.legacyPlayCount)return false;
  if(history==='absent' && (m.hasLegacyEntry || m.availability))return false;
  if(server==='addons')return p?.missingAddons?.length===0;
  if(server==='missing-mods')return !!p?.missingAddons?.length;
  if(server==='present')return p?.beyondCore?.count===0;
  if(server==='absent')return p?.beyondCore?.count>0;
  if(server==='new')return !!p?.newMods?.length;
  return true;
}

const shortDate={month:'short',day:'numeric',year:'numeric'};
const dayFormat=new Intl.DateTimeFormat('en-US',{...shortDate,timeZone:'UTC'});
const localDay=new Intl.DateTimeFormat('en-US',shortDate);
export const historyDay=day=>dayFormat.format(new Date(day+'T00:00:00Z'));

// A historical calendar day never shifts with time zone. A timed session
// keeps its local calendar date and full timestamp for sorting and playback.
export function lastPlayedDate({lastPlayedDay,lastPlayedAt}){
  if(lastPlayedDay)return historyDay(lastPlayedDay);
  return lastPlayedAt==null?'—':localDay.format(lastPlayedAt*1000);
}

export function inventoryLabel(p,now=Date.now()){
  if(!p)return '';
  const warnings=[];
  if(!p.installed)warnings.push('Not in installed pack');
  if(p.identityChanged)warnings.push('Scenario ID changed');
  if(p.missingAddons?.length)warnings.push(p.missingAddons.length===1?'1 add-on missing':p.missingAddons.length+' add-ons missing');
  if(warnings.length)return warnings.join(' \u00b7 ');
  if(recent(p.returnedAt,now))return 'Returned '+new Date(p.returnedAt).toLocaleDateString();
  if(!p.returnedAt && recent(p.addedAt,now))return 'New on server '+new Date(p.addedAt).toLocaleDateString();
  return '';
}
