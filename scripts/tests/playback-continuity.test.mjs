import test from "node:test";
import assert from "node:assert/strict";
import { actorAt, buildModel } from "../../dist/playback-model.mjs";
import { recordingBatches } from "../../dist/playback-loader.mjs";

function positionAt(time, data={}, sequence=2, type="state", end=5000) {
  const model=buildModel([
    {sequence:1,type:"spawn",timeMs:0,data:{entity:"a",kind:"ai",position:[0,0,0]}},
    {sequence,type,timeMs:end,data:{entity:"a",position:[10,0,0],...data}}
  ]);
  return actorAt(model,model.actors.get("a"),time).position[0];
}

test("motion begins at the last unchanged observation, including short pauses",()=>{
  assert.equal(positionAt(4700,{previousSampleMs:4800}),0);
  assert.equal(positionAt(4900,{previousSampleMs:4800}),5);
  assert.equal(positionAt(400,{previousSampleMs:600},2,"state",800),0);
  assert.equal(positionAt(700,{previousSampleMs:600},2,"state",800),5);
  assert.equal(positionAt(400,{},2,"state",800),5);
});

test("never interpolate through missing records, stale observations, death or teleport",()=>{
  const recent={previousSampleMs:4800};
  assert.equal(positionAt(4900,recent,3),0);
  assert.equal(positionAt(4900,recent,2,"death"),0);
  assert.equal(positionAt(4900,{...recent,discontinuity:true}),0);
  for(const previousSampleMs of [undefined,3000,5100,NaN]) assert.equal(positionAt(4900,{previousSampleMs}),0);
});

const info={revisions:[0,1,2,3,4,5],validatedBatches:6,recordCount:6,fromMs:0,untilMs:600};
const row=i=>({sequence:i+1,timeMs:i*100});
test("slow revisions do not block earlier data or permit out-of-order playback",async()=>{
  const pending=[];
  const stream=recordingBatches(info,"",()=>new Promise(resolve=>pending.push(resolve)),new AbortController().signal);
  const first=stream.next();
  assert.equal(pending.length,4);
  pending[2]([row(2)]);
  pending[0]([row(0)]);
  assert.deepEqual((await first).value.rows,[row(0)]);
  assert.equal(pending.length,5);
  pending[1]([row(1)]);
  assert.deepEqual((await stream.next()).value.rows,[row(1),row(2)]);
  for(const i of [5,4,3])pending[i]([row(i)]);
  assert.deepEqual((await stream.next()).value,{rows:[row(3),row(4),row(5)],until:600,count:6,complete:true});
});

test("reject duplicate manifests and mismatched totals, preserve revision holes",async()=>{
  async function collect(revisions,count){
    const seen=[];
    for await (const part of recordingBatches({...info,revisions,validatedBatches:revisions.length,recordCount:count},"",
      async url=>[row(Number(url.split("/").pop()))],new AbortController().signal))seen.push(...part.rows);
    return seen;
  }
  assert.deepEqual(await collect([0,2],2),[row(0),row(2)]);
  await assert.rejects(collect([0,0],2),/batch list/);
  await assert.rejects(collect([0,1],3),/count changed/);
});
