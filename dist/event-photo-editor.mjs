import {action,photoUrl} from './event-controls.mjs';

async function encode(bitmap,dimension,bytes) {
  const canvas=document.createElement('canvas');
  const ratio=Math.min(1,dimension/Math.max(bitmap.width,bitmap.height));
  canvas.width=Math.max(1,Math.round(bitmap.width*ratio));
  canvas.height=Math.max(1,Math.round(bitmap.height*ratio));
  const context=canvas.getContext('2d',{alpha:false});
  context.drawImage(bitmap,0,0,canvas.width,canvas.height);
  for(const quality of [.86,.76,.65,.52,.38]) {
    const blob=await new Promise(resolve=>canvas.toBlob(resolve,'image/jpeg',quality));
    if(!blob || blob.size>bytes) continue;
    return await new Promise((resolve,reject)=>{
      const reader=new FileReader();
      reader.onload=()=>resolve(reader.result.split(',')[1]);reader.onerror=reject;
      reader.readAsDataURL(blob);
    });
  }
  throw Error('Try a smaller photo.');
}

export function photoEditor(form) {
  const strip=form.querySelector('#photo-strip'),input=form.querySelector('#event-upload');
  const save=form.querySelector('#save-event'),status=form.querySelector('#photo-status');
  let photos=[],version=0,processing=false;
  const draw=()=>{
    strip.replaceChildren();
    for(const [i,photo] of photos.entries()) {
      const card=document.createElement('div');
      const image=document.createElement('img');
      image.alt='';image.src=photo.id?photoUrl(photo,true):'data:image/jpeg;base64,'+photo.preview;
      const caption=document.createElement('input');
      caption.type='text';caption.maxLength=120;caption.placeholder='Caption';
      caption.setAttribute('aria-label','Caption for photo '+(i+1));
      caption.value=photo.alt;
      caption.oninput=()=>{photo.alt=caption.value;};
      card.append(image,caption);
      if(i===0) {
        const label=document.createElement('span');
        label.textContent='Cover';card.append(label);
      }else card.append(action('star','Use photo '+(i+1)+' as cover',()=>{
        photos.splice(i,1);photos.unshift(photo);draw();
        strip.querySelector('input').focus();
      }));
      card.append(action('close','Remove photo '+(i+1),()=>{
        photos.splice(i,1);draw();strip.querySelector('[data-icon=add]')?.focus();
      }));
      strip.append(card);
    }
    if(photos.length<4) strip.append(action('add','Add event photos',()=>input.click()));
  };
  input.onchange=async()=>{
    if(!input.files.length || processing) return;
    const current=version,files=Array.from(input.files);
    input.value='';
    if(photos.length+files.length>4){status.textContent='Choose up to four photos.';return;}
    processing=true;save.disabled=true;strip.inert=true;status.textContent='Preparing photos…';
    try {
      for(const file of files){
        if(!['image/jpeg','image/png','image/webp'].includes(file.type) || file.size>20*1024*1024)
          throw Error('Choose a JPEG, PNG or WebP up to 20 MB.');
        const bitmap=await createImageBitmap(file).catch(()=>{throw Error('Could not read that photo.');});
        try {
          if(current!==version) return;
          if(!bitmap.width || !bitmap.height || bitmap.width*bitmap.height>50000000) throw Error('Choose a smaller photo.');
          const image=await encode(bitmap,1920,716800);
          const preview=await encode(bitmap,640,102400);
          if(current!==version) return;
          photos.push({alt:'',image,preview});draw();
        } finally { bitmap.close(); }
      }
      status.textContent='';
    }catch(error){
      if(current===version) status.textContent=error.message||'Could not read that photo.';
    }finally{
      if(current===version){processing=false;strip.inert=false;save.disabled=false;}
    }
  };
  return {
    reset(values){
      version++;processing=false;strip.inert=false;save.disabled=false;status.textContent='';
      photos=(values||[]).map(photo=>({...photo}));draw();
    },
    get processing(){return processing;},
    get photos(){return photos;}
  };
}
