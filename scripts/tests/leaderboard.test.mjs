import {test} from 'node:test';
import assert from 'node:assert/strict';
import {catalog,changeOrder,findPlayers,presets,readLimits,readValue,searchFields,standings} from '../../dist/leaderboard-stats.mjs';
import {measurement,statCatalog,statGroups} from '../../dist/player-stats.mjs';

const record=(identity,kills,deaths)=>({
  identity,name:identity,sessions:5,coverage:{},endings:{conscious:4,unconscious:1,dead:3},
  totals:{kills:930,aiKills:400,playSeconds:5400,walkMetres:3600},service:{enemyPlayerKills:kills,enemyAIKills:0,
    matchDeaths:deaths,killAssists:3,aiKillAssists:1,friendlyPlayerKills:4,confirmedRevives:0},
  bests:{longestPlayerKillMetres:{value:318.2}},ratios:{players:kills,ai:0,deaths,playerDeaths:1,aiDeaths:0,missions:3}
});
const roster=[record('Zulu',7,3),record('Aegis',7,3),record('Bravo',7,5),record('Eagle',0,2),record('Comet',12,0),
  {...record('Δelta',undefined,0),service:{},ratios:{missions:0}}];
const {fields}=catalog(roster);
test('all profile measurements and preset columns are selectable, including future stats',()=>{
  assert.ok(fields.size>=140);
  for(const [, ...keys] of Object.values(presets))for(const key of keys)assert.ok(fields.has(key),key);
  for(const {rows} of statCatalog)for(const {key} of rows)assert.ok(fields.has(key),key);
  for(const group of statGroups(roster[0]))for(const row of group.rows)assert.ok(row.value);
  assert.equal(readValue(fields.get('enemyKills'),roster[0]),7);
  assert.equal(readValue(fields.get('enemyKills'),roster.at(-1)),null);
  assert.equal(readValue(fields.get('confirmedRevives'),roster[0]),0);
  assert.equal(readValue(fields.get('confirmedRevives'),roster.at(-1)),null);
  assert.equal(readValue(fields.get('survival'),roster[0]),0.625);
  assert.ok(searchFields(fields,'KD').some(d=>d.key==='playerKd'));
  assert.ok(searchFields(fields,'Longest kill').some(d=>d.key==='longestPlayerKillMetres'));
});
test('K/D uses paired deaths, separates AI and excludes double counting session kills',()=>{
  const p={...roster[0],ratios:{players:4,ai:11,deaths:4,playerDeaths:3,aiDeaths:0,missions:2}};
  assert.equal(measurement(p,'kd'),3.75);
  assert.equal(readValue(fields.get('playerKd'),p),1.33);
  assert.equal(readValue(fields.get('aiKd'),p),null);
  assert.equal(readValue(fields.get('kd'),roster[4]),null);
  assert.equal(readValue(fields.get('kd'),roster[3]),0);
  assert.equal(measurement(p,'pairedMissions'),2);
  const close=[record('A',8,3),record('B',267,100)];
  assert.deepEqual(standings(close,fields,[{key:'kd'}]).map(r=>r.rank),[1,1]);
});
test('multi-sort honors priorities, competitive ties, missing measurements and search across the ranked population',()=>{
  const first=changeOrder([],'enemyKills',false);
  const two=changeOrder(first,'matchDeaths',true);
  const reversed=changeOrder(two,'matchDeaths',true);
  assert.deepEqual(standings(roster,fields,two).map(r=>r.player.identity),['Comet','Bravo','Aegis','Zulu','Eagle','Δelta']);
  const result=standings(roster,fields,reversed);
  assert.deepEqual(result.map(r=>r.rank),[1,2,2,4,5,null]);
  assert.equal(findPlayers(result,'brAv')[0].rank,4);
  assert.equal(findPlayers(result,'Δel')[0].rank,null);
  const ascending=standings(roster,fields,changeOrder(first,'enemyKills',false));
  assert.equal(ascending[0].player.identity,'Eagle');
  assert.equal(ascending.at(-1).rank,null);
  assert.equal(standings(roster,fields,first,6).length,0);
  assert.equal(standings(roster,fields,changeOrder(two,'assists',true))[1].rank,2);
});
test('numeric filters compare hours, percentage and distance in the requested units',()=>{
  const limits=readLimits(new URLSearchParams('min0=1.5&min1=62.5&min2=300&max2=320&max3=0'),
    ['total.playSeconds','survival','longestKill','matchDeaths']);
  const order=[{key:'longestKill'}];
  assert.deepEqual(standings(roster,fields,order,1,limits).map(r=>r.player.identity),['Comet']);
  assert.equal(readLimits(new URLSearchParams('min0=4&max0=3&min1=NaN&max2=-1'),['kd','matchDeaths','sessions']).size,0);
});
test('named weapon, ammunition, faction, role and hit region breakdowns use recorded units',()=>{
  const p={...roster[0],weapons:[{weapon:'Rifle_M16.et',ai:3,players:2,rounds:105}],
    ammunition:[{projectile:'Projectile_M855.et',magazine:'Magazine_STANAG.et',rounds:89}],
    factions:[{faction:'US',seconds:720}],roles:[{name:'Medic',seconds:304,selections:2}],
    regions:{upperTorso:{dealt:6,received:1,damageReceived:21,kills:3},head:{dealt:1,received:0,deaths:1}}};
  const {fields,subjects}=catalog([p,roster[1]]);
  const match=term=>searchFields(fields,term).map(f=>readValue(f,p));
  assert.deepEqual(match('M16 rounds'),[105]);
  assert.deepEqual(match('M855'),[89]);
  assert.equal(readValue(fields.get(subjects.weapons.values().next().value.keys[0]),p),5);
  assert.deepEqual(match('medic selections'),[2]);
  assert.equal(readValue(fields.get('hits'),p),7);
  assert.equal(readValue(fields.get('region.upperTorso.kills'),p),3);
  assert.equal(readValue(fields.get('region.head.deaths'),p),1);
  assert.equal(readValue(fields.get('region.head.deaths'),roster[1]),null);
  assert.equal(readValue(fields.get('factions.US.seconds'),p),720);
});

test('long resource paths keep small, distinct, stable URL keys even with identical names',()=>{
  const path='Prefabs/Weapons/'+'Nested/'.repeat(30);
  const a={...roster[0],weapons:[{weapon:path+'One/Rifle_Example.et',rounds:19}]};
  const b={...roster[1],weapons:[{weapon:path+'Two/Rifle_Example.et',rounds:12}]};
  const together=catalog([a,b]),alone=catalog([b]);
  const [one,two]=[...together.subjects.weapons.keys()];
  assert.notEqual(one,two);
  assert.ok(one.length<45&&two.length<45);
  assert.ok(alone.subjects.weapons.has(two));
  assert.equal(readValue(together.fields.get(two+'.rounds'),b),12);
  assert.equal(readValue(together.fields.get(two+'.rounds'),a),null);
});

test('renamed prefabs, ammunition and equivalent roles aggregate without mutating source rows',()=>{
  const old='{123456789ABCDEF0}Old/Rifle_Scout.et',moved='{123456789abcdef0}New/Rifle_Scout.et';
  const other='{2222222222222222}New/Rifle_Scout.et';
  const p={...roster[0],weapons:[{weapon:old,rounds:47,players:2,ai:0},{weapon:moved,rounds:11,players:1,ai:2},{weapon:other,rounds:14}],
    ammunition:[{projectile:old,magazine:'Mag.et',rounds:41},{projectile:moved,magazine:'Mag.et',rounds:4}],
    roles:[{prefab:'US/Medic.et',name:'Medic',seconds:600,selections:3},{prefab:'UK/Medic.et',name:'Medic',seconds:180,selections:1}]};
  const {fields,subjects}=catalog([p]);
  assert.equal(subjects.weapons.size,2);
  const measure=(group,i)=>readValue(fields.get(group.values().next().value.keys[i]),p);
  assert.equal(measure(subjects.weapons,0),5);
  assert.equal(measure(subjects.weapons,3),58);
  assert.equal(subjects.ammunition.size,1);
  assert.equal(measure(subjects.ammunition,0),45);
  assert.equal(subjects.roles.size,1);
  assert.equal(measure(subjects.roles,0),780);
  assert.equal(measure(subjects.roles,1),4);
  assert.equal(p.weapons[0].rounds,47);
  assert.equal(p.roles[0].seconds,600);
});

test('deathless missions are separate from a surviving end state and respect percentage filters',()=>{
  const p={...roster[0],ratios:{deathless:2,missions:3}};
  assert.equal(readValue(fields.get('deathlessRate'),p),0.667);
  assert.equal(readValue(fields.get('survival'),p),0.625);
  assert.equal(readValue(fields.get('deathlessMissions'),p),2);
  assert.equal(readValue(fields.get('deathlessMissions'),roster.at(-1)),null);
  const limits=readLimits(new URLSearchParams('min0=66.7'),['deathlessRate']);
  assert.equal(standings([p],fields,[{key:'deathlessRate'}],1,limits).length,1);
});
