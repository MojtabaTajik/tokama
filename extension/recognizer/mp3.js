// Where the frames of an MP3 file begin, read from their headers without decoding anything. A long episode is decoded a
// piece of frames at a time, so that it never stands decoded in memory as a whole.

const RATES = { 3: [44100, 48000, 32000], 2: [22050, 24000, 16000], 0: [11025, 12000, 8000] };
const KBPS = {
  3: [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320],
  2: [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160],
};

// One frame header of MPEG audio, layer III, or null.
function header(bytes, i) {
  if (bytes[i] !== 0xff || (bytes[i + 1] & 0xe0) !== 0xe0) return null;
  const version = (bytes[i + 1] >> 3) & 3;
  const layer = (bytes[i + 1] >> 1) & 3;
  const kbps = bytes[i + 2] >> 4;
  const rateIndex = (bytes[i + 2] >> 2) & 3;
  if (version === 1 || layer !== 1 || kbps === 0 || kbps === 15 || rateIndex === 3) return null;
  const rate = RATES[version][rateIndex];
  const samples = version === 3 ? 1152 : 576;
  const length = Math.floor((samples / 8) * KBPS[version === 3 ? 3 : 2][kbps] * 1000 / rate) + ((bytes[i + 2] >> 1) & 1);
  return { rate, samples, length };
}

// { offsets, rate, samples, seconds }: frame i is blob[offsets[i], offsets[i + 1]). Null when the file is not MP3: its
// type and name are not asked, since hosts name neither reliably.
export async function frames(blob) {
  const head = new Uint8Array(await blob.slice(0, 10).arrayBuffer());
  let at = String.fromCharCode(...head.slice(0, 3)) === 'ID3'
    ? 10 + ((head[6] << 21) | (head[7] << 14) | (head[8] << 7) | head[9])
    : 0;
  const start = at;
  const offsets = [];
  let first = null;
  let buffer = new Uint8Array(0);
  let base = 0;
  const load = async (from) => {
    base = from;
    buffer = new Uint8Array(await blob.slice(base, base + (1 << 20)).arrayBuffer());
  };
  while (at + 4 <= blob.size) {
    if (at < base || at + 2000 > base + buffer.length) await load(at);
    const frame = header(buffer, at - base);
    // A first frame only counts when a second one follows it: any file can hold the two bytes by chance.
    if (frame && (first || header(buffer, at - base + frame.length))) {
      first ??= frame;
      offsets.push(at);
      at += frame.length;
    } else {
      at++;
      if (!first && at - start > 65536) return null;
    }
  }
  if (!first) return null;
  offsets.push(Math.min(at, blob.size));
  return { offsets, rate: first.rate, samples: first.samples, seconds: (offsets.length - 1) * first.samples / first.rate };
}
