(() => {
  const timing = document.querySelector('.event-timing');
  const start = Date.parse(timing.dataset.start);
  const end = Date.parse(timing.dataset.end);
  const timer = document.getElementById('event-timer');
  const phase = document.getElementById('event-phase');
  const time=timing.querySelector('time');
  time.title=time.textContent;
  time.textContent=new Intl.DateTimeFormat(undefined,{weekday:'short',month:'short',day:'numeric',year:'numeric',hour:'numeric',minute:'2-digit',timeZoneName:'short'}).formatRange(new Date(start),new Date(end));
  function tick() {
    const now = new Date();
    timer.hidden = now >= start;
    phase.textContent = now < start ? 'Upcoming' : now < end ? 'Live' : 'Ended';
    if (now >= start) return;
    for (const [unit, value] of Object.entries(sessionCountdownParts(start, now))) {
      document.getElementById('clock-' + unit).textContent = String(value).padStart(2, '0');
    }
  }
  tick();
  const interval = setInterval(() => {
    tick();
    if (Date.now() >= end) clearInterval(interval);
  }, 1000);
})();
