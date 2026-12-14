import {randomBytes, timingSafeEqual} from 'node:crypto';
import {pipeline} from 'node:stream/promises';
import {Problem, queryOf} from './catalog.mjs';
import {providers} from './upstream.mjs';

function json(res, status, data) {
  res.writeHead(status, {'Content-Type':'application/json; charset=utf-8'});
  res.end(JSON.stringify(data));
}

async function bodyOf(req) {
  const chunks = [];
  let length = 0;
  for await (const chunk of req.iterator({destroyOnReturn:false})) {
    length += chunk.length;
    if (length > 8192) {
      req.resume();
      throw new Problem(413, 'body_too_large');
    }
    chunks.push(chunk);
  }
  try {
    return JSON.parse(Buffer.concat(chunks).toString());
  } catch {
    throw new Problem(400, 'invalid_json');
  }
}

function byteRange(header, size) {
  if (header == null) return {start:0, end:size - 1};
  const match = /^bytes=(\d*)-(\d*)$/i.exec(header);
  if (!match || !(match[1] || match[2])) return null;
  const start = match[1] ? Number(match[1]) : Math.max(0, size - Number(match[2]));
  const end = match[1] && match[2] ? Math.min(size - 1, Number(match[2])) : size - 1;
  if (!Number.isSafeInteger(start) || !Number.isSafeInteger(end) || start > end) return null;
  return {start, end};
}

async function serveFile(req, res, session, remote, disconnected) {
  const range = byteRange(req.headers.range, session.length);
  res.setHeader('Accept-Ranges', 'bytes');
  if (!range) {
    res.writeHead(416, {'Content-Range':'bytes */' + session.length});
    return res.end();
  }
  const {start, end} = range;
  const size = end - start + 1;
  const part = start + '-' + end;
  const partial = req.headers.range != null;
  const status = partial ? 206 : 200;
  const headers = {'Content-Length':size, 'Content-Type':'application/octet-stream'};
  if (partial) headers['Content-Range'] = 'bytes ' + part + '/' + session.length;
  if (req.method === 'HEAD') {
    res.writeHead(status, headers);
    return res.end();
  }

  // An individual read can stop on seek. Only DELETE or idle expiry ends the session.
  const stalled = new AbortController();
  const timer = setTimeout(() => stalled.abort(), 30000);
  const signal = AbortSignal.any([disconnected, session.stop.signal, stalled.signal]);
  try {
    const source = await remote.stream(session, partial ? 'bytes=' + part : null, signal);
    const length = source.headers.get('Content-Length');
    if (!source.body || source.status !== status ||
        (length !== null && Number(length) !== size) ||
        (partial && source.headers.get('Content-Range') !== headers['Content-Range']) ||
        !['identity', null].includes(source.headers.get('Content-Encoding'))) {
      await source.body?.cancel();
      throw new Problem(502, 'invalid_media_response');
    }
    clearTimeout(timer);
    res.writeHead(status, headers);
    res.strictContentLength = true;
    res.setTimeout(60000, () => stalled.abort());
    await pipeline(source.body, res, {signal});
  } finally {
    clearTimeout(timer);
  }
}

export function createGateway(config) {
  const remote = providers(config);
  const credential = Buffer.from('Bearer ' + config.token);
  const idleMs = config.idleMs ?? 180000;
  const shutdown = new AbortController();
  let cache;
  let active;
  let preparing = false;

  async function search(query, signal) {
    const key = JSON.stringify(query);
    if (cache?.key === key && cache.expires > Date.now()) return cache.rows;
    const rows = await remote.search(query, signal);
    cache = {key, rows, expires:Date.now() + 180000};
    return rows;
  }

  // A single television owns the server. An old DELETE must never remove the next
  // session, even on a second start of the same hash.
  function stop(session) {
    if (!session || active !== session) return;
    if (session.removal) return session.removal;
    clearTimeout(session.timer);
    session.stop.abort();
    session.removal = remote.remove(session.hash).then(() => {
      active = undefined;
    }).catch(error => {
      session.removal = undefined;
      if (!shutdown.signal.aborted) expire(session, 10000);
      throw error;
    });
    return session.removal;
  }

  function expire(session, ms = idleMs) {
    clearTimeout(session.timer);
    session.timer = setTimeout(() => stop(session)?.catch(() => {}), ms).unref();
  }

  async function play(query, id, client) {
    if (preparing) throw new Problem(409, 'busy');
    if (typeof id !== 'string' || !/^[a-zA-Z0-9_-]{16,128}$/.test(id)) throw new Problem(400, 'invalid_id');
    preparing = true;
    const signal = AbortSignal.any([client, AbortSignal.timeout(68000)]);
    try {
      const row = (await search(query, signal)).find(row => row.result.id === id);
      if (!row) throw new Problem(404, 'release_unavailable');
      signal.throwIfAborted();
      await stop(active);
      signal.throwIfAborted();
      const session = {hash:row.hash, stop:new AbortController(), reads:0};
      active = session;
      try {
        const file = await remote.prepare(row, query, signal);
        signal.throwIfAborted();
        Object.assign(session, file, {id:randomBytes(24).toString('base64url')});
        expire(session);
        return session;
      } catch (error) {
        await stop(session);
        if (signal.aborted) throw new Problem(504, 'play_timeout');
        throw error;
      }
    } finally {
      preparing = false;
    }
  }

  async function route(req, res, signal) {
    const auth = Buffer.from(req.headers.authorization || '');
    if (auth.length !== credential.length || !timingSafeEqual(auth, credential)) {
      throw new Problem(401, 'unauthorized');
    }
    if (req.method === 'GET' && req.url === '/v1/health') return json(res, 200, {ok:true});
    if (req.method === 'POST' && ['/v1/search','/v1/play'].includes(req.url)) {
      const body = await bodyOf(req);
      const query = queryOf(body);
      if (req.url === '/v1/search') {
        const rows = await search(query, signal);
        return json(res, 200, {results:rows.map(r => r.result)});
      }
      const session = await play(query, body.id, signal);
      res.once('close', () => {
        if (!res.writableFinished) stop(session)?.catch(() => {});
      });
      return json(res, 200, {session:session.id});
    }

    const id = /^\/v1\/stream\/([a-zA-Z0-9_-]{16,128})$/.exec(req.url)?.[1];
    if (!id) throw new Problem(404, 'unknown_endpoint');
    const session = active?.id === id ? active : undefined;
    if (req.method === 'DELETE') {
      await stop(session);
      res.writeHead(204);
      return res.end();
    }
    if (!session || session.stop.signal.aborted) throw new Problem(404, 'session_expired');
    if (!['GET','HEAD'].includes(req.method)) throw new Problem(405, 'method_not_allowed');
    clearTimeout(session.timer);
    session.reads++;
    try {
      await serveFile(req, res, session, remote, signal);
    } finally {
      if (--session.reads === 0 && !session.stop.signal.aborted) expire(session);
    }
  }

  function handle(req, res) {
    const client = new AbortController();
    res.once('close', () => client.abort());
    res.setHeader('Cache-Control', 'no-store');
    const signal = AbortSignal.any([client.signal, shutdown.signal]);
    route(req, res, signal).catch(error => {
      if (res.destroyed || res.headersSent) return res.destroy();
      if (error instanceof Problem) return json(res, error.status, {error:error.message});
      json(res, 502, {error:'upstream_unavailable'});
    });
  }

  async function close() {
    shutdown.abort();
    await stop(active);
  }
  return {handle, close};
}
