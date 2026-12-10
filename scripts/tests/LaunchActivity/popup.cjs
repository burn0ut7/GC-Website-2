const fs=require('fs'),vm=require('vm'),assert=require('assert/strict');
const [html,js]=process.argv.slice(2).map(path=>fs.readFileSync(path,'utf8'));
assert.ok(html.indexOf('id="serverUpdate"')>0 && html.indexOf('id="serverUpdate"')<html.indexOf('id="launchLog"'));
const nodes={},node=(tag,text)=>({tag,textContent:text,children:[],dataset:{},hidden:true,append(...items){this.children.push(...items)},get childElementCount(){return this.children.length},get lastElementChild(){return {remove:()=>this.children.pop()}}});
const $=id=>nodes[id]??=node(id,'');
const ctx=vm.createContext({$,node,requestId:'x',api:'mock',access:{local:true},sessionStorage:{removeItem(){}},trackLaunch(){},setTimeout(){},requestKey:'key',fetch:async()=>({ok:true,json:async()=>ctx.report})});
vm.runInContext(js.slice(js.indexOf('const states={queued:'),js.indexOf("$('loadMission').onclick=")),ctx);
async function check(report,match,value){
 ctx.report={status:'running',...report};
 await ctx.monitor();
 assert.equal($('serverUpdate').hidden,!match);
 if(match)assert.match($('serverUpdateLabel').textContent,match);
 assert.equal($('serverUpdateProgress').hidden,value==null);
 if(value!=null)assert.equal($('serverUpdateProgress').value,value);
}
(async()=>{
 await check({status:'queued'},null);
 await check({startupRequestedAt:new Date()},/Waiting/);
 await check({serverUpdate:{state:'checking'}},/Checking/);
 await check({serverUpdate:{state:'updating',percent:48}},/Updating.*48%/,48);
 await check({serverUpdate:{state:'verifying',percent:100}},/Verifying.*100%/,100);
 await check({serverUpdate:{state:'current'},activity:['Loading the world.']},/Up to date/);
 await check({activity:['Arma Reforger Server is up to date.']},/Up to date/);
 assert.equal($('launchLog').children.length,0);
 await check({status:'completed',serverUpdate:{state:'updated'}},/Updated|installed/);
 await check({status:'failed',serverUpdate:{state:'failed'}},/failed/);
 await check({status:'failed',serverUpdate:{state:'checking'}},/not confirmed/);
 ctx.showServerUpdate(null);assert.ok($('serverUpdate').hidden);
 console.log('Passed popup states, progress, legacy history, failure and reset tests.');
})();
