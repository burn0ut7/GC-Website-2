// Keep idle controls out of the way without resizing or rebuilding the map.
export function playbackControls(bar, button, doc = document) {
  let playing = false, lastActivity = performance.now(), hidden = false;
  const pointers = new Set();
  const header = doc.querySelector('.quiet-header');
  if (header?.parentElement === doc.body) {
    const measure = () => doc.documentElement.style.setProperty('--playback-header-height', `${header.getBoundingClientRect().height}px`);
    new ResizeObserver(measure).observe(header);
    measure();
  }
  const surfaces = [bar, ...doc.querySelectorAll("body > .quiet-header, .review-bar, .map-toolbar, .map-readout")];
  const menu = header?.querySelector('.pages-toggle');
  const workspace = doc.querySelector('.workspace');
  function reveal() {
    lastActivity = performance.now();
    setHidden(false);
  }
  function setHidden(value) {
    if (hidden === value) return;
    hidden = value;
    for (const surface of surfaces) {
      surface.classList.toggle('transport-hidden', value);
      surface.inert = value;
    }
  }
  for (const name of ['pointermove', 'wheel', 'keydown', 'focusin', 'input'])
    doc.addEventListener(name, reveal, {capture:true, passive:true});
  doc.addEventListener('pointerdown', e => { pointers.add(e.pointerId); reveal(); }, true);
  for (const name of ['pointerup', 'pointercancel'])
    doc.addEventListener(name, e => { pointers.delete(e.pointerId); reveal(); }, true);
  doc.defaultView.addEventListener('blur', () => { pointers.clear(); reveal(); });
  return {
    setPlaying(value) {
      playing = value;
      button.dataset.playing = String(value);
      const label = value ? 'Pause' : 'Play';
      button.setAttribute('aria-label', label);
      button.title = label + ' (Space)';
      reveal();
    },
    tick(now) {
      if (!playing || hidden || pointers.size || now-lastActivity < 3000) return;
      const keyboardFocus = surfaces.some(surface => surface.contains(doc.activeElement)) && doc.activeElement.matches(':focus-visible');
      const reviewing = workspace?.hasAttribute("data-reviewing") || doc.querySelector('dialog[open], :popover-open');
      if (!keyboardFocus && !reviewing && menu?.getAttribute('aria-expanded') !== 'true') setHidden(true);
    }
  };
}

export function reviewPanels(onOpen, doc = document) {
  const workspace = doc.querySelector(".workspace");
  const buttons = [...doc.querySelectorAll("[data-drawer]")];
  let active = null;
  function toggle(next, returnFocus = false) {
    if (active) {
      const previous = active;
      doc.getElementById(previous.getAttribute("aria-controls")).hidden = true;
      previous.setAttribute("aria-expanded", "false");
      active = null;
      workspace.removeAttribute("data-reviewing");
      if (returnFocus) previous.focus({preventScroll:true});
      if (next === previous) return;
    }
    if (!next) return;
    active = next;
    const panel = doc.getElementById(next.getAttribute("aria-controls"));
    panel.hidden = false;
    next.setAttribute("aria-expanded", "true");
    workspace.dataset.reviewing = panel.id;
    onOpen(panel.id);
    const target = panel.querySelector('input[type="search"], [data-close-drawer]');
    target?.focus({preventScroll:true});
  }
  for (const button of buttons) button.addEventListener("click", () => toggle(button));
  for (const close of doc.querySelectorAll("[data-close-drawer]"))
    close.addEventListener("click", () => toggle(null, true));
  return {
    close(returnFocus = false) { toggle(null, returnFocus); },
    get open() { return active !== null; },
  };
}
