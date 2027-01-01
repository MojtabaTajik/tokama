import { episodes } from './popup-episodes.js';
import { LEVEL, call, forget, inRange, keepLevel, levelOf, linkTo, pattern, reachable, read, sayWhichBrowser } from './tokama.js';

// One state at a time: each is a <template> in popup.html.
const view = document.getElementById('view');
const sentNote = document.getElementById('sent');
let savedId;
let savedAt; // the popup's own clock when the 201 arrived
let removedView = 'removed'; // what Undo says when it worked

// How long the server lets a save be undone.
const UNDO_MS = 10 * 60_000;
const slow = Symbol('slow');
let again; // what "Try again" repeats
let video; // a video without a transcript, for "Save the link only"
let site; // the address of the person's Tokama
let shownAt = -Infinity; // when the view on screen replaced another one

// The second click of a double click lands on the next view's button, so a view that replaces another one takes no
// press for this long. The view the popup opens with takes one at once.
const SETTLE_MS = 500;

function show(state, values = {}) {
  if (view.firstElementChild) settle();
  view.replaceChildren(document.getElementById(state).content.cloneNode(true));
  // textContent only: a page's title is not trusted.
  for (const [slot, value] of Object.entries(values)) view.querySelector(`[data-slot="${slot}"]`).textContent = value;
  linkTo(view, site);
  sentNote.hidden = !view.querySelector('[data-sent]');
  // The status line takes the focus: a screen reader reads it, and a held Enter key has no button to press.
  const status = view.querySelector('[role="status"]');
  if (status) {
    status.tabIndex = -1;
    status.focus();
  }
}

const settle = () => (shownAt = performance.now());

const json = (response) => response.json().catch(() => null);

// Stops waiting after the limit; a result that arrives later is thrown away.
const within = (ms, promise) => Promise.race([promise, new Promise((resolve) => setTimeout(resolve, ms, slow))]);

// Runs only after the click on Save: the page's text is not read before.
async function readTab() {
  try {
    const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
    const target = { tabId: tab.id };
    const watch = tab.url?.startsWith('https://www.youtube.com/watch?');
    await chrome.scripting.executeScript({ target, files: watch ? ['youtube.js'] : ['vendor/Readability.js', 'extract.js'] });
    const [{ result }] = await chrome.scripting.executeScript({ target, func: watch ? () => readVideo() : () => extract() });
    return result;
  } catch {
    return null; // a browser page, the store, or another page no extension may read
  }
}

async function refused(code) {
  await forget(code);
  show('refused');
}

const showUpdate = (level) => show(level < LEVEL ? 'update-app' : 'update-extension');

// The connection to use now, or null after showing why there is none.
async function usable() {
  const connection = await read();
  site = connection.address;
  if (!connection.code) {
    show('connect');
    return null;
  }
  if (!(await reachable(connection.address))) {
    show('no-permission');
    return null;
  }
  return connection;
}

// Null when something else than Tokama answered, or Tokama is at a level this extension does not know: the view says it.
// Every answer is judged by its level before its status.
async function judge(connection, response) {
  const level = levelOf(response);
  if (level === null) return { response: null };
  await keepLevel(connection.code, level);
  if (inRange(level)) return { response };
  showUpdate(level);
  return null;
}

const ask = async (connection, method, path, body) => judge(connection, await call(connection, method, path, body));

// Nothing at the stored address answered as Tokama does: it is off, or it has another address now.
function noAnswer(address) {
  show('unreachable', { text: `No answer from ${new URL(address).host}. Is Tokama running?` });
  view.querySelector('[data-moved]').hidden = false;
}

async function limited(response) {
  const limit = (await json(response))?.limit;
  if (!Number.isInteger(limit)) return show('busy');

  const seconds = Number(response.headers.get('Retry-After')) || 86_400;
  const [amount, unit] = seconds < 3600 ? [Math.max(1, Math.ceil(seconds / 60)), 'minute'] : [Math.round(seconds / 3600), 'hour'];
  const wait = `${seconds < 3600 ? 'in' : 'in about'} ${amount} ${unit}${amount === 1 ? '' : 's'}`;
  show('limit', {
    title: `That’s ${limit} saves today`,
    text: `${limit} a day is the most. You can save again ${wait}.`,
  });
}

async function save() {
  again = save;
  show('saving');
  // Chrome waits for the page to finish loading, which can be never.
  const page = await within(10_000, readTab());
  // A page that moved to another video while it was read has the same answer: try again once it is there.
  if (page === slow || page?.changed) return show('slow');
  if (!page) return show('cant');
  if (page.segments?.length === 0) {
    video = page;
    return show('no-transcript');
  }

  await send({ ...page, kind: page.segments ? 'video' : 'page' });
}

// The server keeps the address and the title, and writes no summary.
async function linkOnly() {
  again = linkOnly;
  show('saving');
  await send({ url: video.url, title: video.title, kind: 'page', text: '' });
}

async function send(body) {
  const connection = await usable();
  if (!connection) return;

  const answer = await ask(connection, 'POST', '/api/saves', body);
  if (!answer) return;
  const { response } = answer;
  switch (response?.status) {
    case 201: {
      const id = (await json(response))?.id;
      if (!Number.isInteger(id)) return show('unreachable');
      savedId = id;
      savedAt = Date.now();
      // The server's rule: under 200 readable characters the save is stored as a link.
      const text = body.segments?.map((segment) => segment.text).join(' ') ?? body.text;
      const readable = text.replace(/\s+/g, ' ').trim().length >= 200;
      return show(readable ? 'saved' : 'link', readable ? { page: body.title || new URL(body.url).host } : {});
    }
    case 200:
      // Not every 200 is Tokama's: a captive portal answers 200 to anything.
      return show((await json(response))?.state === 'already_saved' ? 'already' : 'unreachable');
    case 400:
      return show('cant');
    case 401:
      return refused(connection.code);
    case 413:
      return show('large');
    case 429:
      return limited(response);
    default:
      if (!response) return noAnswer(connection.address);
      // Tokama answered, so the sentence about the connection would be wrong.
      return show('unreachable', response.status >= 500 ? { text: 'Tokama couldn’t save this. Try again in a minute.' } : {});
  }
}

async function undo() {
  const connection = await usable();
  if (!connection) return;

  const answer = await ask(connection, 'DELETE', `/api/saves/${savedId}`);
  if (!answer) return;
  const { response } = answer;
  switch (response?.status) {
    case 204:
      return show(removedView);
    case 404:
      // Soon after the save it is gone: an earlier Undo arrived and only its answer was lost, or the reader deleted it.
      return show(Date.now() - savedAt < UNDO_MS ? removedView : 'undo-late');
    case 401:
      return refused(connection.code);
    default:
      return show('undo-failed', response?.status >= 500 ? { text: 'Tokama couldn’t remove this. Try again in a minute.' } : {});
  }
}

// The stored code is still good, only the permission is gone: ask for the stored address, first thing after the click.
async function allow(button) {
  const allowed = await chrome.permissions.request({ origins: [pattern(site)] }).catch(() => false);
  if (allowed) return open();
  button.disabled = false;
}

// Nothing is sent when the popup opens, except to see whether an update has put a level back in range.
async function open() {
  const connection = await usable();
  if (!connection) return;
  if (inRange(connection.level)) return ready();

  showUpdate(connection.level);
  const answer = await judge(connection, await sayWhichBrowser(connection));
  if (!answer?.response) return;
  if (answer.response.status === 401) return refused(connection.code);
  ready();
}

// Today's view at once; the sounds of the page are looked for behind it.
function ready() {
  show('ready');
  podcast.find();
}

const podcast = episodes({
  settle,
  ready: () => view.querySelector('[data-action="save"]') !== null,
  // Undo of an episode is the same request as of a page.
  undo: async (job) => {
    savedId = job.savedId;
    savedAt = job.savedAt;
    removedView = 'removed-episode';
    await undo();
  },
});

const actions = {
  save,
  linkOnly,
  retry: () => again(),
  undo,
  allow,
  ...podcast.actions,
  connect: () => chrome.runtime.openOptionsPage(),
  about: () => chrome.tabs.create({ url: `${site}/settings/about` }),
  extension: () => chrome.tabs.create({ url: `${site}/settings/extension` }),
};

document.querySelector('.popup').addEventListener('click', (event) => {
  // Also for "Open Saved", which is a link.
  if (performance.now() - shownAt < SETTLE_MS) return event.preventDefault();
  const button = event.target.closest('button[data-action]');
  if (!button) return;
  button.disabled = true; // one click, one request
  actions[button.dataset.action](button);
});

await podcast.jobs();
await open();
