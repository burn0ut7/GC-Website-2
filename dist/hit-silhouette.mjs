import {svg} from './admin-ui.mjs';
import {regionName} from './hit-locations.mjs';

// Front view. Mirror the subject's limbs, keeping anatomical left on the viewer's right.
const head='M89 24Q90 4 110 4T131 24L134 27V30H130V37Q130 41 126 41L123 49L116 55H104L97 49L94 41Q90 41 90 37V30H86V27Z';
const chest='M96 52L103 58H117L124 52V56Q125 59 135 62L157 69Q149 84 155 106L150 121L146 140H74L70 121L65 106Q71 84 63 69L85 62Q95 59 96 56Z';
const waist='M74 143H146L147 160Q149 169 152 178L155 197L132 201L114 208H106L88 201L65 197L68 178Q71 169 73 160Z';
const arm='M60 70Q44 72 41 90L38 105Q33 114 32 126L29 143Q22 152 20 166L15 199L10 211Q8 217 10 227L15 235Q17 238 21 237L24 234L21 221L24 216L27 225Q31 227 31 223L29 206L30 200L42 173Q47 163 47 153Q57 136 59 120L62 107Q68 86 60 70Z';
const leg='M65 200L88 204L108 211L105 234Q103 262 95 286L94 307Q96 319 91 338L82 379L81 402L79 416Q78 419 74 419H39V414Q40 410 48 405L57 394L56 379L54 346Q52 331 57 309L58 289L58 260Q56 229 65 200Z';

export const regions=[
  ['head',head],['upperTorso',chest],['lowerTorso',waist],
  ['leftArm',arm,true],['rightArm',arm],['leftLeg',leg,true],['rightLeg',leg]
].map(([key,d,mirror])=>[key,regionName(key),d,mirror]);

export function silhouetteRegion(index,fill,title){
  const [key,,d,mirror]=regions[index];
  const path=svg('path',{'data-region':key,d,fill});
  if(mirror)path.setAttribute('transform','translate(220,0) scale(-1,1)');
  const description=svg('title');description.textContent=title;
  path.append(description);
  return path;
}
