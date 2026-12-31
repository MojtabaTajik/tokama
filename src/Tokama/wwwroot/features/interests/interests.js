// Asks before the reader leaves /interests with changes that are not saved, and sends the form only while the reader
// is still signed in. It keeps no draft.
(() => {
  const form = document.getElementById('interests-form');
  const values = (of) => new URLSearchParams(new FormData(of)).toString();
  const state = () => values(form);
  // What the server drew, not what the form holds now: on a slow line the reader types before this script is there.
  const drawn = form.cloneNode(true);
  drawn.reset();
  const first = values(drawn);
  let sending = false;
  const ask = (ev) => { if (!sending) ev.preventDefault(); };
  const watch = () => {
    // Back after a Save can bring this page back as it was left: a new change is unsaved again.
    sending = false;
    // Listening only while there is something to lose keeps the page in the back-forward cache.
    // Razor writes a data- attribute without a value as data-unsaved="", so the value is what counts.
    if (form.dataset.unsaved || state() !== first) window.addEventListener('beforeunload', ask);
    else window.removeEventListener('beforeunload', ask);
  };
  form.addEventListener('input', watch);

  // The result of a try that the form was drawn with is out of date as soon as the form holds something else.
  const tried = document.querySelector('[data-try="current"]');
  const date = () => {
    const stale = state() !== first;
    tried.querySelectorAll('[data-try-current]').forEach((part) => { part.hidden = stale; });
    tried.querySelectorAll('[data-try-stale]').forEach((part) => { part.hidden = !stale; });
  };
  if (tried) form.addEventListener('input', date);
  // "Discard changes" asks for exactly what leaving would lose.
  document.querySelector('[data-discard]')?.addEventListener('submit', () => { sending = true; });

  // A signed-out reader would lose what is typed: the server is asked first, and nothing is sent without a yes.
  const held = form.querySelectorAll('[data-held]');
  let asking = false;
  let passing = false;
  let question = 0;
  const send = (button, waited) => {
    // The server ignores a press that comes too soon after it drew the page, which is how it knows a double click.
    // The wait for the answer above is not the reader's time, so the page's own time moves on by as much.
    const drawnAt = [...form.querySelectorAll('input[name="drawn"], input[name="asked"]')].map((field) => [field, field.value]);
    drawnAt.forEach(([field, value]) => { field.value = String(Number(value) + Math.round(waited)); });
    passing = true;
    form.requestSubmit(button);
    passing = false;
    drawnAt.forEach(([field, value]) => { field.value = value; });
  };
  form.addEventListener('submit', async (ev) => {
    if (passing) {
      // Every button of this form sends all of it, so there is nothing to ask.
      sending = true;
      return;
    }
    ev.preventDefault();
    if (asking) return;
    asking = true;
    const mine = ++question;
    held.forEach((notice) => { notice.hidden = true; });
    const pressed = performance.now();
    let status = 0;
    try {
      status = (await fetch('/api/interests/session', { cache: 'no-store', signal: AbortSignal.timeout(10000) })).status;
    } catch {
      // Unreachable.
    }
    // The reader has left the page since: the answer is for nobody.
    if (mine !== question) return;
    asking = false;
    if (status === 204) {
      send(ev.submitter, performance.now() - pressed);
      return;
    }
    // The form is on its way. WebKit ends a second question then, so its failure says nothing.
    if (sending) return;
    const notice = form.querySelector(`[data-held="${status === 401 ? 'signed-out' : 'unreachable'}"]`);
    notice.hidden = false;
    notice.focus({ preventScroll: true });
    notice.scrollIntoView({ block: 'nearest' });
  });
  window.addEventListener('pagehide', () => { question++; });
  window.addEventListener('pageshow', (ev) => {
    if (ev.persisted) {
      asking = false;
      held.forEach((notice) => { notice.hidden = true; });
    }
    // Back can also load the page again: the browser then puts the typed text back without an input event.
    watch();
    if (tried) date();
  });
  watch();
  if (tried) date();
})();
