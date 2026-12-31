// The tabs, the lists and the side panel of /today. It changes attributes only, and never puts the address hash or an id
// into a selector.
(() => {
  // One <dialog> per pick. It stands beside the page on a wide window, and covers it on a phone.
  const panels = Array.from(document.querySelectorAll('[data-side-panel]'));
  const phone = matchMedia('(max-width: 720px)');
  const current = () => panels.find((p) => p.open);
  const mark = (id) => {
    for (const el of document.querySelectorAll('[data-opens-panel]')) el.toggleAttribute('data-current', el.dataset.pickId === id);
  };
  let from = null; // the button that opened the panel: it gets the focus back
  const open = (el) => {
    const panel = panels.find((p) => p.dataset.pickId === el.dataset.pickId);
    if (!panel || panel.open) return;
    current()?.close();
    if (phone.matches) panel.showModal(); else panel.show();
    // Beside the page, the panel narrows it and what was pressed moves down: bring it back into sight.
    if (!phone.matches) el.scrollIntoView({ block: 'nearest' });
    from = el.querySelector('[data-panel-link]');
    mark(el.dataset.pickId);
  };
  for (const panel of panels) {
    panel.addEventListener('close', () => {
      // Reasons left open are cancelled: feedback.js takes this as a press on their cross.
      panel.querySelector('[data-feedback-reasons]:not([hidden]) [data-act="cancel"]')?.click();
      if (current()) return; // another pick took its place
      mark(null);
      from?.focus({ preventScroll: true });
    });
  }
  // Beside the page and over it are two ways to open: a panel does not change from one into the other.
  phone.addEventListener('change', () => current()?.close());
  document.addEventListener('click', (ev) => {
    if (ev.target.closest('[data-panel-close]')) { current()?.close(); return; }
    const el = ev.target.closest('[data-panel-link]')?.closest('[data-opens-panel]');
    if (el) open(el);
  });
  document.addEventListener('keydown', (ev) => {
    const panel = current();
    if (ev.key !== 'Escape' || !panel) return;
    ev.preventDefault();
    const reasons = ev.target.closest('[data-pick-id]')?.querySelector('[data-feedback-reasons]');
    const at = ev.target.closest('[data-feedback-reasons], [data-act="not_interested"]');
    if (!at || !reasons || reasons.hidden) panel.close(); // else feedback.js closes the reasons first
  }, true);

  const tabs = Array.from(document.querySelectorAll('[data-tab]'));
  if (tabs.length > 0) {
    const lists = Array.from(document.querySelectorAll('[data-list]')); // the links in the side bar
    const keys = tabs.map((t) => t.dataset.tab);
    const show = (key) => {
      const selected = keys.includes(key) ? key : keys[0];
      for (const t of tabs) {
        const on = t.dataset.tab === selected;
        t.setAttribute('aria-selected', on ? 'true' : 'false');
        t.tabIndex = on ? 0 : -1;
        const panel = document.getElementById(t.getAttribute('aria-controls'));
        if (panel) panel.hidden = !on;
        // On a phone the tabs are a scrolling row: bring the chosen one into it.
        if (on) t.parentElement.scrollLeft = t.offsetLeft - 16;
      }
      for (const link of lists) {
        if (link.dataset.list === selected) link.setAttribute('aria-current', 'true');
        else link.removeAttribute('aria-current');
      }
      current()?.close(); // its card may be gone from the page
    };
    const fromHash = () => {
      let key = '';
      try { key = decodeURIComponent(location.hash.slice(1)); } catch { key = ''; }
      show(key);
    };
    const choose = (t) => {
      show(t.dataset.tab);
      history.replaceState(null, '', t.getAttribute('href'));
    };
    const steps = { ArrowDown: 1, ArrowRight: 1, ArrowUp: -1, ArrowLeft: -1 };
    for (const t of tabs) {
      t.addEventListener('click', (ev) => { ev.preventDefault(); choose(t); });
      t.addEventListener('keydown', (ev) => {
        const row = tabs.filter((other) => other.offsetParent); // a wide window has the lists in the side bar
        let j;
        if (ev.key === 'Home') j = 0;
        else if (ev.key === 'End') j = row.length - 1;
        else if (Object.hasOwn(steps, ev.key)) j = (row.indexOf(t) + steps[ev.key] + row.length) % row.length;
        else return;
        ev.preventDefault();
        row[j].focus();
        choose(row[j]);
      });
    }
    // The side bar stays in sight, so a list is often chosen far down the page: it opens at its top. "Back" leaves it.
    for (const link of lists) link.addEventListener('click', () => scrollTo(0, 0));
    window.addEventListener('hashchange', fromHash); // also serves "See what was left out" (#not-picked)
    fromHash();
  }

  // ?wait= belongs to one view: after a reload the button is live again.
  if (location.search) history.replaceState(null, '', location.pathname + location.hash);
})();
