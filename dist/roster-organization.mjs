const indexOf = value => Number.isSafeInteger(value) && value >= 0 ? value : Infinity;

// The caller supplies one faction. Sort cards only; member indexes address reservations.
export function organizeSquads(squads) {
  const ordered = squads.map(members => {
    const {company, platoon, squad} = members[0].slot.callsignIndices || {};
    return {members, company:indexOf(company), platoon:indexOf(platoon), squad:indexOf(squad)};
  });
  ordered.sort((a,b) => a.company - b.company || a.platoon - b.platoon || a.squad - b.squad);

  const sections = [];
  const multipleCompanies = new Set(ordered.map(group => group.company)).size > 1;
  for (const group of ordered) {
    let section = sections.at(-1);
    if (!section || section.company !== group.company || section.platoon !== group.platoon) {
      const labels = [];
      if (multipleCompanies && Number.isFinite(group.company)) labels.push('Company ' + (group.company + 1));
      labels.push(Number.isFinite(group.platoon) ? (group.platoon + 1) + ' Platoon' : 'Unassigned platoon');
      section = {company:group.company, platoon:group.platoon, title:labels.join(' · '), squads:[]};
      sections.push(section);
    }
    section.squads.push(group.members);
  }
  return sections;
}
