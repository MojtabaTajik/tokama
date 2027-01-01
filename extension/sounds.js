// Finds the sounds of the page in the tab. Injected when the popup opens; it reads the page and sends nothing. A classic
// script with no top-level const or let: it can be injected into the same tab twice.
// Returns { url, sounds: [{ sound, title, seconds, playing }], more, feeds }.
function findSounds() {
  const found = new Map(); // the address without its fragment and tracking words -> what is known of it
  const absolute = (value) => {
    try {
      const url = new URL(value, document.baseURI);
      return /^https?:$/.test(url.protocol) && url.href.length <= 2000 ? url : null;
    } catch {
      return null;
    }
  };
  const clean = (value) => (typeof value === 'string' ? value.replace(/\s+/g, ' ').trim().slice(0, 300).toWellFormed() : '');
  const add = (value, facts) => {
    const url = value && absolute(value);
    if (!url) return;
    const plain = new URL(url);
    plain.hash = '';
    for (const name of [...plain.searchParams.keys()]) if (name.startsWith('utm_')) plain.searchParams.delete(name);
    const known = found.get(plain.href) ?? { sound: url.href };
    for (const [name, fact] of Object.entries(facts)) if (fact) known[name] ||= fact;
    found.set(plain.href, known);
  };

  for (const audio of document.querySelectorAll('audio')) {
    const value = audio.currentSrc || audio.getAttribute('src') || audio.querySelector('source[src]')?.getAttribute('src');
    add(value, {
      label: clean(audio.getAttribute('aria-label') || audio.getAttribute('title')),
      seconds: Number.isFinite(audio.duration) ? Math.round(audio.duration) : 0,
      playing: !audio.paused,
    });
  }

  // "PT1H3M20S" as whole seconds.
  const seconds = (text) => {
    const [, h = 0, m = 0, s = 0] = /^PT(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?$/.exec(text) ?? [];
    return h * 3600 + m * 60 + Number(s);
  };
  const walk = (node, depth) => {
    if (!node || typeof node !== 'object' || depth > 6) return;
    const types = [node['@type']].flat();
    if (types.includes('PodcastEpisode') || types.includes('AudioObject')) {
      const media = [node, node.associatedMedia, node.audio].flat().find((one) => typeof one?.contentUrl === 'string');
      add(media?.contentUrl, { named: clean(node.name), seconds: seconds(media?.duration ?? node.duration) });
    }
    for (const value of Object.values(node)) walk(value, depth + 1);
  };
  for (const script of document.querySelectorAll('script[type="application/ld+json"]')) {
    try {
      walk(JSON.parse(script.textContent), 0);
    } catch {
      // Not JSON: a page's mistake, not ours.
    }
  }

  for (const meta of document.querySelectorAll('meta[property="og:audio"], meta[property="og:audio:secure_url"]')) add(meta.content, {});
  for (const link of document.querySelectorAll('a[href]')) {
    if (/\.(mp3|m4a)$/i.test(absolute(link.getAttribute('href'))?.pathname ?? '')) {
      // "Download" and the like name no episode.
      const label = clean(link.textContent);
      add(link.href, { label: /^(download|listen|play|mp3|m4a)\b.{0,12}$/i.test(label) ? '' : label });
    }
  }

  // The episode's own name where the page says it apart from the site's: Tokama looks for it in the feed.
  const own = clean(document.querySelector('meta[property="og:title"]')?.content || document.title);
  const all = [...found.values()].sort((a, b) => Boolean(b.playing) - Boolean(a.playing));
  const sounds = all.slice(0, 20).map(({ sound, named, label, seconds: length, playing }, i) => {
    let file = new URL(sound).pathname.split('/').pop();
    try {
      file = decodeURIComponent(file);
    } catch {
      // Not UTF-8: the name stays as the address writes it.
    }
    const title = named || label || (all.length === 1 && own) ||
      (/\.(mp3|m4a)$/i.test(file) ? clean(file) : `Sound ${i + 1}`);
    return { sound, title, seconds: length || 0, playing: Boolean(playing) };
  });
  const feeds = [...document.querySelectorAll('link[rel~="alternate"]')]
    .filter((link) => /^application\/(rss|atom|feed)\+(xml|json)$/i.test(link.type))
    .flatMap((link) => absolute(link.getAttribute('href'))?.href ?? []);
  return { url: location.href, sounds, more: all.length > sounds.length, feeds: [...new Set(feeds)].slice(0, 3) };
}
