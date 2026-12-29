const $=selector=>document.querySelector(selector);

const status=$('#status');

const defaults={timeZone:'local',clockFormat:'auto',videoVolume:25,reduceMotion:false};

let saved=null,me=null,busy=false,saveUnconfirmed=false;

function values(){return {timeZone:$('#timeZone').value,clockFormat:$('#clockFormat').value,videoVolume:saved?.videoVolume??25,reduceMotion:saved?.reduceMotion??false};}

function fill(value){for(const key of ['timeZone','clockFormat'])$('#'+key).value=value[key];}

function dirty(){return saved!==null&&(saveUnconfirmed||Object.entries(values()).some(([key,value])=>value!==saved[key]));}

function preferenceError(message){const target=$('#saveStatus');target.hidden=!message;target.textContent=message;}

function updateForm(){$('#resetSettings').disabled=busy||saved===null||donationPrivacyBusy||$('#donationPrivacyFields').disabled;}

function showName(){const name=saved?.displayName||me.name;$('#accountName').textContent=name;$('#initials').textContent=Array.from(name).slice(0,2).join('').toUpperCase();}

function showAvatar(url){
 const image=$('#discordAvatar'),initials=$('#initials');
 image.hidden=true;initials.hidden=!!url;
 if(!url){image.removeAttribute('src');return;}
 image.onload=()=>{image.hidden=false;initials.hidden=true;};
 image.onerror=()=>{image.hidden=true;initials.hidden=false;};
 image.src=url;
}

const loadedSections=new Set();
function showSection(){
 const section=['connections','roles','media'].includes(location.hash.slice(1))?location.hash.slice(1):'preferences';
 for(const name of ['preferences','connections','roles','media'])$('#'+name).hidden=name!==section;
 document.querySelectorAll('[data-section]').forEach(link=>{
  if(link.dataset.section===section)link.setAttribute('aria-current','page');
  else link.removeAttribute('aria-current');
 });
 if(location.hash==='#donations')$('#donations').scrollIntoView({block:'start'});
 if(me && section==='roles')loadRoles();
 if(section==='roles')return;
 if(!me || loadedSections.has(section))return;
 loadedSections.add(section);
 if(section==='connections')loadPatreon();
}

async function loadAccount(){

 $('#retryAccount').hidden=true;$('#authState').hidden=true;status.textContent='';

 try{

  const response=await fetch('/api/account/settings/profile',{cache:'no-store'});

  if(response.status===401){clearRoleCache();const configResponse=await fetch('/api/auth/status',{cache:'no-store'});if(!configResponse.ok)throw new Error('Sign-in is temporarily unavailable.');const config=await configResponse.json();status.textContent=!config.discordEnabled?'Discord sign-in has not been configured on this server yet.':!config.https?'Open the HTTPS version of this website to sign in.':'Sign in to manage your profile and preferences.';$('#signIn').hidden=!(config.discordEnabled&&config.https);$('#authState').hidden=false;return;}

  if(!response.ok)throw new Error('Your account could not be loaded. Try again.');

  me=await response.json();
  saved=me.settings;
  fill(saved);
  fillDonationPrivacy(me.donationPrivacy);
  $('#preferenceFields').disabled=false;
  $('#donationPrivacyFields').disabled=false;
  $('#discordId').textContent=me.discordId;
  $('#accountId').textContent=me.id;
  showName();showAvatar(me.avatarUrl);restoreRoles();updateForm();
  $('#authState').hidden=true;
  $('#profile').hidden=false;
  showSection();loadRoles();loadSteam();
  void import('./media-account.mjs').then(({mount})=>mount()).catch(()=>{$('#accountChannels').textContent='Media unavailable.';});
  fetch('/api/mission-launch/access',{cache:'no-store'}).then(r=>r.ok?r.json():null).then(access=>{
    if(access?.records){const sessions=$('#playedSessionsLink');sessions.href='/sessions?mine=true';sessions.hidden=false;}
  }).catch(()=>{});

 }catch(error){status.textContent=error.message;$('#authState').hidden=false;$('#retryAccount').hidden=false;}

}

async function csrf(){const response=await fetch('/api/auth/csrf',{cache:'no-store'});if(!response.ok)throw new Error('Your session expired. Reload to sign in.');return (await response.json()).token;}

async function savePreferences(){
 if(busy||!dirty())return;
 busy=true;updateForm();$('#retrySettings').hidden=true;
 try{
  while(dirty()){
   const submitted=values();
   const response=await fetch('/api/account/settings',{method:'PUT',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':await csrf()},body:JSON.stringify(submitted)});
   if(!response.ok){
    throw Error(response.status===401?'Your session expired. Reload to sign in.':'Couldn’t save your preferences.');
   }
   const result=await response.json();
   const edited=Object.entries(values()).some(([key,value])=>value!==submitted[key]);
   saveUnconfirmed=false;saved=result;if(!edited)fill(saved);showName();
  }
  preferenceError('');
 }catch(error){saveUnconfirmed=true;preferenceError(error.message);$('#retrySettings').hidden=false;}
 finally{busy=false;updateForm();}
}

$('#preferencesForm').addEventListener('change',savePreferences);
$('#preferencesForm').addEventListener('submit',event=>{event.preventDefault();savePreferences();});
$('#resetSettings').addEventListener('click',()=>{
 fill(defaults);savePreferences();
 if(donationPrivacy.anonymous||donationPrivacy.showAmount){$('#visibilityName').checked=true;saveDonationPrivacy();}
});
$('#retrySettings').addEventListener('click',savePreferences);
$('#retryAccount').addEventListener('click',loadAccount);

$('#signOut').addEventListener('click',async event=>{

 if(dirty()&&!confirm('Sign out and discard your unsaved changes?'))return;

 event.target.disabled=true;

 try{const response=await fetch('/auth/logout',{method:'POST',headers:{'X-CSRF-TOKEN':await csrf()}});if(!response.ok)throw new Error('Sign-out failed. Try again.');me=null;clearRoleCache();saved=null;location.replace('/');}

 catch(error){$('#sessionMessage').textContent=error.message;event.target.disabled=false;}

});

window.addEventListener('beforeunload',event=>{if(dirty()||busy||(donationPrivacy && donationPrivacyBusy)){event.preventDefault();event.returnValue='';}});

window.addEventListener('hashchange',showSection);

window.addEventListener('pageshow',event=>{if(event.persisted)location.reload();});




async function loadSteam(){

 $('#retrySteam').hidden=true;

 try {

  const response=await fetch('/api/account/steam',{cache:'no-store'});if(!response.ok)throw new Error('Could not load Steam connection.');

  const {enabled,connection}=await response.json();const linked=!!connection.steamId;

  const profileLink=$('#playerStatsLink');
  profileLink.hidden=connection.status!=='matched';
  if(!profileLink.hidden)profileLink.href='/players?identity='+encodeURIComponent(connection.armaIdentity);
  const sessions=$('#playedSessionsLink');
  if(sessions.getAttribute('href')!=='/sessions?mine=true'){
    sessions.hidden=profileLink.hidden;
    if(!sessions.hidden)sessions.href='/account/player?identity='+encodeURIComponent(connection.armaIdentity)+'#sessions';
  }
  $('#steamState').textContent=linked?'Connected':enabled?'Not connected':'Not configured';$('#steamState').classList.toggle('connected',linked);

  

  $('#linkSteam').hidden=linked;$('#linkSteam').disabled=!enabled;$('#unlinkSteam').hidden=!linked;$('#unlinkSteam').disabled=false;



  if(connection.status==='conflict')$('#steamMessage').textContent='Game identity conflict — contact a developer to review it.';

 }catch(error){$('#steamMessage').textContent=error.message;$('#retrySteam').hidden=false;$('#linkSteam').disabled=true;}

}

$('#retrySteam').addEventListener('click',()=>{
 $('#steamMessage').textContent='';
 loadSteam();
});

$('#linkSteam').addEventListener('click',async()=>{

 if(dirty()&&!confirm('Leave this page without saving your changes?'))return;

 $('#linkSteam').disabled=true;$('#steamMessage').textContent='';

 try {const response=await fetch('/api/account/steam/link',{method:'POST',headers:{'X-CSRF-TOKEN':await csrf()}});

 if(!response.ok)throw new Error('Could not start Steam linking. Use the configured website address and try again.');

 const data=await response.json();saved=null;location.assign(data.url);

 }catch(error){$('#steamMessage').textContent=error.message;$('#linkSteam').disabled=false;}

});

$('#unlinkSteam').addEventListener('click',async()=>{

 if(!confirm('Disconnect Steam? Your game history is kept, but will no longer be linked to this website account.'))return;

 $('#unlinkSteam').disabled=true;

 try{const response=await fetch('/api/account/steam',{method:'DELETE',headers:{'X-CSRF-TOKEN':await csrf()}});if(!response.ok)throw new Error('Could not disconnect Steam.');$('#steamMessage').textContent='';await loadSteam();}

 catch(error){$('#steamMessage').textContent=error.message;$('#unlinkSteam').disabled=false;}

});

const steamResult=new URLSearchParams(location.search).get('steam');

if(steamResult){$('#steamMessage').textContent=({conflict:'That Steam account is already linked, or this account already has a different Steam account. No connections were changed.',failed:'Steam could not be verified. Try linking again.'})[steamResult]||'';history.replaceState(null,'','/account.html#connections');}


const roleCacheKey='gc.accountRoles.v1';
let loadingRoles=false, renderedRoles='';
function clearRoleCache(){
 try{sessionStorage.removeItem(roleCacheKey);}catch{}
 renderedRoles='';$('#accountRole').textContent='';$('#roleChange').textContent='';$('#roleList').replaceChildren();
}
function restoreRoles(){
 try{
  const cache=JSON.parse(sessionStorage.getItem(roleCacheKey));
  if(cache?.accountId===me.id && cache.discordId===me.discordId && Date.now()-cache.time<3600000)
   renderRoles(cache.snapshot);
  else clearRoleCache();
 }catch{clearRoleCache();}
}
function renderRoles(data){
 const list=$('#roleList');
  const signature=JSON.stringify([data.status,data.roles,data.changedAt]);
  if(signature===renderedRoles)return;
  renderedRoles=signature;
  $('#accountRole').textContent=data.roles[0]?.name||'';
  $('#roleChange').textContent=data.changedAt?'Last observed change: '+new Date(data.changedAt).toLocaleString():'';
  list.replaceChildren();
  if(data.status==='not_member'||!data.roles.length){list.textContent=data.status==='not_member'?'You are not a member of our Discord server.':'No assigned roles.';return;}
  for(const role of data.roles){
   const row=document.createElement('article');row.className='account-role';
   const title=document.createElement('h3');const dot=document.createElement('span');dot.className='role-dot';dot.setAttribute('aria-hidden','true');
   if(Number.isInteger(role.color)&&role.color>0&&role.color<=0xffffff)dot.style.backgroundColor='#'+role.color.toString(16).padStart(6,'0');
   title.append(dot,document.createTextNode(role.name));
   row.append(title);
   if(role.access.length){
    const access=document.createElement('p');access.textContent=role.access.join(' · ');row.append(access);
   }
   list.append(row);
  }
}
async function loadRoles(){
 if(loadingRoles||document.hidden||!me)return;
 loadingRoles=true;
 const account=me;
 try{
  const response=await fetch('/api/account/roles',{cache:'no-store'});
  if(account!==me)return;
  if(response.status===401||response.status===403)clearRoleCache();
  if(!response.ok)throw Error('Could not load your roles. Try again.');
  const data=await response.json();
  if(account!==me)return;
  if(data.status!=='ok' && data.status!=='not_member')throw Error(data.detail||'Discord roles are temporarily unavailable.');
  if(data.displayName && saved){saved.displayName=data.displayName;showName();}
  const snapshot={status:data.status,roles:data.roles,changedAt:data.changedAt};
  renderRoles(snapshot);
  try{sessionStorage.setItem(roleCacheKey,JSON.stringify({accountId:me.id,discordId:me.discordId,time:Date.now(),snapshot}));}catch{}
  $('#roleError').hidden=true;$('#retryRoles').hidden=true;
 }catch(error){
  if(account===me){$('#roleError').textContent=error.message;$('#roleError').hidden=false;$('#retryRoles').hidden=false;}
 }finally{loadingRoles=false;}
}
setInterval(loadRoles,20000);
document.addEventListener('visibilitychange',loadRoles);
$('#retryRoles').addEventListener('click',loadRoles);

async function loadPatreon(){
 $('#retryPatreon').hidden=true;
 try{
  const response=await fetch('/api/account/patreon',{cache:'no-store'});if(!response.ok)throw Error('Could not load Patreon connection.');
  const {enabled,connection,missingSettings}=await response.json();
  if(!enabled && !connection.connected && missingSettings?.length)
   $('#patreonMessage').textContent="Check the server Patreon settings: "+missingSettings.join(", ")+".";
  $('#patreonState').textContent=connection.connected?'Connected':enabled?'Not connected':'Not configured';
  $('#patreonState').classList.toggle('connected',connection.connected);
  $('#linkPatreon').hidden=connection.connected;$('#linkPatreon').disabled=!enabled;
  $('#unlinkPatreon').hidden=!connection.connected;$('#unlinkPatreon').disabled=false;
  $('#patreonSupport').textContent=connection.connected?({supporting:'Active supporter',not_supporting:'Not currently supporting',payment_issue:'Payment issue',unverified:'Support status unavailable'})[connection.supportStatus]||'Support status unavailable':'';
 }catch(error){$('#patreonMessage').textContent=error.message;$('#retryPatreon').hidden=false;$('#linkPatreon').disabled=true;}
}
$('#retryPatreon').addEventListener('click',()=>{
 $('#patreonMessage').textContent='';
 loadPatreon();
});
$('#linkPatreon').addEventListener('click',async()=>{
 if(dirty()&&!confirm('Leave this page without saving your changes?'))return;
 $('#linkPatreon').disabled=true;$('#patreonMessage').textContent='';
 try{const response=await fetch('/api/account/patreon/link',{method:'POST',headers:{'X-CSRF-TOKEN':await csrf()}});if(!response.ok)throw Error('Could not start Patreon linking. Try again.');const data=await response.json();saved=null;location.assign(data.url);}
 catch(error){$('#patreonMessage').textContent=error.message;$('#linkPatreon').disabled=false;}
});
$('#unlinkPatreon').addEventListener('click',async()=>{
 if(!confirm('Disconnect Patreon from this account? This does not cancel your Patreon membership.'))return;
 $('#unlinkPatreon').disabled=true;
 try{const response=await fetch('/api/account/patreon',{method:'DELETE',headers:{'X-CSRF-TOKEN':await csrf()}});if(!response.ok)throw Error('Could not disconnect Patreon.');$('#patreonMessage').textContent='';await loadPatreon();}
 catch(error){$('#patreonMessage').textContent=error.message;$('#unlinkPatreon').disabled=false;}
});
const patreonResult=new URLSearchParams(location.search).get('patreon');
if(patreonResult){$('#patreonMessage').textContent=({conflict:'This Patreon account is already linked, or you already have a different Patreon connection.',failed:'Could not verify Patreon. Try again.'})[patreonResult]||'';history.replaceState(null,'','/account.html#connections');}

let donationPrivacy=null,donationPrivacyBusy=false;
function fillDonationPrivacy(value){
 donationPrivacy=value;
 $(value.anonymous?'#visibilityAnonymous':value.showAmount?'#visibilityAmount':'#visibilityName').checked=true;
}
function donationNotice(message){const status=$('#donationPrivacyStatus');status.textContent=message;status.hidden=!message;}
async function readDonationPrivacy(response){
 if(!response.ok)throw Error('Request failed');
 const value=await response.json();
 if(typeof value?.anonymous!=='boolean'||typeof value?.showAmount!=='boolean')throw Error('Invalid settings');
 return value;
}
async function saveDonationPrivacy(){
 if(donationPrivacyBusy||!donationPrivacy)return;
 const value={anonymous:$('#visibilityAnonymous').checked,showAmount:$('#visibilityAmount').checked};
 donationPrivacyBusy=true;$('#donationPrivacyFields').disabled=true;updateForm();donationNotice('');
 try{
  const response=await fetch('/api/account/donations',{method:'PUT',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':await csrf()},body:JSON.stringify(value)});
  fillDonationPrivacy(await readDonationPrivacy(response));$('#donationPrivacyFields').disabled=false;donationNotice('');
 }catch{
  // A lost response may follow a successful write. Read the saved state before re-enabling controls.
  try{fillDonationPrivacy(await readDonationPrivacy(await fetch('/api/account/donations',{cache:'no-store'})));$('#donationPrivacyFields').disabled=false;donationNotice(donationPrivacy.anonymous===value.anonymous&&donationPrivacy.showAmount===value.showAmount?'':'Couldn’t save. Try again.');}
  catch{fillDonationPrivacy(donationPrivacy);donationNotice('Couldn’t confirm the change. Refresh to check.');}
 }finally{donationPrivacyBusy=false;updateForm();}
}
$('#donationPrivacyFields').addEventListener('change',saveDonationPrivacy);

loadAccount();
