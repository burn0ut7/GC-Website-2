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

test("negotiated groups leave the opening batch independent and stop at manifest holes",async()=>{
  const revisions = [1,2,3,4,5,6,7,8,10,11,12,14];
  const calls = [], pieces = [];
  async function get(url) {
    calls.push(url);
    const [rev,count="1"] = url.slice("/batches/".length).split("?count=");
    return Array.from({length:+count}, (_,i) => row(+rev+i));
  }
  for await (const part of recordingBatches({...info, revisions, validatedBatches:revisions.length,
    recordCount:revisions.length,batchSpan:99},"",get,new AbortController().signal)) pieces.push(part);
  assert.deepEqual(calls,["/batches/1","/batches/2?count=6","/batches/8","/batches/10?count=3","/batches/14"]);
  assert.deepEqual(pieces[0].rows,[row(1)]);
  assert.deepEqual(pieces.flatMap(p=>p.rows),revisions.map(row));
  assert.equal(pieces.at(-1).complete,true);
});

test("a large group splits in order and a missing batch still stops playback",async()=>{
  const calls = [];
  async function collect(fail) {
    const seen = [];
    async function get(url) {
      calls.push(url);
      const [rev,count="1"] = url.slice("/batches/".length).split("?count=");
      if (+count>2) throw Object.assign(new Error("large"),{status:413});
      if (fail && +rev===3) throw Object.assign(new Error("missing"),{status:404});
      return Array.from({length:+count},(_,i)=>row(+rev+i));
    }
    for await (const part of recordingBatches({...info,batchSpan:6},"",get,new AbortController().signal)) seen.push(...part.rows);
    return seen;
  }
  assert.deepEqual(await collect(false),info.revisions.map(row));
  assert.deepEqual(calls,["/batches/0","/batches/1?count=5","/batches/1?count=2","/batches/3?count=3","/batches/3","/batches/4?count=2"]);
  await assert.rejects(collect(true),/missing/);
});

test("switching recordings cancels grouped reads before any further work",async()=>{
  const controller = new AbortController();
  const stream = recordingBatches({...info,batchSpan:6},"",async url=>{
    if(url.includes("?count=")){
      controller.abort();
      throw Object.assign(new Error("large"),{status:413});
    }
    return [row(0)];
  },controller.signal);
  await assert.rejects(stream.next(), {name:"AbortError"});
});
