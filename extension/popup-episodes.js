// The popup's part for podcast episodes: the sounds of the page, and the box about the one that is being saved. The
// work itself is background.js and offscreen.js; this only shows the list they keep and sends them what was pressed.
import { pattern } from './tokama.js';

const NOTE = 'Saving sends the address, title and text to Tokama, never the sound. Your next digest summarizes it with AI, on your own API key.';
const OVER = ['saved', 'already', 'failed'];

const send = (cmd, values = {}) => chrome.runtime.sendMessage({ to: 'background', cmd, ...values });

const clone = (id) => document.getElementById(id).content.firstElementChild.cloneNode(true);

// An element with its class, its text (never markup: a page's names are not trusted) and what is inside.
function make(tag, className, text, ...inside) {
  const element = document.createElement(tag);
  if (className) element.className = className;
  if (text) element.textContent = text;
  element.append(...inside.filter(Boolean));
  return element;
}

function button(label, action, id, look = '') {
  const element = make('button', `button${look}`, label);
  element.type = 'button';
  element.dataset.action = action;
  if (id !== undefined) element.dataset.id = id;
  return element;
}

const link = (label, action) => {
  const element = button(label, action);
  element.className = 'popup__link';
  return element;
};

// As the app writes lengths (Shared/Text/LengthText.cs): 52 min, 1 h, 1 h 22 min.
function played(minutes) {
  if (minutes < 60) return `${minutes} min`;
  return minutes % 60 ? `${Math.floor(minutes / 60)} h ${minutes % 60} min` : `${minutes / 60} h`;
}

const length = (seconds) => (Math.round(seconds / 60) ? played(Math.round(seconds / 60)) : '');

// "12 of 52 min"; from an hour on each side has its unit: "12 min of 1 h 22 min".
function share(done, total) {
  const [at, all] = [Math.floor(done / 60), Math.ceil(total / 60)];
  return all < 60 ? `${at} of ${all} min` : `${played(at)} of ${played(all)}`;
}

// Under a title: the length behind the headphones; in a list the one that is playing says so instead.
const meta = (seconds) => (length(seconds) ? make('p', 'popup__meta', '', clone('icon-sound'), make('span', '', length(seconds))) : null);

function rowMeta({ seconds, playing }) {
  const now = playing ? make('span', 'popup__now', '', clone('icon-play'), make('span', '', 'Playing')) : null;
  return now || length(seconds)
    ? make('p', 'popup__meta', '', now, length(seconds) ? make('span', '', length(seconds)) : null)
    : null;
}

const saves = (limit) => (Number.isInteger(limit) ? `That’s ${limit} saves today` : 'Too many requests');

// What the box says for one episode: [tone, icon, title, text, buttons, bar].
function words(job, waiting) {
  const { state, id } = job;
  const cancel = button('Cancel', 'cancelEpisode', id);
  const again = (label) => button(label, 'retryEpisode', id);
  if (state === 'looking') return ['', 'busy', 'Looking for a transcript…', '', []];
  if (state === 'sending') return ['', 'busy', 'Saving…', 'Keep the browser open.', []];
  if (state === 'waiting') return ['', 'busy', 'Waiting', 'Keep the browser open until they are done.', [cancel]];
  if (state === 'running') {
    const more = waiting
      ? `${waiting} more ${waiting === 1 ? 'is' : 'are'} waiting. Keep the browser open until they are done.`
      : 'You can close this window. Keep the browser open until it is done.';
    if (job.phase === 'model') {
      const mb = (bytes) => Math.round(bytes / 1e6);
      return ['', 'busy', `Getting ready: ${mb(job.done)} of ${mb(job.total)} MB`, 'Only the first time. Keep the browser open.', [cancel], job.done / job.total];
    }
    if (job.phase === 'text') {
      return ['', 'busy', `Transcribing: ${share(job.done, job.total)}`, more, [cancel], job.done / job.total];
    }
    return ['', 'busy', 'Getting ready', 'Keep the browser open.', [cancel]];
  }
  if (state === 'asked') {
    return ['warn', 'warn', 'Not saved', `Chrome didn’t let Tokama read sound from ${job.host}.`,
      [button('Ask again', 'allowSound', id), button('Cancel', 'cancelEpisode', id, ' button--quiet')]];
  }
  const open = () => {
    const element = make('a', 'button button--primary', 'Open Saved');
    element.dataset.site = '/saved';
    element.target = '_blank';
    element.rel = 'noopener';
    return element;
  };
  if (state === 'saved') {
    const undo = button('Undo', 'undoEpisode', id, ' button--quiet');
    undo.prepend(clone('icon-undo'));
    return ['ok', 'ok', 'Saved', job.ready ? 'The podcast had a transcript ready.' : '', [open(), undo]];
  }
  if (state === 'already') return ['', 'info', 'Already saved', 'This episode is in your Saved list or its archive.', [open()]];
  if (state === 'unsent') {
    const why = {
      unreachable: 'Tokama couldn’t be reached.',
      outdated: 'Tokama needs an update.',
      extension: 'The extension needs an update.',
      refused: 'This browser isn’t connected any more.',
      limit: `${saves(job.limit)}.`,
      rejected: 'Tokama didn’t accept it.',
    }[job.why];
    return ['danger', 'danger', 'Transcribed, but not saved yet', `${why} The text is kept.`,
      [again('Try again'), button('Discard', 'cancelEpisode', id, ' button--quiet')]];
  }
  switch (job.reason) {
    case 'load':
      return ['danger', 'danger', 'Not saved', 'The sound couldn’t be loaded. The site may be down, or it is protected.', [again('Try again')]];
    case 'large':
      return ['warn', 'warn', 'Not saved', 'This sound file is larger than 300 MB. That’s too large to save.', []];
    case 'extension':
      return ['warn', 'warn', 'Update the extension', 'Your Tokama is newer than this extension. Update the extension, then save again.', []];
    case 'long':
      return ['warn', 'warn', 'Not saved', 'This episode is longer than 6 hours. That’s too long to save.', []];
    case 'format':
      return ['warn', 'warn', 'Not saved', 'This sound format isn’t supported yet.', []];
    case 'language':
      return ['warn', 'warn', 'Not saved', 'Tokama can’t transcribe this language yet.', []];
    case 'nospeech':
      return ['warn', 'warn', 'Not saved', 'No speech was found in this sound.', []];
    case 'model':
      return ['danger', 'danger', 'Not saved', 'The listening model couldn’t be fetched. Check your connection and try again.', [again('Try again')]];
    case 'closed':
      return ['danger', 'danger', 'Not saved', 'The browser was closed before it was done.', [again('Start again')]];
    case 'outdated':
      return ['warn', 'warn', 'Tokama needs an update', 'Saving an episode needs a newer Tokama on your server.', []];
    case 'refused':
      return ['warn', 'warn', 'This browser isn’t connected any more', 'The connection was removed in your Tokama’s settings. Connect again to save.', [button('Connect', 'connect', undefined, ' button--primary')]];
    case 'limit':
      return Number.isInteger(job.limit)
        ? ['warn', 'warn', saves(job.limit), 'You can save again later.', []]
        : ['warn', 'warn', 'Not saved', 'Too many requests. You can save again later.', []];
    case 'rejected':
      return ['warn', 'warn', 'Not saved', 'Tokama didn’t accept this episode.', []];
    case 'unreachable':
      return ['danger', 'danger', 'Not saved', 'Tokama couldn’t be reached. Check your connection and try again.', [again('Try again')]];
    default:
      return ['danger', 'danger', 'Not saved', 'Transcribing stopped before it was done.', [again('Start again')]];
  }
}

function box(job, waiting) {
  // The question comes before anything happens: no box, the episode itself with one sentence.
  if (job.state === 'ask') {
    const host = make('strong', '', job.host);
    const sentence = make('p', 'popup__text', 'Chrome will ask if Tokama may read sound from ');
    sentence.append(host, '. Choose “Allow”.');
    return make('div', 'popup__episode', '',
      make('p', 'popup__title', job.episode.title), meta(job.episode.seconds), sentence,
      make('div', 'popup__actions', '', button('Continue', 'allowSound', job.id, ' button--primary'), button('Cancel', 'cancelEpisode', job.id, ' button--quiet')));
  }
  const [tone, icon, title, text, buttons, bar] = words(job, waiting);
  const body = make('div', 'notice__body', '', make('p', 'notice__title', title));
  if (bar >= 0) {
    const progress = make('progress', 'popup__bar');
    progress.value = bar;
    body.append(progress);
  }
  body.append(make('p', 'popup__name', job.episode.title));
  if (text) body.append(make('p', 'notice__text', text));
  if (buttons.length) body.append(make('div', 'notice__actions', '', ...buttons));
  const notice = make('div', `notice notice--block${tone && ` notice--${tone}`}`, '', clone(`icon-${icon}`), body);
  notice.setAttribute('role', 'status');
  return notice;
}

// settle: a view that replaces another takes no press for a moment. ready: the popup's own "Save this page" is on
// screen, so the sounds may take its place. undo: removes a saved episode.
export function episodes({ settle, ready, undo }) {
  const area = document.getElementById('job');
  const view = document.getElementById('view');
  const note = document.getElementById('sent');
  const shown = new Set(); // episodes whose end this popup showed: they stay while it is open
  let jobs = [];
  let page = null; // what sounds.js found
  let site;
  let last = ''; // what is drawn: a step that only moves the numbers replaces nothing
  let asking; // the episode whose question Chrome is showing now

  const jobOf = (sound) => jobs.find((job) => job.episode.sound === sound);

  // The one box: a question the reader has to answer, else the one being worked on, else what ended since last looked.
  function choose() {
    const here = (job) => page?.sounds.some((sound) => sound.sound === job.episode.sound);
    const first = (...states) => jobs.filter((job) => states.includes(job.state)).sort((a, b) => here(b) - here(a))[0];
    return first('ask') ?? first('running', 'sending', 'looking') ??
      jobs.findLast((job) => job.state === 'unsent' || job.state === 'asked' || (OVER.includes(job.state) && (!job.seen || shown.has(job.id)))) ??
      first('waiting');
  }

  // What stands beside a sound: its Save, or what became of it.
  function beside(job, i, title) {
    // In a list every button has the same word: a screen reader hears which episode it is for.
    const about = (element) => {
      element.setAttribute('aria-label', `${element.textContent}: ${title}`);
      return element;
    };
    const said = (text, ...inside) => make('span', 'popup__state', text, ...inside);
    switch (job?.state) {
      case 'waiting':
        return said('Waiting ', about(button('Cancel', 'cancelEpisode', job.id, ' button--quiet button--sm')));
      case 'running':
        return said('Transcribing');
      case 'looking':
      case 'sending':
        return said('Saving…');
      case 'unsent':
        return said('Not saved yet');
      case 'saved':
      case 'already':
        return said('Saved');
      default:
        return about(button('Save', 'saveEpisode', i, ' button--sm'));
    }
  }

  const named = (sound) => make('div', 'popup__episode', '', make('p', 'popup__name', sound.title), rowMeta(sound));

  // boxed: the episode that the box above shows, which needs no second mention.
  function sounds(boxed) {
    const textOnly = link('Save only the page’s text', 'save');
    textOnly.dataset.sent = '';
    if (page.sounds.length > 1) {
      const head = make('p', 'popup__title', `${page.sounds.length} episodes on this page`);
      const list = make('ul', 'popup__list', '', ...page.sounds.map((sound, i) =>
        make('li', 'popup__row', '', named(sound), beside(jobOf(sound.sound), i, sound.title))));
      const more = page.more ? make('p', 'popup__state', 'Only the first 20 are listed.') : null;
      return [head, list, more, textOnly];
    }
    const [sound] = page.sounds;
    const job = jobOf(sound.sound);
    if (job && job === boxed) return [textOnly];
    const title = make('div', 'popup__episode', '', make('p', 'popup__title', sound.title), meta(sound.seconds));
    if (job && !['failed', 'ask', 'asked'].includes(job.state)) return [title, beside(job, 0, sound.title), textOnly];
    return [title, button('Save this episode', 'saveEpisode', 0, ' button--primary button--lg button--block'), textOnly];
  }

  function draw() {
    const chosen = choose();
    // Until Chrome's question is answered, nothing says how it ended.
    const job = chosen?.state === 'asked' && chosen.id === asking ? { ...chosen, state: 'ask' } : chosen;
    const waiting = jobs.filter((other) => other.state === 'waiting' && other !== chosen).length;
    const key = JSON.stringify([
      job && [job.id, job.state, job.phase, job.reason, job.why, Boolean(job.total), waiting],
      page?.sounds.map((sound) => jobOf(sound.sound)?.state),
    ]);
    const drawn = job ? box(job, waiting) : null;
    // A step of the progress: only its words and its bar change, so that a press, the focus and the list's place stay.
    if (key === last) {
      if (job?.state === 'running') {
        area.querySelector('.notice__title').textContent = drawn.querySelector('.notice__title').textContent;
        if (job.total) area.querySelector('progress').value = job.done / job.total;
      }
      return;
    }
    if (last) settle();
    last = key;
    area.replaceChildren(...(drawn ? [drawn] : []));
    // The question stands alone: the press it waits for is the next thing to do.
    area.parentElement.classList.toggle('popup--asking', job?.state === 'ask');
    for (const a of area.querySelectorAll('a[data-site]')) a.href = site + a.dataset.site;
    if (page?.sounds.length && ready()) {
      view.replaceChildren(...sounds(chosen).filter(Boolean));
      note.textContent = NOTE;
      note.hidden = false;
    }
    // Shown: the sign on the icon has done its work.
    if (chosen && [...OVER, 'ask', 'asked'].includes(chosen.state) && !chosen.seen) {
      shown.add(chosen.id);
      send('seen', { ids: [chosen.id] });
    }
  }

  const press = (work) => (element) => work(element.dataset.id, element);

  chrome.storage.onChanged?.addListener((changes, area) => {
    if (area !== 'local' || !changes.episodes) return;
    jobs = changes.episodes.newValue ?? [];
    draw();
  });

  return {
    // The box, from the list as it is.
    async jobs() {
      const stored = await chrome.storage.local.get(['episodes', 'address']);
      jobs = stored.episodes ?? [];
      site = stored.address;
      if (!jobs.length) return;
      draw();
      // A worker that was away looks at what became of them.
      send('open');
    },

    // The sounds of the page in the tab. A video page has its own way, and a page no extension may read has none.
    async find() {
      try {
        const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
        if (tab.url?.startsWith('https://www.youtube.com/')) return;
        const target = { tabId: tab.id };
        await chrome.scripting.executeScript({ target, files: ['sounds.js'] });
        const [{ result }] = await chrome.scripting.executeScript({ target, func: () => findSounds() });
        if (!result?.sounds?.length || !ready()) return;
        page = result;
      } catch {
        return;
      }
      settle();
      draw();
    },

    actions: {
      saveEpisode: press((index) => {
        const sound = page.sounds[Number(index)];
        return send('save', { episode: { url: page.url, sound: sound.sound, title: sound.title, seconds: sound.seconds, feeds: page.feeds } });
      }),
      // Chrome asks only while the click still counts: nothing is awaited before.
      allowSound: press(async (id, element) => {
        const job = jobs.find((one) => one.id === id);
        const answer = chrome.permissions.request({ origins: [pattern(job.episode.sound)] }).catch(() => false);
        asking = id;
        send('asked', { id });
        await answer;
        asking = undefined;
        element.disabled = false;
        draw();
      }),
      cancelEpisode: press((id) => send('cancel', { id })),
      retryEpisode: press((id) => send('retry', { id })),
      undoEpisode: press(async (id) => {
        const job = jobs.find((one) => one.id === id);
        await send('cancel', { id });
        shown.delete(id);
        page = null;
        await undo(job);
      }),
    },
  };
}
