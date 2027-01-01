const names={head:'Head',upperTorso:'Upper torso',lowerTorso:'Lower torso',leftArm:'Left arm',
  rightArm:'Right arm',leftLeg:'Left leg',rightLeg:'Right leg'};

export const regionKeys=Object.keys(names);
export const regionName=key=>Object.hasOwn(names,key)?names[key]:null;

// Playback and session sequences have different origins. Only the recorded
// session reference can associate a playback event with a credited impact.
export function eventLocation(event,locations){
  const replay=event.data?.sessionEventSequence!=null;
  const sequence=replay?event.data.sessionEventSequence:event.sequence;
  if(!['damage','kill','teamKill','aiKill','death'].includes(event.type))return null;
  if(event.type==='damage'&&!replay&&event.damageType===3&&event.reportedDamage>0)
    return regionName(event.hitRegion);
  if(event.data&&!replay)return null;
  return Number.isSafeInteger(sequence)&&sequence>0?regionName(locations?.[sequence]):null;
}

export function withLocation(label,event,locations){
  const value=eventLocation(event,locations);
  return value?label+' · '+value:label;
}
