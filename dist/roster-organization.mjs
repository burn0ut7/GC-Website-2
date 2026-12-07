// Input is one faction in lobby order. Members retain their event slot indexes.
export function organizeSquads(squads, commandLevel) {
  const companies = new Map();
  for (const members of squads) {
    const order = members[0].slot.callsignIndices || {};
    const company = order.company ?? null;
    if (!companies.has(company)) companies.set(company, []);
    companies.get(company).push({members, order, level:commandLevel(members)});
  }

  const sections = [];
  for (const groups of companies.values()) {
    const command = groups.filter(group => group.level === 0);
    if (command.length)
      sections.push({title:'Company HQ', headquarters:command.map(g => g.members), units:[]});

    const platoons = new Map();
    for (const group of groups.filter(g => g.level === 1)) {
      const slot = group.members[0].slot;
      const description = slot.groupDescription?.trim();
      const numbered = Number.isInteger(group.order.platoon) && group.order.platoon >= 0
        ? (group.order.platoon + 1) + ' Platoon' : '';
      const generic = /^(?:(?:platoon|plt)\s+)?(?:hq|headquarters|command post)$|^platoon$/i;
      const title = description && !generic.test(description) ? description
        : numbered || slot.platoonName || 'Platoon';
      const section = {title, headquarters:[group.members], units:[]};
      sections.push(section);
      if (group.order.company == null || group.order.platoon == null) continue;
      if (!platoons.has(group.order.platoon)) platoons.set(group.order.platoon, []);
      platoons.get(group.order.platoon).push({index:group.order.squad, section});
    }

    const unattached = new Map();
    for (const {members, order, level} of groups) {
      if (level !== 2) continue;
      const leaders = platoons.get(order.platoon) || [];
      let parent;
      if (leaders.length === 1) parent = leaders[0];
      // Some missions allocate multiple HQs within the same callsign platoon.
      // Each HQ starts a squad-index range. Tied or unknown boundaries are ambiguous.
      else if (order.squad != null && leaders.every(hq => hq.index != null)) {
        const start = Math.max(...leaders.filter(hq => hq.index <= order.squad).map(hq => hq.index));
        const matches = leaders.filter(hq => hq.index === start);
        if (matches.length === 1) parent = matches[0];
      }
      if (parent) {
        parent.section.units.push(members);
        continue;
      }
      const key = order.platoon ?? null;
      if (!unattached.has(key)) {
        const title = key == null ? (groups.length === squads.length && !sections.length ? '' : 'Other squads')
          : (order.company == null ? '' : 'Company ' + (order.company + 1) + ' · ') + 'Platoon ' + (key + 1);
        const section = {title, headquarters:[], units:[]};
        unattached.set(key,section);
        sections.push(section);
      }
      unattached.get(key).units.push(members);
    }
  }
  return sections;
}
