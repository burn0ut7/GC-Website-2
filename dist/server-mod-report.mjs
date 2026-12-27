// The updater supplies a read-only snapshot in the URL fragment. No local
// paths, filenames or installed versions enter a request or the install plan.
const status = {c:'current', m:'missing', u:'update', r:'repair', x:'conflict'};

export async function reportRows(hash, mods) {
  const match = /^#mods=([0-9a-f]{16})\.([cmurx]+)$/.exec(hash);
  if (!match || match[2].length !== mods.length) return null;
  const catalog = mods.map(mod => mod.id + '=' + mod.version).join(',');
  const digest = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(catalog));
  const fingerprint = Array.from(new Uint8Array(digest, 0, 8), n => n.toString(16).padStart(2,'0')).join('');
  if (fingerprint !== match[1]) return null;
  return mods.map((mod, i) => ({mod, status:status[match[2][i]]}));
}

export function inFilter(state, filter) {
  return filter === 'all' || (filter === 'missing' ? state === 'missing' : ['update','repair','conflict'].includes(state));
}
