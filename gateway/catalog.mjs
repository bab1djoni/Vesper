import { createHmac } from 'node:crypto';

export const indexers = new Map([['rutor', 'RuTor'], ['rutracker-ru', 'RuTracker.RU']]);

export class Problem extends Error {
  constructor(status, code) {
    super(code);
    this.status = status;
  }
}

function text(value) {
  return typeof value === 'string'
    ? value.normalize('NFKC').replace(/[\p{C}\s]+/gu, ' ').trim() : '';
}

function words(value) {
  return text(value).toLowerCase().replace(/ё/g, 'е').replace(/[^\p{L}\d]+/gu, ' ').trim();
}

export function queryOf(body) {
  const title = text(body?.title);
  const original = text(body?.original);
  const {year, season, episode, chiq} = body || {};
  if (!words(title) || title.length > 240 || original.length > 240 ||
      !Number.isInteger(year) || !(year === 0 || year >= 1870 && year <= 2200) ||
      !Number.isInteger(season) || !Number.isInteger(episode) ||
      !(season === 0 && episode === 0 || season > 0 && season < 1000 && episode > 0 && episode < 100000) ||
      typeof chiq !== 'boolean') throw new Problem(400, 'invalid_query');
  return {title, original, year, season, episode, chiq};
}

function parseEpisode(value) {
  const s = value.toLowerCase().replace(/[_:.()[\]\\/]+/gu, ' ').replace(/[–—]/g, '-')
    .replace(/(\d+)\s+сезон(?:а|ов)?/g, 's$1').replace(/сезон(?:ы)?\s*(\d+)/g, 's$1')
    .replace(/(?<![s\d])(\d+)\s+(?:серия|серии|серий|эпизод(?:ы)?)/g, 'e$1')
    .replace(/(?:серия|серии|серий|эпизод(?:ы)?)\s*(\d+)/g, 'e$1')
    .replace(/(^|\s)(\d{1,2})[xх](\d{1,3})(?!\d)/g, '$1s$2e$3');
  const match = /(?:^|[\s,-])s\s*(\d{1,3})(?!\d)(?:\s*-\s*s?(\d{1,3}))?(?:[ ,\-]*e\s*(\d{1,5})(?:\s*-\s*e?(\d{1,5}))?)?/u.exec(s);
  if (!match) return null;
  return {season: +match[1], endSeason: +(match[2] || match[1]), episode: +match[3] || 0,
    endEpisode: +(match[4] || match[3]) || 0};
}

function matchTitle(query, title) {
  const expected = new Set([words(query.title), words(query.original)].filter(Boolean));
  const matches = title.split(/\s*\/\s*|\s+\|\s+/u).some(part => {
    const clean = part.replace(/^[[(](?:18|19|20)\d{2}[\])]\s*/u, '');
    const fields = /\s+(?=[[(]?(?:s\d{1,3}(?:e|\D|$)|сезон|\d{1,3}\s+сезон|\d{1,2}[xх]\d|(?:18|19|20)\d{2}(?!\d)))/giu;
    for (const field of clean.matchAll(fields)) {
      if (expected.has(words(clean.slice(0,field.index)))) return true;
    }
    return expected.has(words(clean));
  });
  if (!matches) return false;
  const dates = [...title.matchAll(/(?:^|[^\d])((?:18|19|20)\d{2})(?![\dpi]|[\s]*[xх×]\s*\d)/ig)].map(m => +m[1]);
  while (dates.length > 1 && [query.title, query.original].some(n => n.includes(String(dates[0])))) dates.shift();
  if (query.year && dates[0] !== query.year) return false;
  const pack = parseEpisode(title);
  if (!query.season) return !pack && !/(?:сезон|серии\b|сериал|\be\d{1,4}\b)/iu.test(title);
  return !!pack && pack.season <= query.season && query.season <= pack.endSeason &&
    (!pack.episode || pack.episode <= query.episode && query.episode <= pack.endEpisode);
}

// Treat only explicit audio/language declarations as evidence. Jackett's optional
// "append RUS" switch, Cyrillic titles and subtitle language are insufficient.
const russian = String.raw`(?:rus(?:sian)?|рус(?:ск(?:ий|ая|ое|ом|ого|ую))?)(?!\p{L})`;
const audio = String.raw`(?:audio|dub(?:bed)?|mvo|dvo|avo|дубл\p{L}*|озвуч\p{L}*|(?:много|двух|одно)голос\p{L}*|аудио|звук|перевод|дорожк\p{L}*|ac3|dts|aac)(?!\p{L})`;
const declaration = new RegExp(String.raw`(?<!\p{L})(?:` + russian + String.raw`[\s:().[\]_-]+` +
  audio + '|' + audio + String.raw`[\s:().[\]_-]+` + russian + ')', 'iu');

function russianAudio(details) {
  const sections = details.toLowerCase().replace(/<[^>]{0,256}>/gu, ' | ')
    .split(/[|;\n]|(?=\b(?:audio|sub(?:titles|s)?)\s*:|(?:звук|перевод|аудио|субтитры)\s*:)/iu);
  for (const section of sections) {
    if (/(?:субтит|\bsubs?\b|subtitle|сабы|(?<!\p{L})(?:нет|без|не)(?!\p{L})|отсутств|\bno\b|without)/iu.test(section)) continue;
    const sound = section.replace(/(?<!\p{L})\d+[xх](?=\p{L})/gu, ' ')
      .replace(/(?:audio|аудио|дорожка)\s*#?\d+\s*:/giu, 'audio: ')
      .replace(/(?<!\p{L})(?:официальный|полный|лицензионный|закадровый|профессиональный)(?!\p{L})/gu, ' ');
    if (!declaration.test(sound)) continue;
    if (/(?:дубл|\bdub(?:bed)?\b)/iu.test(sound)) return 'Русский дубляж';
    if (/(?:многоголос|\bmvo\b)/iu.test(section)) return 'Русский многоголосый';
    if (/(?:двухголос|\bdvo\b)/iu.test(section)) return 'Русский двухголосый';
    if (/(?:одноголос|\bavo\b)/iu.test(section)) return 'Русский одноголосый';
    return 'Русская озвучка';
  }
  return null;
}

function numeric(n, fallback) {
  return Number.isSafeInteger(n) && n >= 0 ? n : fallback;
}

function hashOf(item) {
  if (/^[\da-f]{40}$/i.test(item.InfoHash)) return item.InfoHash.toLowerCase();
  const magnet = item.MagnetUri || item.Link;
  if (typeof magnet !== 'string' || magnet.length > 16384 || !magnet.startsWith('magnet:?')) return null;
  const xt = new URLSearchParams(magnet.slice(8)).get('xt');
  return /^urn:btih:[a-f0-9]{40}$/i.test(xt) ? xt.slice(9).toLowerCase() : null;
}

function score(row, chiq) {
  const availability = row.seeds > 0 ? 0 : row.seeds < 0 ? 1 : 2;
  const quality = [1080, 720, 2160, 1440, 576, 480, 360, 0].indexOf(row.height);
  const codec = row.codec === 'H.264' ? 0 : row.codec === 'HEVC' ? 1 : row.codec ? 2 : 3;
  return availability * 10000 + (chiq && row.codec === 'AV1' ? 5000 : 0)
    + quality * 100 + codec * 10 - Math.min(9, Math.log2(Math.max(1, row.seeds)));
}

export function releases(query, batches, token) {
  const found = new Map();
  for (const [provider, rows] of batches) {
    if (!indexers.has(provider)) continue;
    for (const item of rows.slice(0, 500)) {
      if (!item || item.TrackerId && item.TrackerId !== provider) continue;
      const title = text(item.Title).slice(0, 480);
      const hash = hashOf(item);
      if (!hash || !matchTitle(query, title)) continue;
      const audio = russianAudio(title + ' | ' + text(item.Description).slice(0, 2400));
      if (!audio) continue;
      const resolution = title.match(/(?:^|\D)(2160|1440|1080|720|576|480|360)[pi](?!\d)/i)
        || title.match(/\b\d{3,4}\s*[xх×]\s*(2160|1440|1080|720|576|480|360)(?!\d)/iu);
      const height = resolution ? +resolution[1] : /\b(?:4k|uhd)\b/i.test(title) ? 2160 : 0;
      const codec = /\bav[ .-]?1\b/i.test(title) ? 'AV1'
        : /(?:[hx][. -]?265|\bhevc\b)/i.test(title) ? 'HEVC'
        : /(?:[hx][. -]?264|\bavc\b)/i.test(title) ? 'H.264' : /\bvp9\b/i.test(title) ? 'VP9' : '';
      const id = createHmac('sha256', token).update(JSON.stringify([hash, query.year,
        query.season, query.episode])).digest('base64url');
      const result = {id, title: query.title, audio, height, codec, bytes: numeric(item.Size, 0),
        seeds: numeric(item.Seeders, -1), provider: indexers.get(provider)};
      const rating = score(result, query.chiq);
      if (!found.has(hash) || rating < found.get(hash).rating) {
        found.set(hash, {hash, result, rating, pack: parseEpisode(title)});
      }
    }
  }
  return Array.from(found.values()).sort((a,b) => a.rating - b.rating ||
    b.result.seeds - a.result.seeds || a.result.id.localeCompare(b.result.id)).slice(0, 50);
}

export function selectFile(files, query, pack) {
  const videos = files.filter(f => Number.isSafeInteger(f?.id) && f.id >= 0 &&
    Number.isSafeInteger(f.length) && f.length > 0 && typeof f.path === 'string' &&
    /\.(mkv|mp4|avi|m4v|webm|mov|ts|m2ts|mpg|mpeg)$/i.test(f.path) &&
    !/(?:^|[^a-zа-я])(?:трейлер|sample|сэмпл|trailer|extras?|бонус)(?![a-zа-я])/iu.test(f.path));
  let chosen;
  if (query.season) {
    const matching = videos.filter(f => {
      const file = f.path.split(/[\\/]/).pop().replace(/\.[^.]+$/, '');
      const ep = parseEpisode(file);
      if (ep) return ep.season === query.season && ep.episode === query.episode && ep.endEpisode === ep.episode;
      if (!pack || pack.season !== query.season || pack.endSeason !== query.season) return false;
      const number = file.match(/^(?:e|серия[\s_.-]*)?(\d{1,3})(?!\d)/iu)
        || file.match(/(?:^|\W)(?:e|серия)[\s_.-]*(\d+)(?!\d)/iu);
      return number ? +number[1] === query.episode
        : videos.length === 1 && pack.episode === query.episode && pack.endEpisode === query.episode;
    });
    if (matching.length === 1) chosen = matching[0];
  } else {
    videos.sort((a,b) => b.length - a.length);
    if (videos.length === 1 || videos.length > 1 && videos[0].length > videos[1].length * 2) chosen = videos[0];
  }
  if (!chosen) throw new Problem(422, 'no_unambiguous_video');
  return {index: chosen.id, length: chosen.length};
}
