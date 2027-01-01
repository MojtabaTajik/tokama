// The feedback buttons of /today and their hints. It changes aria-pressed, hidden, data-read and data-hint* only, and never
// puts an id into a selector.
(() => {
  const SETTLE = 1000; // rapid presses on one pick send the last one only
  const UNDO = 10000;
  const WAITS = [2000, 4000, 8000]; // after the last one the answer counts as refused
  const token = document.querySelector('[data-feedback-token] input').value;

  // A key is one thing the server stores: "rate <pick>", "read <pick>" or "miss <digest> <item>". One request at a time
  // for a key, and the newest body wins. Keys do not depend on each other, except the two of one pick (see mustWait).
  const queue = new Map(); // key -> the body that is not saved yet
  const saved = new Map(); // key -> the last body the server took, or what it rendered
  const busy = new Map(); // key -> the body on its way
  const order = new Map(); // key -> which press its queued body is, counted over all keys
  const held = new Set(); // keys whose time has come and that wait for the other key of their pick
  let presses = 0;
  const tries = new Map();
  const timers = new Map();
  const undoTimers = new Map(); // "rate <pick>" -> the timer that hides "Saved"
  let open = null; // the card or row whose reasons are open

  const picks = (id) => Array.from(document.querySelectorAll('[data-pick-id]')).filter((el) => el.dataset.pickId === id);
  const misses = (d, i) => Array.from(document.querySelectorAll('[data-item-id]'))
    .filter((el) => el.dataset.digestId === d && el.dataset.itemId === i);
  const button = (el, act) => el.querySelector(`[data-act="${act}"]`);
  const pressed = (el, act) => button(el, act)?.getAttribute('aria-pressed') === 'true';
  const press = (el, act, on) => button(el, act)?.setAttribute('aria-pressed', on ? 'true' : 'false');
  // What a press does (hint.css). A button with its words in sight has no hint.
  const hint = (el, act, text) => { const b = button(el, act); if (b?.classList.contains('hint')) b.dataset.hint = text; };
  const show = (el, selector, on) => { for (const part of el.querySelectorAll(selector)) part.hidden = !on; };
  const elements = (key) => {
    const [kind, a, b] = key.split(' ');
    return kind === 'miss' ? misses(a, b) : picks(a);
  };

  // What the server rendered, read before the first change.
  for (const el of document.querySelectorAll('[data-pick-id]')) {
    const id = el.dataset.pickId;
    const reason = el.querySelector('[data-reason-label]:not([hidden])')?.dataset.reasonLabel;
    const action = pressed(el, 'worth_it') ? 'worth_it' : pressed(el, 'not_interested') ? 'not_interested' : 'undo';
    if (!saved.has(`rate ${id}`)) saved.set(`rate ${id}`, { action, reason });
    if (!saved.has(`read ${id}`)) saved.set(`read ${id}`, { action: pressed(el, 'mark_read') ? 'mark_read' : null });
  }
  for (const el of document.querySelectorAll('[data-item-id]')) {
    saved.set(`miss ${el.dataset.digestId} ${el.dataset.itemId}`, { action: pressed(el, 'should_have_picked') ? 'should_have_picked' : null });
  }

  const now = (key) => queue.get(key) || saved.get(key) || {};
  const paint = (key) => {
    const [kind, id] = key.split(' ');
    for (const el of elements(key)) {
      if (kind === 'miss') {
        press(el, 'should_have_picked', now(key).action === 'should_have_picked');
        continue;
      }
      const rate = now(`rate ${id}`);
      const asking = el === open;
      press(el, 'worth_it', !asking && rate.action === 'worth_it');
      press(el, 'not_interested', asking || rate.action === 'not_interested');
      for (const label of el.querySelectorAll('[data-reason-label]')) label.hidden = asking || label.dataset.reasonLabel !== rate.reason;
      show(el, '[data-feedback-reasons]', asking);
      const read = now(`read ${id}`).action === 'mark_read';
      press(el, 'mark_read', read);
      if ('read' in el.dataset) el.dataset.read = read ? 'true' : 'false';
      show(el, '[data-read-label="yes"]', read);
      show(el, '[data-read-label="no"]', !read);
      const reason = button(el, 'not_interested')?.querySelector('[data-reason-label]:not([hidden])')?.textContent ?? '';
      hint(el, 'worth_it', pressed(el, 'worth_it') ? 'Undo “Worth it”' : 'Worth it');
      // While the reasons are open the button looks pressed, and a press closes them: nothing to undo.
      hint(el, 'not_interested', asking ? '' : pressed(el, 'not_interested') ? `Undo “Not interested${reason}”` : 'Not interested');
      hint(el, 'mark_read', read ? 'Mark as unread' : '');
    }
  };

  const ask = (el) => { // opens the reasons of one card or row; null closes them
    const before = open;
    open = el;
    for (const one of [before, el]) if (one) paint(`rate ${one.dataset.pickId}`);
  };
  const say = (key, selector, on) => { for (const el of elements(key)) show(el, selector, on); };
  const hideSaved = (key) => {
    clearTimeout(undoTimers.get(key));
    for (const el of elements(key)) {
      const box = el.querySelector('[data-feedback-saved]');
      if (box?.contains(document.activeElement)) button(el, 'worth_it').focus(); // never lose the reader's place
    }
    say(key, '[data-feedback-saved]', false);
  };

  const later = (key, wait) => {
    clearTimeout(timers.get(key));
    timers.set(key, setTimeout(() => send(key), wait));
  };
  // A rating also stores "read", so a rating and an unread of one pick must reach the server in the order of the presses.
  const twin = (key) => {
    const [kind, id] = key.split(' ');
    return kind === 'rate' ? `read ${id}` : kind === 'read' ? `rate ${id}` : null;
  };
  const unread = (body) => body?.action === 'mark_unread';
  const mustWait = (key, body) => {
    const other = twin(key);
    if (!other) return false;
    const earlier = queue.has(other) && order.get(other) < order.get(key);
    return key.startsWith('rate ')
      ? unread(busy.get(other)) || (earlier && unread(queue.get(other)))
      : unread(body) && (busy.has(other) || earlier);
  };
  const release = (key) => { const other = twin(key); if (held.delete(other)) send(other); };
  const send = async (key, leaving = false) => {
    const body = queue.get(key);
    if (!body || busy.has(key)) return;
    clearTimeout(timers.get(key));
    if (!leaving && mustWait(key, body)) {
      held.add(key);
      release(key); // a newer press can have turned the order round: then the other one goes first
      return;
    }
    held.delete(key);
    busy.set(key, body);
    let status = 0;
    try {
      const response = await fetch('/api/feedback', {
        method: 'POST',
        keepalive: true,
        headers: { 'Content-Type': 'application/json', 'X-Requested-With': 'tokama', RequestVerificationToken: token },
        body: JSON.stringify(body),
      });
      status = response.status;
    } catch { /* no network: 0 */ }
    busy.delete(key);
    const latest = queue.get(key) === body; // false when the reader pressed again meanwhile
    const n = tries.get(key) || 0;
    if ((status === 0 || status === 429 || status >= 500) && n < WAITS.length) {
      tries.set(key, n + 1);
      later(key, WAITS[n]);
      release(key);
      return;
    }
    tries.delete(key);
    const ok = status >= 200 && status < 300;
    if (ok && body.action !== 'click') saved.set(key, body);
    // A rating and a click also store "read": it shows as soon as the server has it.
    if (ok && ['worth_it', 'not_interested', 'click'].includes(body.action)) {
      const read = `read ${body.pickId}`;
      saved.set(read, { action: 'mark_read' });
      paint(read);
    }
    if (!latest) { send(key); release(key); return; }
    queue.delete(key);
    release(key);
    paint(key);
    if (!ok) {
      if (body.action === 'click') return;
      say(key, '[data-feedback-failed]', status !== 401);
      say(key, '[data-feedback-signed-out]', status === 401);
      say(key, '[data-feedback-error]', true);
    } else if (body.reason || body.action === 'worth_it') {
      // "In your next book" only after "Worth it": the same box also confirms a reason.
      for (const el of elements(key)) {
        const next = el.querySelector('[data-saved-label="worth_it"]');
        if (!next) continue;
        next.hidden = body.action !== 'worth_it';
        show(el, '[data-saved-label="other"]', next.hidden);
      }
      say(key, '[data-feedback-saved]', true);
      undoTimers.set(key, setTimeout(() => hideSaved(key), UNDO));
    }
  };
  // When the reader leaves the page nothing waits: everything goes at once, in the order of the presses.
  const flush = (leaving) => {
    for (const key of Array.from(queue.keys()).sort((a, b) => order.get(a) - order.get(b))) send(key, leaving);
  };
  const put = (key, body) => {
    queue.set(key, body);
    order.set(key, ++presses);
    if (key.startsWith('rate ')) hideSaved(key);
    paint(key);
    if (!tries.has(key)) later(key, SETTLE); // during a back-off the running timer sends the new body
  };

  const act = (el, target) => {
    const id = el.dataset.pickId;
    const rate = (action, reason) => put(`rate ${id}`, { pickId: Number(id), action, reason });
    const kind = target.dataset.act;
    // The error notice stays until the next press on this pick, on every copy of it.
    for (const one of id ? picks(id) : [el]) show(one, '[data-feedback-error]', false);
    if (target.dataset.reason) {
      open = null;
      rate('not_interested', target.dataset.reason);
      button(el, 'not_interested').focus();
    } else if (kind === 'worth_it') {
      const on = now(`rate ${id}`).action === 'worth_it';
      const asking = el === open; // then the button looks unpressed: pressing it goes back to Worth it
      ask(null);
      if (!(asking && on)) rate(on ? 'undo' : 'worth_it');
    } else if (kind === 'not_interested') {
      if (open !== el && now(`rate ${id}`).action === 'not_interested') rate('undo');
      else {
        ask(open === el ? null : el);
        target.focus(); // Safari does not focus a button on a click, and Escape works from the button
      }
    } else if (kind === 'cancel') {
      ask(null);
      button(el, 'not_interested').focus();
    } else if (kind === 'undo') {
      ask(null);
      rate('undo');
    } else if (kind === 'mark_read') {
      const on = now(`read ${id}`).action === 'mark_read';
      put(`read ${id}`, { pickId: Number(id), action: on ? 'mark_unread' : 'mark_read' });
    } else if (kind === 'should_have_picked') {
      const { digestId, itemId } = el.dataset;
      const key = `miss ${digestId} ${itemId}`;
      const on = now(key).action === 'should_have_picked';
      put(key, { digestId: Number(digestId), itemId: Number(itemId), action: on ? 'undo_should_have_picked' : 'should_have_picked' });
    }
  };

  document.addEventListener('click', (ev) => {
    if (ev.detail > 1) return; // the second click of a double click is not a second decision
    const el = ev.target.closest('[data-pick-id], [data-item-id]');
    const target = ev.target.closest('[data-act], [data-reason]');
    if (!el || !target) return;
    act(el, target);
    // After a click or a tap the script can move the focus to a thumb: that must not open its hint. A key press can.
    const focused = document.activeElement;
    if (ev.detail > 0 && focused !== target && focused?.classList.contains('hint')) focused.setAttribute('data-hint-off', '');
  });
  // A hint opens upwards, and downwards where the window's top edge would cut it. Escape closes it until the pointer or
  // the focus leaves the button.
  const place = (ev) => {
    const b = ev.target.closest('.hint');
    if (!b) return;
    if (ev.type === 'pointerover' && !b.contains(ev.relatedTarget)) b.removeAttribute('data-hint-off'); // it comes anew
    b.toggleAttribute('data-hint-below', b.getBoundingClientRect().top < 64);
  };
  const back = (ev) => {
    const b = ev.target.closest('.hint');
    if (b && !b.contains(ev.relatedTarget)) b.removeAttribute('data-hint-off');
  };
  document.addEventListener('pointerover', place);
  document.addEventListener('focusin', place);
  document.addEventListener('pointerout', back);
  document.addEventListener('focusout', back);
  document.addEventListener('keydown', (ev) => {
    if (ev.key !== 'Escape') return;
    for (const b of document.querySelectorAll('.hint:hover, .hint:focus-visible')) b.setAttribute('data-hint-off', '');
  });

  // Escape is "Cancel" while the reader is at the reasons or at the button that opened them.
  document.addEventListener('keydown', (ev) => {
    if (ev.key !== 'Escape' || !open) return;
    const at = ev.target.closest('[data-feedback-reasons], [data-act="not_interested"]');
    if (at && open.contains(at)) act(open, button(open, 'cancel'));
  });
  const opened = (ev) => {
    const el = ev.target.closest('[data-open]')?.closest('[data-pick-id]');
    if (!el || ev.button > 1) return;
    const key = `read ${el.dataset.pickId}`;
    if (now(key).action !== 'mark_read') put(key, { pickId: Number(el.dataset.pickId), action: 'click' });
  };
  document.addEventListener('click', opened);
  document.addEventListener('auxclick', opened); // the middle button
  window.addEventListener('online', () => flush(false));
  window.addEventListener('pagehide', () => flush(true));
  document.addEventListener('visibilitychange', () => { if (document.visibilityState === 'hidden') flush(true); });
})();
