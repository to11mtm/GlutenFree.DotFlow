// Everything works without this. It only makes some things nicer.
(() => {
  const zone = Intl.DateTimeFormat().resolvedOptions().timeZone;
  const format = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' });
  for (const t of document.querySelectorAll('time[datetime]')) {
    t.title = t.textContent;
    t.textContent = format.format(new Date(t.dateTime));
  }

  for (const input of document.querySelectorAll('input[data-zone]')) input.value = zone;
  for (const b of document.querySelectorAll('button[data-ask]')) b.addEventListener('click', e => { if (!confirm(b.dataset.ask)) e.preventDefault(); });

  // What went wrong is read out and in view.
  const wrong = document.querySelector('[role=alert]');
  if (wrong) { wrong.tabIndex = -1; wrong.focus(); }

  // The secret of an invitation is behind the #, so that it never reaches a server's log. Here it goes into the form.
  const token = document.querySelector('input[data-token]');
  if (token && location.hash.length > 20) {
    token.value = location.hash.slice(1);
    history.replaceState(null, '', location.pathname);
    token.form.requestSubmit();
  }
})();
