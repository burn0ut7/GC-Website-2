(() => {
  const search = document.querySelector('#accountSearch');
  const query = document.querySelector('#accountQuery');
  const list = document.querySelector('#accountMatches');
  const feedback = document.querySelector('#accountFeedback');
  const more = document.querySelector('#moreAccounts');
  let term, nextOffset, request = 0;
  const actions = {
    'reset-name': ['Reset name', 'Replace the display name with a neutral member ID?'],
    hide: ['Hide account', 'Hide this member from public website listings? They can still sign in.'],
    ban: ['Ban account', 'Hide this member and block website sign-in?'],
    remove: ['Remove account', 'Reset the name, hide this account and block sign-in? Its records will be retained.'],
    restore: ['Restore access and visibility', 'Make this account visible and allow website sign-in?']
  };

  function row(account) {
    const item = document.createElement('li');
    const name = account.preferences?.display_name ?? 'Unnamed account';
    const discord = account.identities.find(identity => identity.provider === 'discord');
    const label = document.createElement('strong');
    label.textContent = name;
    const select = document.createElement('select');
    select.setAttribute('aria-label', 'Action for ' + name);
    select.add(new Option('Manage account…', ''));
    for (const [key, [text]] of Object.entries(actions)) {
      if (key === 'restore' && account.status === 'active') continue;
      if (key === 'hide' && account.status !== 'active') continue;
      if (key === 'ban' && ['removed','banned'].includes(account.status)) continue;
      if (key === 'remove' && account.status === 'removed') continue;
      select.add(new Option(text,key));
    }
    select.onchange = async () => {
      const action = select.value;
      select.value = '';
      if (!action || !confirm(name + '\n\n' + actions[action][1])) return;
      select.disabled = true;
      try {
        const {token} = await get('/api/auth/csrf');
        const result = await fetch('/api/admin/accounts/' + account.id + '/moderation', {
          method:'POST', headers:{'Content-Type':'application/json','X-CSRF-TOKEN':token},
          body:JSON.stringify({action,expectedStatus:account.status})
        });
        if (!result.ok) throw Error(result.status === 409 ? 'Account changed. Search again.' : 'Account change declined.');
        await load(0);
      } catch (error) { feedback.textContent = error.message; }
      finally { select.disabled = false; }
    };
    item.append(label, ' · ' + account.status + (discord ? ' · Discord ' + discord.subject : '') + ' ', select);
    return item;
  }

  async function load(offset) {
    const version = ++request;
    more.hidden = true;
    if (!offset) list.replaceChildren();
    feedback.textContent = '';
    try {
      const data = await get('/api/admin/accounts?' + new URLSearchParams({search:term,offset,sort:'name',direction:'asc'}));
      if (version !== request) return;
      list.append(...data.accounts.map(row));
      nextOffset = data.nextOffset;
      more.hidden = nextOffset == null;
      if (!list.children.length) feedback.textContent = 'No matching accounts.';
    } catch (error) { if (version === request) feedback.textContent = error.message; }
  }
  search.onsubmit = event => { event.preventDefault(); term = query.value.trim(); if (term) load(0); };
  more.onclick = () => load(nextOffset);
})();
