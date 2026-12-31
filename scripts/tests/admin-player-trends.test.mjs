import {test} from 'node:test';
import assert from 'node:assert/strict';
import {playerTrends,playerBuckets,bucketPlayers,platformBreakdown,platformSegments} from '../../dist/admin-player-trends.mjs';
import {playerPath,readingAt,ticks,playerWindow,fitWindow} from '../../dist/admin-player-timeline.mjs';
const day=86400,until=2000000000;
const weekStart=playerBuckets(7,until)[0].start;

test('returning players and first timers count once per interval, including boundary sessions',()=>{
  const report=playerTrends([
    {first_seen:until-30*day,appearances:[until-day,until],sessions:2},
    {first_seen:weekStart,appearances:[weekStart,weekStart+20,until],sessions:3},
    {first_seen:until-1,appearances:[until-1],sessions:1}
  ],7,until);
  assert.equal(report.fresh,2);
  assert.equal(report.repeat,2);
  assert.equal(report.returning,1);
  assert.equal(report.bins.length,7);
  assert.equal(report.bins[0].active,1);
  assert.equal(report.bins[0].first,1);
  assert.equal(report.bins[6].active,3);
  assert.equal(report.bins[6].first,1);
  assert.deepEqual(report.rows[1].activity,[0,6]);
});
test('short, long and empty ranges include quiet intervals',()=>{
  for(const [period,count] of [[1,12],[7,7],[30,30],[90,15]]){
    const report=playerTrends([],period,until);
    assert.equal(report.bins.length,count);
    assert.ok(report.bins.every(b=>b.active===0 && b.first===0));
    const end=report.bins.at(-1).end;
    if(period===1)assert.equal(end,until);
    else {
      assert.ok(end>until&&end<=until+25*3600);
      assert.equal(new Date(end*1000).getHours(),0);
    }
  }
});

test('platform breakdown counts consoles once and never guesses missing or unrecognised identities',()=>{
  const players=['steam','xbox','psn','linux',null].map((platform,identity)=>({platform,identity}));
  const consoles=platformBreakdown(players,'console');
  assert.deepEqual(consoles.counts,{'':5,steam:1,console:2,xbox:1,psn:1,unknown:2});
  assert.deepEqual(consoles.rows.map(r=>r.identity),[1,2]);
  assert.equal(platformBreakdown(players,'unknown').rows.length,2);
  assert.equal(platformBreakdown(players,'__proto__').rows.length,5);
});

test('a midnight handoff, touching role claims and missing timings do not duplicate players',()=>{
  const middle=playerBuckets(7,until)[3].start;
  const left={first_seen:middle-200,sessions:1,periods:[[['A',middle-200,middle]]]};
  const overnight={first_seen:middle-100,sessions:1,periods:[[['A',middle-100,middle+60],['A',middle+60,middle+90]]]};
  const next={first_seen:middle,sessions:1,periods:[[['A',middle,middle]]]};
  const report=playerTrends([left,overnight,next],7,until);
  assert.deepEqual(report.rows.map(r=>r.activity),[[2],[2,3],[3]]);
  assert.equal(report.bins[2].active,2);
  assert.equal(report.bins[3].active,2);
  assert.equal(report.bins[3].first,1);
  assert.deepEqual(platformSegments(report.rows,'A',middle,middle+300),[{from:middle,until:middle+90,players:1}]);
});

test('the chart uses true local midnights and local tick spacing on both DST transitions',()=>{
  const previous=process.env.TZ;
  try{
    process.env.TZ='America/New_York';
    for(const [month,d,hours] of [[2,8,23],[10,1,25]]){
      const day=playerBuckets(7,new Date(2026,month,d,16).getTime()/1000).at(-1);
      assert.equal(day.end-day.start,hours*3600);
      const labels=ticks(day);
      assert.equal(labels[0].at,day.start);
      assert.equal(labels.at(-1).at,day.end);
      assert.equal(labels[1].at-labels[0].at,(hours-20)*3600);
      assert.equal(new Date(labels[1].at*1000).getHours(),4);
    }
  }finally{if(previous===undefined)delete process.env.TZ;else process.env.TZ=previous;}
});

test('sampling is half-open, clips to the day, and never fills a gap with zero',()=>{
  const segments=[{from:5,until:13,players:2},{from:13,until:15,players:0},{from:19,until:30,players:1}];
  const missions=[{name:'A',start:2,end:15},{name:'B',start:15,end:23}];
  const report={missions,segments};
  assert.deepEqual(readingAt(report,13),{mission:missions[0],players:0});
  assert.deepEqual(readingAt(report,15),{mission:missions[1],players:null});
  assert.deepEqual(readingAt(report,23),{mission:null,players:1});
  const {line,fill}=playerPath(segments,10,20,2,false);
  assert.equal(line,'M0 8H300V176H500M900 92H1000');
  assert.equal(fill.match(/Z/g).length,2);
  assert.equal(playerPath([],0,10,2).line,'');
});

test('a platform line counts distinct players without guessing identities, doubling overlaps or mixing hosts',()=>{
  const rows=[{periods:[['A',2,10],['A',4,7],['B',0,100],['A',8,14]]},{periods:[['A',6,13],['A',18,18]]}];
  assert.deepEqual(platformSegments(rows,'A',4,19),[
    {from:4,until:6,players:1},{from:6,until:13,players:2},{from:13,until:14,players:1}
  ]);
  assert.deepEqual(platformSegments(rows,'C',1,30),[]);
});

test('the day roster clips overnight sessions and counts overlapping recorded time only once',()=>{
  const at=playerBuckets(7,until)[2].start;
  const trend=playerTrends([{first_seen:at-1,sessions:4,seconds:40000,periods:[
    [['A',at-10,at+120],['A',at+130,at+150]],[['B',at+40,at+90]],
    [['A',at+86400,at+86405]],[['A',at-400,at]]
  ]},{first_seen:at,periods:[[['A',at,at]]]}],7,until);
  const [one,two]=bucketPlayers(trend,2);
  assert.deepEqual([one.sessions,one.seconds,one.first_seen,one.last_seen,one.isNew],[2,140,at,at+150,false]);
  assert.deepEqual([two.sessions,two.seconds,two.isNew],[1,null,true]);
  assert.equal(trend.rows[0].seconds,40000);
});

test('smooth curves pin the real peak, never overshoot and never join gaps or change the data',()=>{
  const segments=[{from:0,until:89,players:2},{from:89,until:90,players:8},{from:90,until:100,players:3},
    {from:500,until:670,players:0},{from:670,until:1000,players:2}];
  const saved=structuredClone(segments);
  const {line,fill}=playerPath(segments,0,1000,8);
  assert.deepEqual(segments,saved);
  assert.doesNotMatch(line,/NaN|Infinity/);
  assert.equal(fill.match(/Z/g).length,2);
  assert.ok(line.includes(' 89 8C') && line.includes(' 100 113M500 176'));
  for(const part of line.slice(1).split('M')){
    const [first,...pieces]=part.split('C');
    let [x,y]=first.split(' ').map(Number);
    for(const piece of pieces){
      const [a,b,c,d,u,v]=piece.split(' ').map(Number);
      assert.ok(x<=a&&a<=c&&c<=u);
      assert.ok(v>=8&&v<=176);
      for(const height of [b,d])assert.ok(height>=Math.min(y,v)&&height<=Math.max(y,v));
      x=u;y=v;
    }
  }
  const split=[{from:0,until:40,players:2},{from:40,until:89,players:2},...segments.slice(1)];
  assert.equal(playerPath(split,0,1000,8).line,line);
});

test('peak focus keeps the evening games together and leaves isolated tests in the overview',()=>{
  const range={start:0,end:86400},peak={from:59000,until:60300,players:22};
  const segments=[{from:400,until:7000,players:2},{from:38500,until:38700,players:1},
    {from:54500,until:58800,players:14},peak,{from:61500,until:69000,players:12}];
  const focused=playerWindow(range,segments,[{start:54400,end:59000},{start:61000,end:69300}],peak);
  assert.ok(focused.start>50000&&focused.start<54400);
  assert.ok(focused.end>69300&&focused.end<73000);
  assert.deepEqual(playerWindow(range,[],[],null),range);
  assert.deepEqual(fitWindow(range,60000,2400,.25),{start:59400,end:61800});
  assert.deepEqual(fitWindow(range,2,5),{start:0,end:600});
  assert.deepEqual(fitWindow(range,86400,90000),range);
});
