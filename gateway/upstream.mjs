import {setTimeout as delay} from 'node:timers/promises';
import {Problem, indexers, releases, selectFile} from './catalog.mjs';

export const cacheBytes = 128 * 1024 * 1024;

function origin(value) {
  const url = new URL(value);
  if (!['https:', 'http:'].includes(url.protocol) || url.username || url.password ||
      url.pathname !== '/' || url.search || url.hash) throw new Error('invalid_origin');
  return url.origin;
}

// Neither server can redirect a request carrying an API key, location or magnet.
async function request(url, signal, data) {
  const options = data ? {
    method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify(data)
  } : {};
  const response = await fetch(url, {...options, signal, redirect: 'error'});
  if (!response.ok) {
    await response.body?.cancel();
    throw new Problem(502, 'upstream_error');
  }
  const chunks = [];
  let length = 0;
  for await (const chunk of response.body || []) {
    length += chunk.length;
    if (length > 5 * 1024 * 1024) throw new Problem(502, 'response_too_large');
    chunks.push(chunk);
  }
  return length ? JSON.parse(Buffer.concat(chunks).toString()) : null;
}

export function providers({jackettURL, jackettKey, torrURL, token}) {
  const jackett = origin(jackettURL);
  const torr = origin(torrURL);
  if (!jackettKey || !/^[a-zA-Z0-9_-]{32,128}$/.test(token)) throw new Error('invalid_credentials');

  async function search(query, signal) {
    const limit = AbortSignal.any([signal, AbortSignal.timeout(14000)]);
    const jobs = Array.from(indexers.keys(), async provider => {
      const url = new URL('/api/v2.0/indexers/' + provider + '/results', jackett);
      url.searchParams.set('apikey', jackettKey);
      url.searchParams.set('query', query.title);
      const data = await request(url, limit);
      const rows = data.Results ?? data.results;
      if (!Array.isArray(rows) || data.Indexers?.some(i => i.Status === 1 || i.Status === 'Error')) {
        throw new Problem(502, 'search_failed');
      }
      return [provider, rows];
    });
    const batches = (await Promise.allSettled(jobs)).filter(j => j.status === 'fulfilled').map(j => j.value);
    signal.throwIfAborted();
    if (!batches.length) throw new Problem(502, 'search_failed');
    return releases(query, batches, token);
  }

  // This gateway owns a dedicated TorrServer. Keep unrelated defaults intact.
  async function configure(signal) {
    const url = torr + '/settings';
    const settings = await request(url, signal, {action:'get'});
    const desired = {
      CacheSize: cacheBytes, UseDisk: false, RemoveCacheOnDrop: true, TorrentDisconnectTimeout: 60,
      EnableDebug: false, EnableBonjour: false, EnableDLNA: false, EnableLPD: false,
      EnableRutorSearch: false, EnableTorznabSearch: false, DisableUPNP: true, DisableUpload: true
    };
    if (Object.entries(desired).every(([k,v]) => settings[k] === v)) return;
    if (!Number.isSafeInteger(settings.CacheSize)) throw new Problem(502, 'invalid_settings');
    await request(url, signal, {action:'set', sets:{...settings, ...desired}});
    const actual = await request(url, signal, {action:'get'});
    if (actual.CacheSize !== cacheBytes || actual.UseDisk !== false || actual.DisableUpload !== true) {
      throw new Problem(502, 'unsafe_settings');
    }
  }

  const torrents = torr + '/torrents';
  async function prepare(row, query, signal) {
    const {hash} = row;
    await configure(signal);
    // Construct a new magnet from the validated hash. Never fetch release-provided URLs.
    let status = await request(torrents, signal, {
      action:'add', link:'magnet:?xt=urn:btih:' + hash, save_to_db:false
    });
    while (!status?.file_stats?.length) {
      await delay(800, null, {signal});
      status = await request(torrents, signal, {action:'get', hash});
    }
    if (status.hash && status.hash.toLowerCase() !== hash) throw new Problem(502, 'hash_mismatch');
    return selectFile(status.file_stats, query, row.pack);
  }

  async function remove(hash) {
    await request(torrents, AbortSignal.timeout(4000), {action:'rem', hash});
  }

  async function stream({hash, index}, range, signal) {
    const url = new URL('/stream/video', torr);
    url.search = new URLSearchParams({link: hash, index, play:''}).toString();
    const headers = {'Accept-Encoding':'identity'};
    if (range) headers.Range = range;
    return fetch(url, {headers, signal, redirect:'error'});
  }
  return {search, prepare, remove, stream};
}
