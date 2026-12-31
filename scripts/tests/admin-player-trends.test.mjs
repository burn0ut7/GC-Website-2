import {test} from 'node:test';
import assert from 'node:assert/strict';
import {playerTrends,platformBreakdown} from '../../dist/admin-player-trends.mjs';
const day=86400,until=2000000000;

test('returning players and first timers count once per interval, including boundary sessions',()=>{
  const report=playerTrends([
    {first_seen:until-30*day,appearances:[until-day,until],sessions:2},
    {first_seen:until-7*day,appearances:[until-7*day,until-7*day+20,until],sessions:3},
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
    assert.equal(report.bins.at(-1).end,until);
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
