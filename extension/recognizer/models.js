// The listening model: data that TinyASR's authors publish, fetched once from one commit of their repository on Hugging
// Face and kept in the extension's storage. Each file is taken only with this size and this SHA-256. It is numbers that
// the packed recognizer.wasm reads; no code comes with it.

const BASE = 'https://huggingface.co/TelegramMessenger/TinyASR/resolve/688bb321efd4609a4ff1378647faba0a6ce4e48e/models/';

export const FILES = {
  'silero_vad.onnx.gz': [1936861, '4f4fd094f7d05a852d037c5c190c91fd2c0b87047f4f788da63ad7322e7fbc13'],
  'tinylid.bin.gz': [3877996, '40237963d6012b31ac8a62a3efe887f0a1a1a07ed6dd99bf0b3e48b739029876'],
  'en-es-it-pt.tzf.gz': [32201841, '7f2dcfcf16abd076769291aff538afa48ae08697c1ec69b90c7b9896f28b2e20'],
  'fr-de.tzf.gz': [32274593, 'bad824503ae2250abab9004e36e863746e540209e01200a2294314e185a6b226'],
};

export const HELPERS = ['silero_vad.onnx.gz', 'tinylid.bin.gz'];

// The file of each language that Tokama transcribes.
export const PACK = {
  en: 'en-es-it-pt.tzf.gz', es: 'en-es-it-pt.tzf.gz', it: 'en-es-it-pt.tzf.gz', pt: 'en-es-it-pt.tzf.gz',
  fr: 'fr-de.tzf.gz', de: 'fr-de.tzf.gz',
};

const open = () => caches.open('tinyasr-688bb321');

export async function kept(name) {
  return Boolean(await (await open()).match(BASE + name));
}

const hex = (buffer) => [...new Uint8Array(buffer)].map((byte) => byte.toString(16).padStart(2, '0')).join('');

// The file, unpacked. `loaded` hears how many bytes of it have arrived, when it has to be fetched.
export async function model(name, loaded) {
  const cache = await open();
  let packed = await (await cache.match(BASE + name))?.blob();
  if (!packed) {
    const [size, sha256] = FILES[name];
    // Given up when nothing arrives for a minute, as for the sound.
    const stop = new AbortController();
    let timer;
    const wait = () => {
      clearTimeout(timer);
      timer = setTimeout(() => stop.abort(new Error('model: no data')), 60_000);
    };
    const parts = [];
    let arrived = 0;
    try {
      wait();
      const response = await fetch(BASE + name, { credentials: 'omit', referrerPolicy: 'no-referrer', signal: stop.signal });
      if (!response.ok) throw new Error(String(response.status));
      for await (const part of response.body) {
        wait();
        arrived += part.length;
        if (arrived > size) break;
        parts.push(part);
        loaded(arrived);
      }
    } catch (error) {
      // engine.js knows a failure of the model by this beginning, whatever the browser calls it.
      throw new Error(`model: ${error.message}`);
    } finally {
      clearTimeout(timer);
    }
    packed = new Blob(parts);
    if (arrived !== size || hex(await crypto.subtle.digest('SHA-256', await packed.arrayBuffer())) !== sha256) {
      throw new Error('model: not the expected file');
    }
    await cache.put(BASE + name, new Response(packed));
  }
  return new Uint8Array(await new Response(packed.stream().pipeThrough(new DecompressionStream('gzip'))).arrayBuffer());
}
