// The recognizer in a worker of its own: TinyASR as WebAssembly (tinyasr.wasm), one thread. It takes 16 kHz mono sound a
// piece at a time, hears which language it is, and gives back the words with their seconds. The protocol, one answer
// for each message:
//   {} (get ready), { pcm } or { end: true }  ->  { segments: [{ start, text }] }, or { failed: 'language' | 'nospeech' | 'model' | 'stopped' }
// While a model file is fetched it also posts { model: { done, total } }, in bytes.
// The calls follow web/index.html of TinyASR (Apache-2.0).
import { FILES, HELPERS, PACK, kept, model } from './models.js';

const RATE = 16000;
let x; // the module's exports
let file = 0; // the transcription, once the language is known
let head = []; // the sound so far, until then
let heard = 0;
let helpers; // { vad, tinylid }
let fetched = { done: 0, total: 0 };

const memory = () => new Uint8Array(x.memory.buffer);

function text(pointer) {
  if (!pointer) return '';
  const bytes = memory();
  let end = pointer;
  while (bytes[end]) end++;
  return new TextDecoder().decode(bytes.slice(pointer, end));
}

// Runs `use` with the bytes copied into the module's memory, and frees them.
function lend(bytes, use) {
  const pointer = x.tinyasr_alloc(bytes.length);
  memory().set(bytes, pointer);
  try {
    return use(pointer, bytes.length);
  } finally {
    x.tinyasr_dealloc(pointer, bytes.length);
  }
}

const lendText = (value, use) => lend(new TextEncoder().encode(`${value}\0`), use);
const lendSound = (pcm, use) => lend(new Uint8Array(pcm.buffer, pcm.byteOffset, pcm.byteLength), (pointer) => use(pointer, pcm.length));

async function fetchModel(name) {
  const before = fetched.done;
  const missing = !(await kept(name));
  const bytes = await model(name, (arrived) => {
    fetched.done = before + arrived;
    postMessage({ model: fetched });
  });
  if (missing) fetched.done = before + FILES[name][0];
  return bytes;
}

async function prepare() {
  const wasm = await (await fetch(new URL('tinyasr.wasm', import.meta.url))).arrayBuffer();
  x = (await WebAssembly.instantiate(wasm, { env: { now: () => performance.now() / 1000 } })).instance.exports;
  // The size of what is still to fetch, as far as it is known before the language: the helpers and one language file.
  const missing = [];
  for (const name of HELPERS) if (!(await kept(name))) missing.push(name);
  const packs = await Promise.all([...new Set(Object.values(PACK))].map(kept));
  if (!packs.includes(true)) missing.push(PACK.en);
  fetched = { done: 0, total: missing.reduce((sum, name) => sum + FILES[name][0], 0) };
  helpers = { vad: await fetchModel(HELPERS[0]), tinylid: await fetchModel(HELPERS[1]) };
}

// The likeliest language of all that the model knows, from up to 30 s of speech; null without speech.
function detect(sound) {
  const handle = lend(helpers.tinylid, (pointer, length) => x.tinylid_load(pointer, length));
  lend(helpers.vad, (pointer, length) => x.tinylid_set_vad(handle, pointer, length));
  const name = x.tinyasr_alloc(16);
  const probability = x.tinyasr_alloc(4);
  const found = lendSound(sound, (pointer, length) => x.tinylid_detect(handle, pointer, length, 0, name, 16, probability));
  const answer = found === 1 ? { code: text(name), p: new Float32Array(x.memory.buffer, probability, 1)[0] } : null;
  x.tinyasr_dealloc(name, 16);
  x.tinyasr_dealloc(probability, 4);
  x.tinylid_free(handle);
  return answer;
}

// Starts the recognizer for the language of the sound collected so far, and gives that sound. Null: no speech yet. A
// word: why there will be none.
async function start(atEnd) {
  const all = new Float32Array(heard);
  head.reduce((at, piece) => (all.set(piece, at), at + piece.length), 0);
  const language = detect(all);
  // Music at the start: listen on, but not for ever.
  if (!language) return !atEnd && heard < 600 * RATE ? null : 'nospeech';
  const pack = language.p >= 0.4 && PACK[language.code];
  if (!pack) return 'language';

  if (!(await kept(pack))) fetched.total = fetched.done + FILES[pack][0];
  const asr = await fetchModel(pack);
  const error = x.tinyasr_alloc(512);
  const models = lend(asr, (a, n) => lend(helpers.vad, (v, m) => x.tinyasr_load(a, n, v, m, error, 512)));
  if (models) file = lendText(language.code, (l) => x.tinyasr_file_new(models, l, 0, error, 512)); // beam 0: the default, 4
  const reason = file ? '' : text(error);
  x.tinyasr_dealloc(error, 512);
  if (!file) throw new Error(reason || 'no recognizer');
  head = null;
  return all;
}

function take(segments) {
  for (let pointer; (pointer = x.tinyasr_file_next(file));) {
    const words = JSON.parse(text(pointer));
    if (words.length) segments.push({ start: words[0].start, text: words.map((word) => word.text).join(' ') });
  }
}

function feed(sound, segments) {
  for (let at = 0; at < sound.length; at += 5 * RATE) {
    const piece = sound.subarray(at, at + 5 * RATE);
    lendSound(piece, (pointer, length) => x.tinyasr_file_push(file, pointer, length));
    take(segments);
  }
}

async function answer({ pcm, end }) {
  // The first message carries no sound: the module and the helper models, before anything is decoded.
  if (!x) await prepare();
  const segments = [];
  if (pcm && !file) {
    head.push(pcm);
    heard += pcm.length;
  } else if (pcm) {
    feed(pcm, segments);
  }
  // The first minute tells the language; a shorter episode is all there is.
  if (!file && (end || heard >= 60 * RATE)) {
    const all = await start(end);
    if (typeof all === 'string') return { failed: all };
    if (all) feed(all, segments);
  }
  if (end && file) {
    x.tinyasr_file_finish(file);
    take(segments);
  }
  return { segments };
}

onmessage = async ({ data }) => {
  try {
    postMessage(await answer(data));
  } catch (error) {
    console.error(error);
    postMessage({ failed: String(error?.message).startsWith('model:') || error instanceof TypeError ? 'model' : 'stopped' });
  }
};
