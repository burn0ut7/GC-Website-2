// English faction entries from Reforger's Language/localization.en_us.conf.
import names from './faction-names.en.json' with {type:'json'};

export function factionName(name, key) {
  if (typeof name === 'string' && name && !name.startsWith('#')) return name;
  if (Object.hasOwn(names, name)) return names[name];
  if (Object.hasOwn(names, key)) return names[key];
  if (key && !key.startsWith('#')) return key;
  return 'Unknown faction';
}

// JSON.stringify replacers supply the owning record as `this`.
export function displayField(field, value) {
  if (typeof value !== 'string' || !value.startsWith('#')) return value;
  if (Object.hasOwn(names, value)) return names[value];
  if (field === 'factionName') return factionName(value, this.faction);
  if (field === 'name' && typeof this.key === 'string') return factionName(value, this.key);
  return value;
}
