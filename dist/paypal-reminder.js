(() => {
  const root = document.querySelector('#paypal-reminder');
  if (!root) return;
  const controls = root.querySelector('.reminder-controls');
  const toggle = root.querySelector('button');
  const days = root.querySelector('select');
  const login = root.querySelector('a');
  const status = root.querySelector('[role=status]');
  const endpoint = '/api/account/donations/paypal-reminder';
  let current, busy = false;

  async function update(enabled) {
    if (busy) return;
    busy = toggle.disabled = days.disabled = true;
    const saving = enabled !== undefined;
    status.textContent = saving ? 'Saving…' : '';
    try {
      const options = {cache:'no-store'};
      if (saving) {
        const csrf = await fetch('/api/auth/csrf',options);
        if (!csrf.ok) throw csrf;
        options.method = 'PUT';
        options.headers = {'Content-Type':'application/json','X-CSRF-TOKEN':(await csrf.json()).token};
        options.body = JSON.stringify({enabled,days:Number(days.value)});
      }
      const response = await fetch(endpoint,options);
      if (!response.ok) throw response;
      current = await response.json();
      login.hidden = true;
      controls.hidden = false;
      days.value = String(current.days);
      toggle.textContent = current.enabled ? 'Turn off reminders' : 'Turn on reminders';
      const date = current.nextAt && new Date(current.nextAt).toLocaleDateString(undefined,{dateStyle:'medium'});
      status.textContent = current.deliveryFailed
        ? current.enabled ? 'Discord couldn’t deliver your reminder. We’ll retry shortly.' : 'Reminders paused. Check your Discord DM settings before turning them back on.'
        : current.enabled ? 'Thank you for supporting GC. Next reminder on '+date+'.'
        : saving ? 'Reminders are off. Thanks for being part of GC.' : '';
    } catch (error) {
      if (current) days.value = String(current.days);
      login.hidden = error.status !== 401;
      controls.hidden = !login.hidden;
      if (login.hidden) {
        current = null;
        toggle.textContent = 'Check reminder status';
        status.textContent = 'Couldn’t confirm your reminder settings. Please try again.';
      }
    } finally {
      busy = toggle.disabled = days.disabled = false;
    }
  }
  toggle.addEventListener('click',()=>update(current ? !current.enabled : undefined));
  days.addEventListener('change',()=>{ if (current?.enabled) update(true); });
  const dialog = document.querySelector('#paypal-dialog');
  function refresh() {
    if (!dialog || dialog.open) update();
  }
  window.addEventListener('pageshow',event=>{if(event.persisted)refresh();});
  document.addEventListener('visibilitychange',()=>{if(!document.hidden)refresh();});
  if (!dialog) {
    update();
    return;
  }
  function openPayPal() {
    if (dialog.open) return;
    dialog.showModal();
    update();
  }
  const trigger = document.querySelector('[aria-controls="paypal-dialog"]');
  trigger.addEventListener('click',event=>{
    if (event.ctrlKey || event.metaKey || event.shiftKey || event.altKey || !dialog.showModal) return;
    event.preventDefault();
    openPayPal();
  });
  // Return to the same options after Discord sign-in.
  if (location.hash === '#paypal-reminder' && dialog.showModal) {
    history.replaceState(history.state,'',location.pathname+location.search+'#paypal');
    openPayPal();
  }
})();
