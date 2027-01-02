// The card "On this device": it finds the state of this browser and turns web push on and off.
{
  const card = document.querySelector('[data-push]');
  const rows = [...card.querySelectorAll('[data-push-device]')];
  const token = card.querySelector('input[name=__RequestVerificationToken]').value;
  // The id of this browser's row. It still names the row after the browser has dropped its subscription.
  const KEPT = 'tokama.push-device';
  // What the card says once more after it has loaded itself again.
  const SAID = 'tokama.push-said';
  let registration;
  let mine; // the row of this browser, also one of an earlier subscription

  const show = (state) => {
    for (const element of card.querySelectorAll('[data-when]')) {
      element.hidden = !element.dataset.when.split(' ').includes(state);
    }
    // The list is about the other devices: with this one alone, "On" says it all.
    const listed = ['on', 'off', 'stopped'].includes(state) && rows.some((row) => row !== mine);
    card.querySelector('[data-push-devices]').hidden = !listed;
    for (const row of rows) {
      row.hidden = row === mine && state !== 'on';
    }
    if (state === 'on' && mine) {
      mine.querySelector('.row__meta').textContent = 'This device';
      mine.querySelector('.row__end').hidden = true;
    }
    card.hidden = false;
  };

  const say = (what, error) => {
    for (const notice of card.querySelectorAll('[data-push-said]')) {
      notice.hidden = notice.dataset.pushSaid !== what;
    }
    card.querySelector('[data-push-error]').textContent = error ?? '';
  };

  // Loads the page again, so that the server writes the list. Not a reload: after a mail form, that would send it again.
  const again = (said) => {
    if (said) {
      sessionStorage.setItem(SAID, said);
    }
    location.replace('/settings/notifications');
  };

  const call = async (method, path, body) => {
    const response = await fetch(`/api/push/devices${path}`, {
      method,
      headers: { 'Content-Type': 'application/json', 'X-Requested-With': 'tokama', RequestVerificationToken: token },
      body: body && JSON.stringify(body),
    });
    if (response.ok) {
      return response.status === 204 ? null : response.json();
    }
    const problem = await response.json().catch(() => null);
    throw Object.assign(new Error(problem?.detail ?? 'Tokama couldn’t do that. Reload the page and try again.'), {
      status: response.status,
      told: true,
    });
  };

  const bytes = (base64url) =>
    Uint8Array.from(atob(base64url.replaceAll('-', '+').replaceAll('_', '/')), (c) => c.charCodeAt(0));
  const sameKey = (subscription) =>
    new Uint8Array(subscription.options.applicationServerKey).join() === bytes(card.dataset.key).join();
  const hash = async (text) =>
    Array.from(new Uint8Array(await crypto.subtle.digest('SHA-256', new TextEncoder().encode(text))),
      (b) => b.toString(16).padStart(2, '0')).join('');

  const register = (subscription) => {
    const { endpoint, keys } = subscription.toJSON();
    const standalone = navigator.standalone === true || matchMedia('(display-mode: standalone)').matches;
    return call('POST', '', { endpoint, p256dh: keys.p256dh, auth: keys.auth, standalone });
  };

  // The state in which this browser can't have push at all, or nothing.
  const blocker = () => {
    // Not isSecureContext alone: it holds for http on localhost too, and Tokama turns push on over https only.
    if (!window.isSecureContext || location.protocol !== 'https:') {
      return 'no-https';
    }
    const ios = navigator.userAgent.match(/(?:iPhone OS|CPU OS) (\d+)_(\d+)/);
    if (ios && (ios[1] - 16 || ios[2] - 4) < 0) {
      return 'unsupported';
    }
    // Only iPhone and iPad have navigator.standalone, and a touch screen. In a tab there is no push.
    if (navigator.standalone === false && navigator.maxTouchPoints > 1) {
      return 'home-screen';
    }
    return 'serviceWorker' in navigator && 'PushManager' in window && 'Notification' in window ? null : 'unsupported';
  };

  const load = async () => {
    const blocked = blocker();
    if (blocked) {
      show(blocked);
      return;
    }
    // Its scope is its own folder, so navigator.serviceWorker.ready would never answer here.
    registration = await navigator.serviceWorker.register('/_content/Tokama/features/notifications/push-worker.js');
    let subscription = await registration.pushManager.getSubscription();
    const endpoint = subscription && await hash(subscription.endpoint);
    // A subscription for another key pair gets nothing: Tokama's data was replaced.
    const replaced = subscription && !sameKey(subscription);
    if (replaced) {
      await subscription.unsubscribe();
      subscription = null;
    }
    const own = rows.find((row) => row.dataset.hash === endpoint);
    const before = rows.find((row) => row.dataset.pushDevice === localStorage.getItem(KEPT));
    mine = own ?? before;
    if (own) {
      localStorage.setItem(KEPT, own.dataset.pushDevice);
    }
    if (Notification.permission === 'denied') {
      show('blocked');
    } else if (subscription && own && !own.dataset.stopped && Notification.permission === 'granted') {
      show('on');
      // The browser's current keys. A row that is gone or stopped is not sent again: only "Turn on" does that.
      register(subscription).catch(() => {});
    } else {
      show(replaced || own?.dataset.stopped || (!subscription && before) ? 'stopped' : 'off');
    }
    const said = sessionStorage.getItem(SAID);
    sessionStorage.removeItem(SAID);
    say(said);
  };

  const turnOn = async () => {
    // First of all: iPhone asks only while it still counts as the answer to a press.
    const permission = await Notification.requestPermission();
    if (permission !== 'granted') {
      show(permission === 'denied' ? 'blocked' : 'off');
      return;
    }
    if (!registration.active) {
      const worker = registration.installing ?? registration.waiting;
      await new Promise((resolve) => worker.addEventListener('statechange', () => worker.state === 'activated' && resolve()));
    }
    let subscription = await registration.pushManager.getSubscription();
    // One that stopped, or for another key pair, would only come back as it was.
    if (subscription && (mine?.dataset.stopped || !sameKey(subscription))) {
      await subscription.unsubscribe();
      subscription = null;
    }
    const made = !subscription;
    subscription ??= await registration.pushManager.subscribe({
      userVisibleOnly: true,
      applicationServerKey: bytes(card.dataset.key),
    });
    // An earlier subscription of this browser gets nothing more, and its row can hold the last free place.
    if (mine && mine.dataset.hash !== await hash(subscription.endpoint)) {
      await call('DELETE', `/${mine.dataset.pushDevice}`).catch(() => {});
    }
    let reply;
    try {
      reply = await register(subscription);
    } catch (error) {
      if (made) {
        await subscription.unsubscribe();
      }
      throw error;
    }
    localStorage.setItem(KEPT, reply.id);
    // A device that stopped meanwhile says so by itself.
    again({ sent: 'turned-on', failed: 'not-sent' }[reply.test]);
  };

  const turnOff = async () => {
    await call('DELETE', `/${mine.dataset.pushDevice}`);
    localStorage.removeItem(KEPT);
    const subscription = await registration.pushManager.getSubscription();
    await subscription?.unsubscribe();
    again();
  };

  const test = async () => {
    try {
      await call('POST', `/${mine.dataset.pushDevice}/test`);
      say('tested');
    } catch (error) {
      // Stopped or removed meanwhile: the page loads again and shows which.
      if (error.status !== 409 && error.status !== 404) {
        throw error;
      }
      again();
    }
  };

  // One thing at a time. What fails is said in the card.
  const press = (button, action) => button.addEventListener('click', async () => {
    const buttons = card.querySelectorAll('button');
    buttons.forEach((b) => { b.disabled = true; });
    say();
    try {
      await action();
    } catch (error) {
      say('failed', error.told ? error.message : 'That didn’t work. Check your connection and try again.');
    }
    buttons.forEach((b) => { b.disabled = false; });
  });

  press(card.querySelector('[data-push-on]'), turnOn);
  press(card.querySelector('[data-push-test]'), test);
  press(card.querySelector('[data-push-off]'), turnOff);
  for (const row of rows) {
    press(row.querySelector('[data-push-remove]'), async () => {
      await call('DELETE', `/${row.dataset.pushDevice}`);
      again();
    });
  }

  load().catch(() => show('unsupported'));
}
