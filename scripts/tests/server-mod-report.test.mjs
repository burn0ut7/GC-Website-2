import test from 'node:test';
import assert from 'node:assert/strict';
import {inFilter, reportRows} from '../../dist/server-mod-report.mjs';

// This is the exact catalog and fragment used in Test-ServerModUpdater.ps1.
// Keep the original order, mixed case and leading zeroes.
const mods = [
  {id:'aBCDEF1234567890', version:'1.0.21'},
  {id:'0000000000000001', version:'4.5.6'},
  {id:'9999999999999999', version:'11.2'},
  {id:'FC5301BB118822AA', version:'2.3.4'},
  {id:'0000123456789ABC', version:'02.0.0'}
];
const fragment = '#mods=054afd0f0900d04b.cmurx';

test('the Windows report maps each status to the corresponding server addon', async () => {
  const rows = await reportRows(fragment, mods);
  const statuses = ['current', 'missing', 'update', 'repair', 'conflict'];
  assert.deepEqual(rows, mods.map((mod, i) => ({mod, status:statuses[i]})));
  const renamed = mods.map(mod => ({...mod, name:'New title', key:'new download'}));
  assert.deepEqual(await reportRows(fragment, renamed), renamed.map((mod, i) => ({mod, status:statuses[i]})));
});

test('changed server IDs, order, versions or count invalidate the whole report', async () => {
  for (const catalog of [
    [...mods].reverse(),
    [{...mods[0], id:mods[0].id.toUpperCase()}, ...mods.slice(1)],
    [{...mods[0], version:'1.0.22'}, ...mods.slice(1)],
    mods.slice(1),
    [...mods, {id:'0000000000000002', version:'1.0.0'}]
  ]) assert.equal(await reportRows(fragment, catalog), null);
});

test('missing, malformed, truncated and extended fragments yield no statuses', async () => {
  for (const input of [
    '', '#mods=', fragment.slice(1), fragment.slice(0, -1), fragment + 'm',
    fragment.replace('cmurx', 'cmur?'), fragment.replace('cmurx', 'CMURX'),
    fragment.replace('054afd0f', '054afg0f'), fragment + '&folder=private'
  ]) assert.equal(await reportRows(input, mods), null, input);
});

test('manual filters keep missing, changed and unchecked mods distinct', async () => {
  const rows = await reportRows(fragment, mods);
  const visible = filter => rows.filter(row => inFilter(row.status, filter)).map(row => row.status);
  assert.deepEqual(visible('missing'), ['missing']);
  assert.deepEqual(visible('changes'), ['update', 'repair', 'conflict']);
  assert.deepEqual(visible('all'), ['current', 'missing', 'update', 'repair', 'conflict']);
  assert.equal(inFilter(undefined, 'all'), true);
  assert.equal(inFilter(undefined, 'missing'), false);
  assert.equal(inFilter(undefined, 'changes'), false);
});
