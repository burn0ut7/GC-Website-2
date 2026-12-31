import {hydrate,action,photoUrl} from './event-controls.mjs';
hydrate();
const byId=id=>document.getElementById(id);
const photos=JSON.parse(byId('event-photos').textContent);
const hero=byId('event-cover');
const gallery=byId('event-gallery');
const title=document.querySelector('.event-copy h1').textContent;
const eventLink=location.origin+location.pathname;
let feedback;
byId('share-event').onclick=async()=>{
  const label=byId('share-state');
  clearTimeout(feedback);
  try{
    await navigator.clipboard.writeText(eventLink);
    label.textContent='Copied';
    feedback=setTimeout(()=>label.textContent='',2400);
  }catch{
    const link=document.createElement('input');
    link.value=eventLink;link.readOnly=true;link.setAttribute('aria-label','Event link');
    label.replaceChildren(link);link.select();
  }
};
byId('calendar-event').onclick=()=>{
  const {start,end}=document.querySelector('.event-timing').dataset;
  const stamp=value=>new Date(value).toISOString().replaceAll(/[-:]/g,'').replace(/\.\d+Z$/,'Z');
  const summary=title.replace(/[\\;,]/g,'\\$&').replace(/\r?\n|\r/g,'\\n');
  const file=['BEGIN:VCALENDAR','VERSION:2.0','PRODID:-//Global Conflicts//Events//EN','BEGIN:VEVENT',
    'UID:'+byId('event-roster').dataset.event+'@globalconflicts.net','DTSTAMP:'+stamp(Date.now()),
    'DTSTART:'+stamp(start),'DTEND:'+stamp(end),'SUMMARY:'+summary,'URL:'+eventLink,'DESCRIPTION:'+eventLink,
    'END:VEVENT','END:VCALENDAR',''].join('\r\n');
  const anchor=document.createElement('a');
  anchor.href=URL.createObjectURL(new Blob([file],{type:'text/calendar;charset=utf-8'}));
  anchor.download='global-conflicts.ics';anchor.click();
  setTimeout(()=>URL.revokeObjectURL(anchor.href),30000);
};
if(hero && photos.length) {
  let index=0;
  const viewer=document.createElement('dialog');
  viewer.className='event-viewer';
  viewer.setAttribute('aria-label','Event photos');
  const full=document.createElement('img');
  const caption=document.createElement('p');
  const controls=document.createElement('div');
  controls.className='actions';
  function select(delta) {
    index=(index+delta+photos.length)%photos.length;
    const photo=photos[index];
    full.src=hero.src=photoUrl(photo);
    full.alt=hero.alt=photo.alt;
    caption.textContent=photo.alt;
    for(const label of document.querySelectorAll('.photo-index')) label.textContent=(index+1)+' / '+photos.length;
  }
  function navigation(target) {
    if(photos.length===1) return;
    const label=document.createElement('span');
    label.className='photo-index';label.setAttribute('aria-live','polite');
    target.append(action('left','Previous photo',()=>select(-1)),label,action('right','Next photo',()=>select(1)));
  }
  navigation(gallery);navigation(controls);
  gallery.append(action('picture','View full photo',()=>{select(0);viewer.showModal();}));
  controls.append(action('close','Close photos',()=>viewer.close()));
  viewer.append(full,caption,controls);
  viewer.onkeydown=e=>{
    if(e.key==='ArrowLeft')select(-1);
    if(e.key==='ArrowRight')select(1);
  };
  document.body.append(viewer);gallery.hidden=false;
  for(const label of document.querySelectorAll('.photo-index')) label.textContent='1 / '+photos.length;
}
