// Hue runs clockwise from the top of the wheel. Radius is saturation.
export function briefingColorPicker(root, onChange) {
  const wheel=root.querySelector('.color-wheel'), brightness=root.querySelector('[type=range]');
  const hex=root.querySelector('[type=text]'), swatch=root.querySelector('.color-swatch');
  const value=root.querySelector('output');
  let hue=0,saturation=0,light=1,rgb=0;

  function paint() {
    const angle=hue*Math.PI/180;
    wheel.style.setProperty('--x',(50+50*Math.sin(angle)*saturation)+'%');
    wheel.style.setProperty('--y',(50-50*Math.cos(angle)*saturation)+'%');
    wheel.style.setProperty('--shade',1-light);
    brightness.value=Math.round(light*100);
    value.textContent=brightness.value+'%';
    const code='#'+rgb.toString(16).padStart(6,'0');
    hex.value=code;
    swatch.style.backgroundColor=code;
    root.querySelector('.color-code').textContent=code.toUpperCase();
  }
  function setRgb(color) {
    rgb=color;
    const r=(rgb>>16)/255,g=((rgb>>8)&255)/255,b=(rgb&255)/255;
    light=Math.max(r,g,b);
    const delta=light-Math.min(r,g,b);
    if(light) saturation=delta/light;
    if(delta) {
      const sector=light===r?(g-b)/delta:light===g?(b-r)/delta+2:(r-g)/delta+4;
      hue=(sector*60+360)%360;
    }
    paint();
  }
  function change() {
    function channel(offset) {
      const k=(offset+hue/60)%6;
      return Math.round(255*light*(1-saturation*Math.max(0,Math.min(k,4-k,1))));
    }
    rgb=(channel(5)<<16)|(channel(3)<<8)|channel(1);
    paint();
    onChange();
  }
  function pick(event) {
    const rect=wheel.getBoundingClientRect();
    const x=2*(event.clientX-rect.left)/rect.width-1,y=2*(event.clientY-rect.top)/rect.height-1;
    saturation=Math.min(1,Math.hypot(x,y));
    if(saturation) hue=(Math.atan2(x,-y)*180/Math.PI+360)%360;
    change();
  }
  wheel.onpointerdown=e=>{
    if(e.button!==0 || !e.isPrimary) return;
    wheel.setPointerCapture(e.pointerId);pick(e);
  };
  wheel.onpointermove=e=>{if(wheel.hasPointerCapture(e.pointerId)) pick(e);};
  wheel.onkeydown=e=>{
    const step=e.shiftKey?10:1;
    switch(e.key) {
      case 'ArrowLeft': hue=(hue-step+360)%360;break;
      case 'ArrowRight': hue=(hue+step)%360;break;
      case 'ArrowUp': saturation=Math.min(1,saturation+step/100);break;
      case 'ArrowDown': saturation=Math.max(0,saturation-step/100);break;
      default: return;
    }
    e.preventDefault();change();
  };
  brightness.oninput=()=>{light=brightness.valueAsNumber/100;change();};
  hex.oninput=()=>{
    if(!/^#?[0-9a-f]{6}$/i.test(hex.value)) return;
    setRgb(parseInt(hex.value.replace('#',''),16));onChange();
  };
  hex.onblur=paint;
  root.onkeydown=e=>{
    if(e.key==='Escape' && root.open) {
      root.open=false;root.querySelector('summary').focus();
      e.preventDefault();e.stopPropagation();
    }
  };
  setRgb(parseInt(hex.value.slice(1),16));
  return {setRgb,getRgb:()=>rgb};
}
