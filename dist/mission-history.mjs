// A missing timestamp is unknown. The original server scan is never a new arrival.
export const needsReview=m=>m.playCount===0 && (m.nativeRecords>0 || m.chartSamples>0);
export const noRecordedPlays=m=>m.playCount===0 && !needsReview(m);
export const addonsPresent=p=>p?.installed && !p.identityChanged && p.missingAddons?.length===0;
const recent=(date,now)=>!!date && Date.parse(date)>=now-30*86400000 && Date.parse(date)<=now;

export const newMission=(m,now=Date.now())=>m.regularMission && m.afterInitialSync && !m.hasLegacyEntry &&
  !m.availability && m.playCount===0 && recent(m.catalogSince,now);

export function activityLabel(m){
  if(!needsReview(m))return '';
  if(m.nativeRecords)return m.nativeRecords+(m.nativeRecords===1?' session':' sessions')+', no confirmed play';
  return 'Only seen on the old server chart';
}

export function historyMatches(m,p,history,server,now=Date.now()){
  if(history==='new' && !newMission(m,now))return false;
  if(history==='first' && !(m.regularMission && noRecordedPlays(m) && addonsPresent(p)))return false;
  if(history==='none' && !noRecordedPlays(m))return false;
  if(history==='played' && !m.playCount)return false;
  if(history==='review' && !needsReview(m))return false;
  if(history==='legacy' && !m.legacyPlayCount)return false;
  if(history==='absent' && (m.hasLegacyEntry || m.availability))return false;
  if(server==='present')return !!p?.installed;
  if(server==='absent')return p?.installed===false;
  if(server==='missing-mods')return !!p?.missingAddons?.length;
  if(server==='unknown')return !!p && p.missingAddons==null;
  if(server==='addons')return !!addonsPresent(p);
  if(server==='new')return !!p?.installed && !p.returnedAt && recent(p.addedAt,now);
  if(server==='returned')return !!p?.installed && recent(p.returnedAt,now);
  if(server==='missing')return p?.installed===false || !!p?.missingAddons?.length || !!p?.identityChanged;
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
  if(!p.installed)return 'Missing from server pack';
  if(p.identityChanged)return 'Scenario ID changed';
  if(p.missingAddons?.length)return p.missingAddons.length===1?'1 add-on missing':p.missingAddons.length+' add-ons missing';
  if(recent(p.returnedAt,now))return 'Returned '+new Date(p.returnedAt).toLocaleDateString();
  if(!p.returnedAt && recent(p.addedAt,now))return 'New on server '+new Date(p.addedAt).toLocaleDateString();
  return '';
}
