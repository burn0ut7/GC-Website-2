(()=>{
 const $=s=>document.querySelector(s),money=c=>new Intl.NumberFormat('en-US',{style:'currency',currency:'USD',maximumFractionDigits:2}).format(c/100);
 function sinceLabel(value){if(!value)return 'Active supporter';const since=new Date(value),now=new Date();if(!Number.isFinite(since.getTime()))return 'Active supporter';let months=(now.getUTCFullYear()-since.getUTCFullYear())*12+now.getUTCMonth()-since.getUTCMonth();if(now.getUTCDate()<since.getUTCDate())months--;return months<1?'Supporting for less than a month':`Supporting for ${months} ${months===1?'month':'months'}`;}
 function donorRow(d,showAmounts){const row=document.createElement('tr');const avatar=document.createElement('span');avatar.className='donor-avatar';avatar.setAttribute('aria-hidden','true');avatar.textContent=d.name.slice(0,2).toUpperCase();if(d.avatarUrl){const img=document.createElement('img');img.src=d.avatarUrl;img.alt='';img.loading='lazy';img.referrerPolicy='no-referrer';img.addEventListener('error',()=>{avatar.textContent=d.name.slice(0,2).toUpperCase();});avatar.replaceChildren(img);}const details=document.createElement('div');details.className='donor-details';const name=document.createElement('strong');name.className='donor-name';name.textContent=d.name;const history=document.createElement('span');history.className='donor-history';history.textContent=d.history||sinceLabel(d.supportingSince);details.className="donor-identity";details.append(avatar,name);row.insertCell().append(details);const tenure=row.insertCell();tenure.append(history);tenure.dataset.sort=d.supportingSince?Date.now()-Date.parse(d.supportingSince):"";if(!showAmounts)return row;const monthly=row.insertCell();monthly.dataset.sort=d.monthlyCents??"";if(d.monthlyCents!==null&&d.monthlyCents!==undefined){const amount=document.createElement('span');amount.className='donor-amount';amount.textContent=money(d.monthlyCents)+' / mo';monthly.append(amount);}return row;}
 async function load(initial){ $('#retryDonations').hidden=true;try{let data;
 if(initial){data=JSON.parse(initial.textContent);if(!data)throw Error();}
 else{const response=await fetch('/api/donations',{cache:'no-store'});if(!response.ok)throw Error();data=await response.json();}
 const f=data.funding;
 $('#costEstimate').hidden=!data.costs.some(cost=>cost.estimated);
 $('#goalAmount').textContent=money(data.goalCents);$('#costTotal').textContent=money(data.goalCents);$('#fundingProgress').max=data.goalCents;
 const campaign=data.campaign,earnings=campaign.earningsCents,available=earnings!=null;$('#fundingAmount').hidden=!available;$('#goalPrefix').hidden=!available;$('#patreonFigure').hidden=available;$('#fundingAmount').textContent=available?money(earnings):'';$('#fundingAmount').classList.toggle('unavailable',!available);
 $('#fundingProgress').value=available?Math.min(earnings,data.goalCents):0;$('#fundingProgress').setAttribute('aria-valuetext',available?money(earnings)+' of '+money(data.goalCents):'Funding data unavailable');
 const progress=$('#fundingProgress');
 progress.classList.toggle('unknown',!available);
 $('.funding-line h2').textContent=available?'Patreon monthly estimate (USD)':'Monthly funding goal (USD)';
 const percent=available?Math.floor(earnings*1000/data.goalCents)/10:0;
 const remaining=earnings>=data.goalCents?'Goal reached':money(data.goalCents-earnings)+' to go';
 $('#fundingMessage').textContent=available?percent+'% of goal · '+remaining+' · Estimated before payout':'Estimate unavailable';
 $('#updatedAt').textContent=available&&campaign.checkedAt?(campaign.stale?'Last available estimate · ':'Checked ')+new Date(campaign.checkedAt).toLocaleString([], {month:'short',day:'numeric',hour:'numeric',minute:'2-digit'}):'';
 $('#supporterCount').textContent=String(campaign.paidMembers??(f.checkedAt?f.supporterCount:''));const list=$('#donorList');list.replaceChildren();
 const showAmounts=f.donors.some(d=>d.monthlyCents!=null);
 $('#pledgeNote').hidden=!showAmounts;
 const columns=['Supporter','History'];
 if(showAmounts)columns.push('Upcoming pledges (USD / month)');
 const body=(f.donors.length||f.anonymousCount) && GCTables.collection(list,columns,'supporters',{searchable:false});
 for(const donor of f.donors)body.append(donorRow(donor,showAmounts));
 if(f.anonymousCount)body.append(donorRow({name:f.anonymousCount===1?'Anonymous supporter':f.anonymousCount+' anonymous supporters',history:'Thank you for your support.'},showAmounts));
 if(!list.children.length){const empty=document.createElement('p');empty.className='empty-state';empty.textContent=f.checkedAt?'No active paid supporters to show yet.':'Supporter details are temporarily unavailable.';list.append(empty);}
 const rows=$('#costRows');rows.replaceChildren();for(const cost of data.costs){const row=document.createElement('tr'),name=document.createElement('th'),amount=document.createElement('td');name.scope='row';name.textContent=cost.name;amount.textContent=money(cost.monthlyCents);row.append(name,amount);rows.append(row);}
 if(costOrder.sort)costOrder.refresh();
 }catch{$('#fundingAmount').textContent='Unavailable';$('#fundingAmount').classList.add('unavailable');$('#fundingProgress').value=0;$('#fundingProgress').setAttribute('aria-valuetext','Funding data unavailable');$('#updatedAt').textContent='';$('#supporterCount').textContent='';$('#fundingMessage').textContent='Donation information could not be loaded.';$('#donorList').textContent='Supporters are temporarily unavailable.';$('#retryDonations').hidden=false;}finally{document.body.removeAttribute('data-pending');}}
 const costTable=$('#costRows').closest('table');
 const costOrder=GCTables.local(costTable,{searchable:false});
 $('#retryDonations').addEventListener('click',()=>load());window.addEventListener('pageshow',e=>{if(e.persisted)load();});load($('#donationSnapshot'));
})();
