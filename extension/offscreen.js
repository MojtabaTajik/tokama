// The work on one episode, in a document nobody sees: load the sound, decode it piece by piece, let the recognizer in
// recognizer/engine.js hear it, and hand the text to background.js. It knows nothing of the person's Tokama.
import { frames } from './recognizer/mp3.js';

const LIMIT = 300 * 1024 * 1024; // bytes of sound
const PIECE = 1200; // frames, about half a minute
const OVERLAP = 12; // frames before a piece that only fill the decoder
const LONGEST = 6 * 3600; // seconds of sound

class Failure extends Error {
  constructor(reason) {
    super(reason);
    this.reason = reason;
  }
}

// The service worker may have been ended meanwhile: a message starts it again, and one that got no answer goes again.
async function tell(message) {
  for (let tries = 0; ; tries++) {
    try {
      const answer = await chrome.runtime.sendMessage({ to: 'background', ...message });
      if (answer !== undefined || tries >= 5) return answer;
    } catch (error) {
      if (tries >= 5) throw error;
    }
    await new Promise((done) => setTimeout(done, 500));
  }
}

// The sound as the site gives it to this browser: no cookies, no pretended name. It stops when nothing arrives for a
// minute.
async function load(address) {
  const stop = new AbortController();
  let timer;
  const wait = () => {
    clearTimeout(timer);
    timer = setTimeout(() => stop.abort(), 60_000);
  };
  try {
    wait();
    const response = await fetch(address, { credentials: 'omit', referrerPolicy: 'no-referrer', signal: stop.signal });
    if (!response.ok) throw new Failure('load');
    // Where the site says the size first, nothing of a file that is too large is loaded.
    if (Number(response.headers.get('Content-Length')) > LIMIT) throw new Failure('large');
    const parts = [];
    let size = 0;
    for await (const part of response.body) {
      wait();
      size += part.length;
      if (size > LIMIT) throw new Failure('large');
      parts.push(part);
    }
    return new Blob(parts);
  } catch (error) {
    throw error instanceof Failure ? error : new Failure('load');
  } finally {
    clearTimeout(timer);
    stop.abort(); // what is left of a file that was given up
  }
}

// Fragments of a few words are many in a long episode. Spans of about 220 characters, each with the second where it
// starts, as for a video. Tokama's limits: 1,000 characters a span, 5,000 spans, 1 MB a request.
function merge(segments) {
  const merged = [];
  for (const { start, text } of segments) {
    const t = Math.floor(start);
    for (const part of text.toWellFormed().match(/.{1,1000}(\s|$)|.{1,1000}/gsu) ?? []) {
      const last = merged.at(-1);
      if (last && last.text.length + part.length + 1 <= 220) last.text += ` ${part.trim()}`;
      else merged.push({ t, text: part.trim() });
    }
  }
  let size = 0;
  return merged.slice(0, 5000).filter(({ text }) => (size += new TextEncoder().encode(JSON.stringify(text)).length + 20) < 950_000);
}

async function transcribe(id, address) {
  await tell({ type: 'progress', id, phase: 'sound' });
  const blob = await load(address);
  const file = await frames(blob);
  if (!file) throw new Failure('format');
  // Before the model is fetched or runs.
  if (file.seconds > LONGEST) throw new Failure('long');

  const engine = new Worker('recognizer/engine.js', { type: 'module' });
  let told = 0;
  // Often enough for the popup and the icon, and for Chrome to keep the service worker; not for each chunk of a
  // download, and not for each piece of sound.
  const progress = async (phase, done, total) => {
    if (Date.now() - told < 500 && done < total) return;
    told = Date.now();
    await tell({ type: 'progress', id, phase, done, total });
  };
  const ask = (message, transfer = []) => new Promise((resolve, reject) => {
    engine.onmessage = ({ data }) => {
      if (data.model) progress('model', data.model.done, data.model.total);
      else if (data.failed) reject(new Failure(data.failed));
      else resolve(data.segments);
    };
    engine.onerror = () => reject(new Failure('stopped'));
    engine.postMessage(message, transfer);
  });

  await ask({});
  const context = new OfflineAudioContext(1, 1, 16000);
  const count = file.offsets.length - 1;
  const segments = [];
  for (let i = 0; i < count; i += PIECE) {
    const from = Math.max(0, i - OVERLAP);
    const to = Math.min(count, i + PIECE);
    let audio;
    try {
      audio = await context.decodeAudioData(await blob.slice(file.offsets[from], file.offsets[to]).arrayBuffer());
    } catch {
      throw new Failure('format');
    }
    // Keep the end that belongs to the frames from i on, mixed down to one channel.
    const keep = Math.min(audio.length, Math.round((to - i) * file.samples * 16000 / file.rate));
    const mono = audio.getChannelData(0).slice(audio.length - keep);
    if (audio.numberOfChannels > 1) {
      const other = audio.getChannelData(1).subarray(audio.length - keep);
      for (let k = 0; k < keep; k++) mono[k] = (mono[k] + other[k]) / 2;
    }
    await progress('text', i * file.samples / file.rate, file.seconds);
    segments.push(...(await ask({ pcm: mono }, [mono.buffer])));
  }
  segments.push(...(await ask({ end: true })));
  const merged = merge(segments);
  // Tokama would keep less than this as a bare link.
  if (merged.reduce((sum, { text }) => sum + text.length, 0) < 200) throw new Failure('nospeech');
  return { segments: merged, seconds: Math.round(file.seconds) };
}

async function work() {
  const job = await tell({ type: 'job' });
  if (!job?.id) return;
  try {
    await tell({ type: 'text', id: job.id, ...(await transcribe(job.id, job.sound)) });
  } catch (error) {
    console.error(error);
    await tell({ type: 'failed', id: job.id, reason: error.reason ?? 'stopped' });
  }
}

work();
