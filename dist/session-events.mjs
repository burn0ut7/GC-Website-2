const human = value => String(value || '').replace(/([a-z])([A-Z])/g, '$1 $2').replace(/[-_]/g, ' ').trim();
const title = value => human(value).replace(/^./, c => c.toUpperCase());
const prefab = value => human(value?.split('/').pop()?.replace(/\.et$/i, ''));

export function eventSummary(event) {
  const detail = typeof event.detail === 'string' ? event.detail.trim() : '';
  const observed = detail.includes('input-instigator-not-reported');
  if (event.type === 'admin' || event.type === 'slot') {
    const [action, scope = '', ...results] = detail.split(/\s*\|\s*/);
    const result = results.join(' · ');
    let label = title(action) || (event.type === 'admin' ? 'Admin action' : 'Slot change');
    let context = scope;
    if (action === 'advance-phase') {
      label = 'Advance mission phase';
      context = title(scope.toLowerCase());
    } else if (action === 'slot-group-lock' && /\blocked=[01]\b/.test(scope)) {
      label = scope.includes('locked=1') ? 'Lock slots' : 'Unlock slots';
      context = scope.match(/\bfaction=(\S+)/)?.[1] || '';
    } else if (action === 'gear-inventory-add' || action === 'gear-inventory-remove') {
      label = action.endsWith('add') ? 'Inventory addition' : 'Inventory removal';
      context = prefab(scope.match(/\bitem=\[prefab=([^\s\]]+)/)?.[1]);
      const quantity = scope.match(/\bquantity=(\d+)/)?.[1];
      if (quantity && context) context += ' × ' + quantity;
    } else if (action === 'slot-assign' || action === 'slot-self-select') {
      label = action === 'slot-assign' ? 'Assign player to slot' : 'Select slot';
      context = [scope.match(/\bslot=(\d+)/)?.[1]?.replace(/^/, 'Slot '), human(scope.match(/\brole=(\S+)/)?.[1])].filter(Boolean).join(' · ');
    } else if (action === 'telemetry' && ['true','false'].includes(scope)) {
      label = scope === 'true' ? 'Enable recording' : 'Disable recording';
      context = '';
    }
    if (scope === 'workspace' && action === 'admin-tools' && result === 'view opened') label = 'Opened admin tools';
    if (action === 'session-log' && result === 'view opened') label = 'Viewed session logs';
    if (['auto-admin','linked-auto-admin'].includes(action) && result === 'accepted') label = 'Admin access granted';
    if (action === 'game-master' && result === 'dispatched') label = 'Requested Game Master mode';
    if (action === 'gm-take-control') {
      label = 'Game Master unit control';
      context = prefab(scope.match(/\bprefab=(?:\{[^}]+\})?([^\s\]]+)/)?.[1]) || scope;
    }
    if (event.type === 'admin' && typeof event.adminSummary === 'string' && event.adminSummary) label = event.adminSummary;
    if (event.type === 'admin' && event.target && event.targetName && event.target !== event.targetName) {
      if (context === event.target) context = event.targetName;
      else context = context.replace(/\bidentity=(\S+)/g, (field, id) => id === event.target ? 'name=' + event.targetName : field);
    }
    return {label, context:[context, observed ? 'Initiator unknown' : human(result)].filter(Boolean).join(' · '), observed};
  }
  const labels = {joined:'Player joined', left:'Player left', aiKill:'AI killed', shot:'Shot fired', damage:'Damage dealt', death:'Death'};
  return {label:event.type === 'session' && detail ? detail : Object.hasOwn(labels,event.type) ? labels[event.type] : title(event.type) || 'Event',
    context:[event.type !== 'session' && detail, prefab(event.weapon), event.distanceMetres >= 0 && event.distanceMetres != null && Math.round(event.distanceMetres)+' m'].filter(Boolean).join(' · '), observed};
}

export function elapsed(seconds) {
  if (seconds == null || !Number.isFinite(Number(seconds))) return '—';
  const total = Math.max(0, Math.floor(seconds));
  const hours = Math.floor(total / 3600), minutes = Math.floor(total / 60) % 60;
  return [hours || null, hours ? String(minutes).padStart(2,'0') : minutes, String(total % 60).padStart(2,'0')].filter(n => n !== null).join(':');
}
