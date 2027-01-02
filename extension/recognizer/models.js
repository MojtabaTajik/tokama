// The listening model: data that TinyASR's authors publish, fetched once from their repository on Hugging Face and kept
// in the extension's storage. Each file has the commit it is taken from, and is taken only with this size and this
// SHA-256. It is numbers that the packed recognizer.wasm reads; no code comes with it.

const OLD = '688bb321efd4609a4ff1378647faba0a6ce4e48e';
const NEW = '92e3cd22052e233b2eec70f91f5fafb6ceda338b';

// A newer model takes its own commit, so that the files that stay are not fetched again.
export const FILES = {
  'silero_vad.onnx.gz': [1936861, '4f4fd094f7d05a852d037c5c190c91fd2c0b87047f4f788da63ad7322e7fbc13', OLD],
  'tinylid.bin.gz': [3877996, '40237963d6012b31ac8a62a3efe887f0a1a1a07ed6dd99bf0b3e48b739029876', OLD],
  'en.tzf.gz': [35370459, '90099a89382206519d84202a902d818cac6779187932e2b1f4571c48ba314574', NEW],
  'en-es-it-pt.tzf.gz': [32201841, '7f2dcfcf16abd076769291aff538afa48ae08697c1ec69b90c7b9896f28b2e20', OLD],
  'fr-de.tzf.gz': [32274593, 'bad824503ae2250abab9004e36e863746e540209e01200a2294314e185a6b226', OLD],
};

export const HELPERS = ['silero_vad.onnx.gz', 'tinylid.bin.gz'];

// The file of each language that Tokama transcribes.
export const PACK = {
  en: 'en.tzf.gz', es: 'en-es-it-pt.tzf.gz', it: 'en-es-it-pt.tzf.gz', pt: 'en-es-it-pt.tzf.gz',
  fr: 'fr-de.tzf.gz', de: 'fr-de.tzf.gz',
};

// The name is from the first commit; another would lose what is kept.
const open = () => caches.open('tinyasr-688bb321');
const address = (name) => `https://huggingface.co/TelegramMessenger/TinyASR/resolve/${FILES[name][2]}/models/${name}`;

export async function kept(name) {
  return Boolean(await (await open()).match(address(name)));
}

const hex = (buffer) => [...new Uint8Array(buffer)].map((byte) => byte.toString(16).padStart(2, '0')).join('');

// The file, unpacked. `loaded` hears how many bytes of it have arrived, when it has to be fetched.
export async function model(name, loaded) {
  const cache = await open();
  let packed = await (await cache.match(address(name)))?.blob();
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
      const response = await fetch(address(name), { credentials: 'omit', referrerPolicy: 'no-referrer', signal: stop.signal });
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
    await cache.put(address(name), new Response(packed));
  }
  return new Uint8Array(await new Response(packed.stream().pipeThrough(new DecompressionStream('gzip'))).arrayBuffer());
}
