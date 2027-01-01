// The episodes that are being saved. The popup and offscreen.js send messages; this is the only one that writes the list
// (storage.local, "episodes"), sets the sign on the icon and talks to Tokama about an episode. Chrome ends it after
// about 30 seconds without events and starts it again at the next one, so nothing is kept in its memory alone.
//
// An episode's states: looking (does Tokama have it, or a ready transcript?), ask and asked (Chrome's permission for the
// sound's site: before and after the question), waiting, running, sending, saved, already, unsent (the text is kept),
// failed.
import { call, forget, inRange, keepLevel, levelOf, pattern, read } from './tokama.js';

const OFFSCREEN = 'offscreen.html';
let turn = Promise.resolve();
// One change of the list at a time.
const serial = (work) => (turn = turn.then(work, work));

const list = async () => (await chrome.storage.local.get(['episodes'])).episodes ?? [];

function badge(jobs) {
  // The one that is being worked on comes first, whatever was pressed before it.
  const running = ['running', 'sending', 'waiting', 'looking'].map((state) => jobs.find((job) => job.state === state)).find(Boolean);
  const unseen = (...states) => jobs.some((job) => states.includes(job.state) && !job.seen);
  let sign = ['', '#1F5BFF'];
  if (running) {
    // 99 at most: "100%" is too wide for the icon, and "saved" is another sign.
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

async function change(edit) {
  const jobs = edit(await list()) ?? [];
  await chrome.storage.local.set({ episodes: jobs });
  badge(jobs);
  return jobs;
}

// Changes one episode, if it is still there: it may have been cancelled meanwhile.
const set = (id, values) => change((jobs) => jobs.map((job) => (job.id === id ? { ...job, ...values } : job)));
const find = async (id) => (await list()).find((job) => job.id === id);
const done = (id, state, values = {}) => set(id, { state, seen: false, ...values });
const fail = (id, reason, values = {}) => done(id, 'failed', { reason, segments: undefined, ...values });

const working = () => chrome.runtime.getContexts({ contextTypes: ['OFFSCREEN_DOCUMENT'] }).then((found) => found.length > 0);

async function stopWork() {
  if (await working()) await chrome.offscreen.closeDocument();
}

// Starts the next waiting episode when none is being worked on. One document for each: closing it is Cancel.
async function pump() {
  const jobs = await list();
  if (jobs.some((job) => job.state === 'running')) return;
  const next = jobs.find((job) => job.state === 'waiting');
  if (!next) return;
  await stopWork();
  await set(next.id, { state: 'running', phase: 'sound', done: 0, total: 0, attempts: (next.attempts ?? 0) + 1 });
  await chrome.offscreen.createDocument({ url: OFFSCREEN, reasons: ['WORKERS'], justification: 'Transcribe the sound of a podcast episode' });
}

// An answer of Tokama about an episode: its level, status and body. Level null: something else answered, or nothing.
async function ask(connection, body) {
  const response = await call(connection, 'POST', '/api/saves/episodes', body);
  const level = levelOf(response);
  if (level === null) return { level };
  await keepLevel(connection.code, level);
  return {
    level, status: response.status, retry: response.headers.get('Retry-After'),
    body: await response.json().catch(() => null),
  };
}

// Why an answer that is not "saved" stops the episode.
async function refusal(connection, answer) {
  if (answer.level === null || answer.status >= 500) return { why: 'unreachable' };
  if (!inRange(answer.level) || answer.status === 404) return { why: 'outdated' };
  if (answer.status === 401) {
    await forget(connection.code);
    return { why: 'refused' };
  }
  if (answer.status === 429) return { why: 'limit', limit: answer.body?.limit, retry: Number(answer.retry) || 0 };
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
  if (answer.status === 201) await set(id, { ready: true });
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
    await set(id, { state: 'waiting' });
    return pump();
  }
  if (status === null && !(await chrome.permissions.contains({ origins: [pattern(job.episode.sound)] }))) {
    return set(id, { state: 'ask', seen: false, host: new URL(job.episode.sound).hostname });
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
  const id = crypto.randomUUID();
  await change((jobs) => [
    // Its earlier entry goes: one for each sound. Others that are over and seen go too.
    ...jobs.filter((job) => job.episode.sound !== episode.sound && !(job.seen && ['saved', 'already', 'failed'].includes(job.state))),
    { id, episode, state: 'looking' },
  ]);
  await look(id);
}

// What happened while this worker was not there. storage.session lasts as long as the browser runs with the extension
// loaded: without its mark, the browser was closed (or the extension was reloaded) and the work is gone.
async function recover() {
  const { alive } = await chrome.storage.session.get(['alive']);
  await chrome.storage.session.set({ alive: true });
  const jobs = await list();
  if (!alive) {
    await change(() => jobs
      .filter((job) => job.state !== 'ask' && job.state !== 'asked')
      .map((job) => (['looking', 'waiting', 'running'].includes(job.state)
        ? { ...job, state: 'failed', reason: 'closed', seen: false }
        : job)));
  } else {
    const running = jobs.find((job) => job.state === 'running');
    // Chrome closed the document: once more from the start.
    if (running && !(await working())) {
      if (running.attempts < 3) await set(running.id, { state: 'waiting' });
      else await fail(running.id, 'stopped');
    }
    for (const job of jobs.filter((job) => job.state === 'looking')) await look(job.id);
  }
  for (const job of await list()) if (job.state === 'sending') await send(job.id);
  badge(await list());
  await pump();
}

const commands = {
  save: ({ episode }) => add(episode),
  // The popup is about to let Chrome ask.
  asked: ({ id }) => set(id, { state: 'asked' }),
  cancel: async ({ id }) => {
    const job = await find(id);
    await change((jobs) => jobs.filter((other) => other.id !== id));
    if (job?.state === 'running') await stopWork();
    await pump();
  },
  retry: async ({ id }) => {
    const job = await find(id);
    if (job?.state === 'unsent') return send(id);
    if (job) {
      await set(id, { state: 'looking', attempts: 0, reason: undefined, done: 0, total: 0 });
      await look(id);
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
  progress: async ({ id, phase, done: part, total }) => {
    if ((await find(id))?.state === 'running') await set(id, { phase, done: part ?? 0, total: total ?? 0 });
    return {};
  },
  // Kept before it is sent: from here on nothing that closes loses it.
  text: async ({ id, segments, seconds }) => {
    const job = await find(id);
    if (job?.state === 'running') {
      await set(id, { state: 'sending', segments, episode: { ...job.episode, seconds } });
      serial(async () => {
        await stopWork();
        await send(id);
        await pump();
      });
    }
    return {};
  },
  failed: async ({ id, reason }) => {
    if ((await find(id))?.state === 'running') {
      await fail(id, reason);
      serial(async () => {
        await stopWork();
        await pump();
      });
    }
    return {};
  },
};

chrome.runtime.onMessage.addListener((message, sender, reply) => {
  // Only this extension's own pages: no page of the web can send here.
  if (sender.id !== chrome.runtime.id || message?.to !== 'background') return false;
  const run = message.type ? work[message.type] : commands[message.cmd];
  if (!run) return false;
  serial(() => run(message)).then((answer) => reply(answer ?? {}), (error) => {
    console.error(error);
    reply({});
  });
  return true;
});

// Chrome's question for a site can close the popup: the answer "Allow" arrives here.
chrome.permissions.onAdded.addListener(() => serial(async () => {
  for (const job of await list()) {
    if ((job.state === 'ask' || job.state === 'asked') &&
        (await chrome.permissions.contains({ origins: [pattern(job.episode.sound)] }))) {
      await set(job.id, { state: 'waiting' });
    }
  }
  await pump();
}));

// So that the browser's start runs this file, and the sign on the icon says what happened.
chrome.runtime.onStartup.addListener(() => {});
serial(recover);
