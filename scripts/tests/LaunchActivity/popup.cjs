const fs=require('fs'),vm=require('vm'),assert=require('assert/strict');
const [html,js,replay]=process.argv.slice(2).map(path=>fs.readFileSync(path,'utf8'));
assert.ok(html.includes('id="launchLog"'));
const nodes={};
function node(tag,text){
 return {tag,textContent:text,children:[],dataset:{},setAttribute(k,v){this[k]=v},
  append(...items){this.children.push(...items)},
  insertBefore(item,next){
   if(item.remove)item.remove();
   this.children.splice(next?this.children.indexOf(next):this.children.length,0,item);
   item.remove=()=>this.children.splice(this.children.indexOf(item),1);
  }};
}
const $=id=>nodes[id]??=node(id,'');
const ctx=vm.createContext({$,node,describeLaunch:s=>s,readMods:null,requestId:'x',api:'mock',access:{local:true},sessionStorage:{removeItem(){}},trackLaunch(){},setTimeout(){},requestKey:'key',fetch:async()=>({ok:true,json:async()=>ctx.report})});
vm.runInContext(js.slice(js.indexOf('const states={queued:'),js.indexOf("$('loadMission').onclick=")),ctx);
const rows=$('launchLog').children;
const row=key=>rows.find(item=>item.dataset.key===key);
const value=key=>row(key).children[1].textContent;
const keys=['plan','update','start','mods','world','online','confirm'];
(async()=>{
 ctx.showLaunchSteps({status:'queued'});
 assert.deepEqual(rows.map(item=>item.dataset.key),keys);
 const fixed=rows.map(item=>[item,item.children[0].textContent]);
 assert.ok(keys.every(key=>value(key)==='Pending'));
 async function check(report){
  ctx.report={status:'running',...report};
  await ctx.monitor();
  assert.doesNotMatch($('launchStatus').textContent,/Reconnecting/);
  fixed.forEach(([item,title],i)=>{
   assert.equal(row(keys[i]),item);
   assert.equal(item.children[0].textContent,title);
  });
  assert.equal(rows.length,keys.length+(report.startup?.mods.length || 0));
 }
 await check({serverUpdate:{state:'checking'}});
 assert.equal(value('update'),'Checking');
 for(const state of ['updating','verifying']){
  await check({serverUpdate:{state,percent:48}});
  assert.equal(value('update'),'48%');
  assert.equal(row('update').children[2].value,48);
 }
 await check({activity:['Arma Reforger Server is up to date.']});
 assert.equal(value('update'),'Complete');
 assert.ok(row('update').children[2].hidden);
 const mods=[{name:'Belleau Wood',percent:97,receivedMB:1185,totalMB:1210}];
 const progress=(phase,status='running')=>check({startup:{phase,mods,downloadSpeed:'5273.66 KB/s'},status,serverUpdate:{state:'current'}});
 await progress('Downloading');
 const first=row('mod/Belleau Wood');
 assert.equal(first.children[2].value,97);
 assert.match(first.children[3].textContent,/1185 \/ 1210 MB.*5.2 MB\/s.*~5s left/);
 for(let i=0;i<6;i++)mods.push({name:'Next '+i,percent:0});
 await progress('Downloading');
 assert.equal(first,rows[4]);
 assert.equal(first.children[2].hidden,true);
 assert.equal(value('mod/Next 5'),'0%');
 assert.doesNotMatch(row('mod/Next 5').children[3].textContent,/left/);
 let reviewed=null;
 ctx.readMods={review:detail=>reviewed=detail};
 await progress('Downloading','failed');
 assert.equal($('reviewMods').hidden,false);
 ctx.trackingLaunch=false;ctx.eventId=null;
 $('reviewMods').onclick();
 assert.equal($('launchMods').hidden,false);
 assert.equal($('reviewMods').hidden,true);
 assert.equal(ctx.requestId,null);
 assert.ok(reviewed);
 ctx.readMods=null;
 assert.equal(row('mod/Next 5').children[2].hidden,true);
 await progress('ModsReady');
 assert.equal(value('mod/Belleau Wood'),'Complete');
 assert.equal(value('world'),'Loading');
 await progress('WorldLoaded');
 assert.equal(value('world'),'Complete');
 await progress('Online');
 assert.equal(value('online'),'Complete');
 assert.equal(value('confirm'),'Waiting');
 await progress('Acknowledged','completed');
 assert.ok(rows.every(item=>item.children[1].textContent==='Complete'));
 mods.length=0;
 await progress('ModsReady');
 assert.equal(value('mods'),'Complete');
 await check({status:'failed',serverUpdate:{state:'failed'}});
 assert.equal(value('update'),'Failed');
 assert.equal(value('world'),'Pending');
 if(replay){
  let launches=0,rates=0;
  for(const line of replay.trim().split(/\r?\n/)){
   const report=JSON.parse(line);
   if(report.serverUpdate)continue;
   await check(report);
   if(report.startup.downloadSpeed){
    const [,label,bar,info]=row('mod/'+report.startup.activeMod).children;
    assert.equal(label.textContent,bar.value+'%');
    assert.match(info.textContent,/B\/s/);
    rates++;
   }
   if(report.startup.phase==='Acknowledged'){
    assert.equal(value('confirm'),'Verifying');
    await check({...report,status:'completed'});
    assert.ok(rows.every(item=>item.children[1].textContent==='Complete'));
    launches++;
   }
  }
  assert.ok(launches && rates);
  console.log({launches,rates});
 }
 console.log('Passed fixed checklist, stable rows, transfers, failure and completion tests.');
})();
