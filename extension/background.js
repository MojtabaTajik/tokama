// The episodes that are being saved. The popup and offscreen.js send messages; this is the only one that writes the list
// (storage.local, "episodes"), sets the sign on the icon and talks to Tokama about an episode. Chrome ends it after
// about 30 seconds without events and starts it again at the next one, so nothing is kept in its memory alone.
//
// An episode's states: looking (does Tokama have it, or a ready transcript?), ask and asked (Chrome's permission for the
// sound's site: before and after the question), waiting, running, sending, saved, already, unsent (the text is kept),
// failed.
import { LEVEL, call, forget, inRange, keepLevel, levelOf, pattern, read } from './tokama.js';

const OFFSCREEN = 'offscreen.html';
// Work that must not overlap waits in a line of its own: one for the list, one for the hidden document. Nothing else
// waits: a slow answer about one episode holds no other up.
function line() {
  let turn = Promise.resolve();
  return (work) => (turn = turn.then(work, work));
}
const oneChange = line();
const oneDocument = line();

const list = async () => (await chrome.storage.local.get(['episodes'])).episodes ?? [];

function badge(jobs) {
  // The one that is being worked on comes first, whatever was pressed before it.
  const running = ['running', 'sending', 'waiting', 'looking'].map((state) => jobs.find((job) => job.state === state)).find(Boolean);
  const unseen = (...states) => jobs.some((job) => states.includes(job.state) && !job.seen);
  let sign = ['', '#1F5BFF'];
  if (running) {
    // 99 at most: a fourth character is tight on the icon, and "saved" has a sign of its own.
    const share = running.phase === 'text' && running.total ? Math.min(99, Math.floor(100 * running.done / running.total)) : null;
    sign = [share === null ? '…' : `${share}%`, '#1F5BFF'];
  } else if (unseen('failed', 'unsent', 'ask', 'asked')) {
    sign = ['!', '#A32D24'];
  } else if (unseen('saved', 'already')) {
    sign = ['✓', '#236642'];
  }
  chrome.action.setBadgeText({ text: sign[0] });
  chrome.action.setBadgeBackgroundColor({ color: sign[1] });
  chrome.action.setBadgeTextColor({ color: '#FFFFFF' });
}

const change = (edit) => oneChange(async () => {
  const jobs = edit(await list());
  await chrome.storage.local.set({ episodes: jobs });
  badge(jobs);
  return jobs;
});

// Changes one episode, if it is still there (it may have been cancelled meanwhile) and in the state that `from` names.
const set = (id, values, ...from) =>
  change((jobs) => jobs.map((job) => (job.id === id && (!from.length || from.includes(job.state)) ? { ...job, ...values } : job)));
const find = async (id) => (await list()).find((job) => job.id === id);
const done = (id, state, values = {}) => set(id, { state, seen: false, ...values });
const fail = (id, reason, values = {}) => done(id, 'failed', { reason, segments: undefined, ...values });

// Runs work on one episode, unless that work is already under way for it.
const busy = new Set();
async function once(work, id) {
  const key = `${work.name} ${id}`;
  if (busy.has(key)) return;
  busy.add(key);
  try {
    await work(id);
  } catch (error) {
    console.error(error);
  } finally {
    busy.delete(key);
  }
}

const working = () => chrome.runtime.getContexts({ contextTypes: ['OFFSCREEN_DOCUMENT'] }).then((found) => found.length > 0);

async function stopWork() {
  if (await working()) await chrome.offscreen.closeDocument();
}

// The hidden document, one for each running episode: closing it is Cancel. Closes the one whose episode is over and
// starts the next waiting one.
const pump = () => oneDocument(async () => {
  const running = (await list()).find((job) => job.state === 'running');
  if (running) {
    if (await working()) return;
    // Chrome closed the document: once more from the start.
    if (running.attempts < 3) await set(running.id, { state: 'waiting' }, 'running');
    else await fail(running.id, 'stopped');
  }
  await stopWork();
  const next = (await list()).find((job) => job.state === 'waiting');
  if (!next) return;
  await set(next.id, { state: 'running', phase: 'sound', done: 0, total: 0, attempts: (next.attempts ?? 0) + 1 });
  await chrome.offscreen.createDocument({ url: OFFSCREEN, reasons: ['WORKERS'], justification: 'Transcribe the sound of a podcast episode' });
});

// An answer of Tokama about an episode: its level, status and body. Level null: something else answered, or nothing.
async function ask(connection, body) {
  const response = await call(connection, 'POST', '/api/saves/episodes', body);
  const level = levelOf(response);
  if (level === null) return { level };
  await keepLevel(connection.code, level);
  return { level, status: response.status, body: await response.json().catch(() => null) };
}

// Why an answer that is not "saved" stops the episode.
async function refusal(connection, answer) {
  if (answer.level === null || answer.status >= 500) return { why: 'unreachable' };
  // As the popup's showUpdate: a higher level means that the extension is the old one.
  if (!inRange(answer.level)) return { why: answer.level < LEVEL ? 'outdated' : 'extension' };
  if (answer.status === 404) return { why: 'outdated' };
  if (answer.status === 401) {
    await forget(connection.code);
    return { why: 'refused' };
  }
  if (answer.status === 429) return { why: 'limit', limit: answer.body?.limit };
  return { why: answer.status === 400 ? 'rejected' : 'unreachable' };
}

const payload = ({ url, sound, title, seconds, feeds }) =>
  ({ url, sound, title, duration: seconds || undefined, feeds: feeds?.length ? feeds : undefined });

// Takes a 201 or an "already saved"; false for anything else.
async function accepted(id, answer) {
  if (!inRange(answer.level)) return false;
  if (answer.status === 201 && Number.isInteger(answer.body?.id)) {
    await done(id, 'saved', { savedId: answer.body.id, savedAt: Date.now(), segments: undefined });
    return true;
  }
  if (answer.status === 200 && answer.body?.state === 'already_saved') {
    await done(id, 'already', { segments: undefined });
    return true;
  }
  return false;
}

// Asks Tokama before any sound is loaded, and then whether this browser can load it.
async function look(id) {
  const job = await find(id);
  const connection = await read();
  if (!job) return;
  if (!connection.code) return fail(id, 'refused');
  const answer = await ask(connection, payload(job.episode));
  if (answer.status === 201 && inRange(answer.level)) await set(id, { ready: true });
  if (await accepted(id, answer)) return;
  if (answer.status !== 200 || answer.body?.state !== 'no_transcript' || !inRange(answer.level)) {
    const { why, ...values } = await refusal(connection, answer);
    return fail(id, why, values);
  }
  // The page already says that it is too long: nothing is loaded. offscreen.js asks the sound itself.
  if (job.episode.seconds > 6 * 3600) return fail(id, 'long');
  await reach(id);
}

// Whether the site lets this browser load the sound. Without asking anybody where it does; else Chrome's permission for
// that one site.
async function reach(id) {
  const job = await find(id);
  if (!job) return;
  const stop = new AbortController();
  const timer = setTimeout(() => stop.abort(), 10_000);
  let status = null;
  try {
    status = (await fetch(job.episode.sound, { credentials: 'omit', referrerPolicy: 'no-referrer', signal: stop.signal })).status;
  } catch {
    // Refused by the browser's rules, or no answer.
  } finally {
    clearTimeout(timer);
    stop.abort(); // only the status was wanted
  }
  if (status >= 200 && status < 300) {
    await set(id, { state: 'waiting' }, 'looking');
    return pump();
  }
  if (status === null && !(await chrome.permissions.contains({ origins: [pattern(job.episode.sound)] }))) {
    return set(id, { state: 'ask', seen: false, host: new URL(job.episode.sound).hostname }, 'looking');
  }
  return fail(id, 'load');
}

// Sends the finished text. It stays in the list until Tokama has it.
async function send(id) {
  const job = await find(id);
  if (!job?.segments) return;
  await set(id, { state: 'sending' });
  const connection = await read();
  if (!connection.code) return done(id, 'unsent', { why: 'refused' });
  const answer = await ask(connection, { ...payload(job.episode), segments: job.segments });
  if (await accepted(id, answer)) return;
  const { why, ...values } = await refusal(connection, answer);
  await done(id, 'unsent', { why, ...values });
}

async function add(episode) {
  let id;
  await change((jobs) => {
    // A second press while it is under way starts nothing.
    const underWay = ['looking', 'waiting', 'running', 'sending'];
    if (jobs.some((job) => job.episode.sound === episode.sound && underWay.includes(job.state))) return jobs;
    id = crypto.randomUUID();
    return [
      // Its earlier entry goes: one for each sound. Others that are over and seen go too.
      ...jobs.filter((job) => job.episode.sound !== episode.sound && !(job.seen && ['saved', 'already', 'failed'].includes(job.state))),
      { id, episode, state: 'looking' },
    ];
  });
  // Not awaited: the popup has its answer once the episode is in the list.
  if (id) once(look, id);
}

// What happened while this worker was not there, once for each start. storage.session lasts as long as the browser runs
// with the extension loaded: without its mark, the browser was closed (or the extension was reloaded) and the work is
// gone.
const started = (async () => {
  const { alive } = await chrome.storage.session.get(['alive']);
  await chrome.storage.session.set({ alive: true });
  if (alive) return;
  await change((jobs) => jobs
    .filter((job) => job.state !== 'ask' && job.state !== 'asked')
    .map((job) => (['looking', 'waiting', 'running'].includes(job.state)
      ? { ...job, state: 'failed', reason: 'closed', seen: false }
      : job)));
})();

// Takes up what stopped with an earlier worker or a closed document.
async function recover() {
  await started;
  for (const job of await list()) {
    if (job.state === 'looking') once(look, job.id);
    if (job.state === 'sending') once(send, job.id);
  }
  await change((jobs) => jobs);
  await pump();
}

const commands = {
  save: ({ episode }) => add(episode),
  // The popup is about to let Chrome ask.
  asked: ({ id }) => set(id, { state: 'asked' }, 'ask'),
  cancel: async ({ id }) => {
    await change((jobs) => jobs.filter((job) => job.id !== id));
    await pump();
  },
  retry: async ({ id }) => {
    const job = await find(id);
    if (job?.state === 'unsent') once(send, id);
    if (job?.state === 'failed') {
      await set(id, { state: 'looking', attempts: 0, reason: undefined, done: 0, total: 0 }, 'failed');
      once(look, id);
    }
  },
  // The popup showed what is over.
  seen: ({ ids }) => change((jobs) => jobs.map((job) => (ids.includes(job.id) ? { ...job, seen: true } : job))),
  open: recover,
};

const work = {
  job: async () => {
    const job = (await list()).find((job) => job.state === 'running');
    return job ? { id: job.id, sound: job.episode.sound } : {};
  },
  progress: ({ id, phase, done: part, total }) => set(id, { phase, done: part ?? 0, total: total ?? 0 }, 'running').then(() => ({})),
  // Kept before it is sent: from here on nothing that closes loses it.
  text: async ({ id, segments, seconds }) => {
    await change((jobs) => jobs.map((job) => (job.id === id && job.state === 'running'
      ? { ...job, state: 'sending', segments, episode: { ...job.episode, seconds } }
      : job)));
    once(send, id);
    pump();
    return {};
  },
  failed: async ({ id, reason }) => {
    if ((await find(id))?.state === 'running') await fail(id, reason);
    pump();
    return {};
  },
};

chrome.runtime.onMessage.addListener((message, sender, reply) => {
  // Only this extension's own pages: no page of the web can send here.
  if (sender.id !== chrome.runtime.id || message?.to !== 'background') return false;
  const run = message.type ? work[message.type] : commands[message.cmd];
  if (!run) return false;
  started.then(() => run(message)).then((answer) => reply(answer ?? {}), (error) => {
    console.error(error);
    reply({});
  });
  return true;
});

// Chrome's question for a site can close the popup: the answer "Allow" arrives here.
chrome.permissions.onAdded.addListener(async () => {
  await started;
  for (const job of await list()) {
    if ((job.state === 'ask' || job.state === 'asked') &&
        (await chrome.permissions.contains({ origins: [pattern(job.episode.sound)] }))) {
      await set(job.id, { state: 'waiting' }, 'ask', 'asked');
    }
  }
  await pump();
});

// So that the browser's start runs this file, and the sign on the icon says what happened.
chrome.runtime.onStartup.addListener(() => {});
recover();
