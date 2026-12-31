// Small shared preferences use a cookie; potentially large recording-specific
// unit selections stay in browser storage so every request need not carry them.
export function playbackPreferences(doc = document, storage = null) {
  if (!storage) try { storage = localStorage; } catch {}
  const cookieName = doc.getElementById('briefingTools') ? 'gc_briefing_filters_v1' : 'gc_playback_filters_v1';
  let state = {};
  try { state = JSON.parse(decodeURIComponent(doc.cookie.split('; ').find(x => x.startsWith(cookieName+'='))?.slice(cookieName.length+1) || '{}')); } catch {}
  if (!state || typeof state !== 'object' || Array.isArray(state)) state = {};
  const controls = [...doc.querySelectorAll('.filters input[id], .filters select[id], .event-filters input')].filter(el => !el.closest('.recording-bar, #briefingTools'));
  const sections = [...doc.querySelectorAll('[data-filter-section]')];
  const key = el => el.id || 'event:'+el.dataset.event;
  const value = el => el.type === 'checkbox' ? el.checked : el.value;
  const defaults = Object.fromEntries(controls.map(el=>[key(el),value(el)]));
  const defaultSections = Object.fromEntries(sections.map(el=>[el.dataset.filterSection,el.open]));
  function apply(values, opened) {
    for (const el of controls) {
      const saved = values?.[key(el)];
      if (el.type === 'checkbox' && typeof saved === 'boolean') el.checked = saved;
      else if (el.type !== 'checkbox' && typeof saved === 'string') el.value = saved;
    }
    for (const el of sections) if (typeof opened?.[el.dataset.filterSection] === 'boolean') el.open = opened[el.dataset.filterSection];
  }
  let markerFaction = typeof state.controls?.mapFaction === "string" ? state.controls.mapFaction : "@all";
  apply(state.controls,state.sections);
  function save() {
    state.controls=Object.fromEntries(controls.map(el=>[key(el),value(el)]));
    state.controls.mapFaction=markerFaction;
    state.sections=Object.fromEntries(sections.map(el=>[el.dataset.filterSection,el.open]));
    const encoded=encodeURIComponent(JSON.stringify(state));
    // Avoid silently truncating a cookie if an unusual custom map has many factions.
    if (encoded.length < 3800) try { doc.cookie=cookieName+'='+encoded+'; Path=/; Max-Age=31536000; SameSite=Lax'+(location.protocol==='https:'?'; Secure':''); } catch {}
  }
  for (const el of controls) el.addEventListener('change',()=>{ if(el.id==='mapFaction') markerFaction=el.value; save(); });
  for (const el of controls) if (el.type==='search' || el.type==='range') el.addEventListener('input',save);
  for (const el of sections) el.addEventListener('toggle',save);
  let units = {recording:null,default:true,exceptions:{}};
  const unitKey='gc_playback_units_v1';
  function saveUnits() { try { storage.setItem(unitKey,JSON.stringify(units)); } catch {} }
  return {
    markerFaction:()=>markerFaction,
    showAllMarkers() { markerFaction="@all"; save(); },
    factionEnabled:key=>state.factions?.[key] !== false,
    setFaction(key,enabled) { state.factions={...state.factions,[key]:enabled};save(); },
    loadUnits(recording) {
      units={recording,default:true,exceptions:{}};
      try { const saved=JSON.parse(storage.getItem(unitKey));if(saved?.recording===recording&&typeof saved.default==='boolean'&&saved.exceptions&&typeof saved.exceptions==='object') units=saved; } catch {}
    },
    unitEnabled:id=>typeof units.exceptions[id]==='boolean'?units.exceptions[id]:units.default,
    setUnit(id,enabled) { units.exceptions[id]=enabled;saveUnits(); },
    allUnits(enabled) { units.default=enabled;units.exceptions={};saveUnits(); },
    reset() { state={};markerFaction="@all";apply(defaults,defaultSections);units.default=true;units.exceptions={};saveUnits();save(); }
  };
}
