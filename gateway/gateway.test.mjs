import assert from 'node:assert/strict';
import test from 'node:test';
import {createServer} from 'node:http';
import {once} from 'node:events';
import {setTimeout as delay} from 'node:timers/promises';
import {createGateway} from './gateway.mjs';
import {cacheBytes} from './upstream.mjs';

const token = 'A'.repeat(32);
const key = 'demo-jackett';
const hash = 'b'.repeat(40);
const size = 20 * 1024 ** 3;
const movie = {title:'Круг', original:'Circle', year:2022, season:0, episode:0, chiq:true};

async function listen(handler) {
  const server = createServer(handler);
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  return {
    url:'http://127.0.0.1:' + server.address().port,
    async close() {
      server.closeAllConnections();
      await new Promise(resolve => server.close(resolve));
    }
  };
}

async function until(predicate) {
  for (let i=0; i<100 && !predicate(); i++) await delay(20);
  assert.ok(predicate());
}

async function mock(t, overrides = {}) {
  const fixture = {
    requests:[], actions:[], streamRequests:[],
    files:[{path:'video.mkv', length:size, id:13}],
    title:'Круг / Circle (2022) | RUS DUB | 1080p AVC',
    settings:{CacheSize:1, UseDisk:true, ReaderReadAHead:33},
    ...overrides
  };
  const host = await listen(async (req, res) => {
    const url = new URL(req.url, 'http://localhost');
    fixture.requests.push({headers:req.headers, url});
    if (url.pathname.startsWith('/api/')) {
      const provider = url.pathname.split('/')[4];
      if (fixture.reject?.includes(provider)) {
        res.writeHead(500);
        return res.end('secret error ' + key);
      }
      return res.end(JSON.stringify({Indexers:[{Status:2}], Results:[{
        Title:fixture.title, MagnetUri:'magnet:?xt=urn:btih:' + hash + '&tr=http://invalid.local',
        Link:'https://invalid.local/torrent?secret=1', TrackerId:provider, Size:size, Seeders:17
      }]}));
    }
    if (url.pathname === '/stream/video') {
      fixture.streamRequests.push({url, range:req.headers.range});
      if (fixture.redirect) {
        res.writeHead(302,{Location:'/untrusted'});
        return res.end();
      }
      if (fixture.interrupt) return req.socket.destroy();
      if (!req.headers.range) {
        res.writeHead(200, {'Content-Length':fixture.files[0].length});
        return res.end('first');
      }
      const [,start,end] = /^bytes=(\d+)-(\d+)$/.exec(req.headers.range);
      const n = Number(end) - Number(start) + 1;
      res.writeHead(206, {'Content-Range':'bytes ' + start + '-' + end + '/' + size,
        'Content-Length':n, 'X-Secret':key, 'Set-Cookie':'token=test'});
      if (fixture.hang) {
        res.once('close', () => {fixture.stopped = true;});
        return res.write('a');
      }
      assert.ok(n <= 1000);
      return res.end(Buffer.alloc(n, 42));
    }
    if (url.pathname === '/untrusted') return res.end('do not follow');
    let body = '';
    for await (const chunk of req) body += chunk;
    const data = JSON.parse(body);
    if (url.pathname === '/settings') {
      if (data.action === 'set') {
        if (!fixture.rejectSettings) fixture.settings = data.sets;
        return res.end();
      }
      return res.end(JSON.stringify(fixture.settings));
    }
    fixture.actions.push(data);
    if (data.action === 'rem') return res.end();
    if (data.action === 'add' && fixture.pending) return res.end(JSON.stringify({hash}));
    return res.end(JSON.stringify({hash, file_stats:fixture.files}));
  });
  const gateways = [];
  fixture.client = async (credential = token) => {
    const gateway = createGateway({token:credential, jackettURL:host.url, jackettKey:key, torrURL:host.url,
      idleMs:fixture.idleMs});
    const origin = await listen(gateway.handle);
    gateways.push({gateway,origin});
    const request = (path, method = 'GET', body, headers = {}, signal) =>
      fetch(origin.url + '/v1/' + path, {method, signal, headers:{Authorization:'Bearer ' + credential,
        'Content-Type':'application/json', ...headers}, body:body && JSON.stringify(body)});
    const search = async (query = movie) => {
      const res = await request('search','POST',query);
      assert.equal(res.status,200);
      return (await res.json()).results;
    };
    const play = async (query = movie, id) => {
      id ??= (await search(query))[0].id;
      const res = await request('play','POST',{...query,id});
      assert.equal(res.status,200);
      return 'stream/' + (await res.json()).session;
    };
    return {request,search,play};
  };
  t.after(async () => {
    for (const {gateway,origin} of gateways) {
      await gateway.close();
      await origin.close();
    }
    await host.close();
  });
  return fixture;
}

test('health and invalid requests never contact Jackett or TorrServer', async t => {
  const f = await mock(t);
  const c = await f.client();
  assert.deepEqual(await (await c.request('health')).json(),{ok:true});
  for (const [path,method] of [['health','GET'],['search','POST'],['play','POST'],['stream/x','DELETE']]) {
    const res = await c.request(path,method,undefined,{Authorization:'Bearer ' + 'B'.repeat(32)});
    assert.equal(res.status,401);
  }
  assert.equal((await c.request('search','POST',{})).status,400);
  assert.equal((await c.request('search','POST',{title:'x'.repeat(9000)})).status,413);
  assert.deepEqual(f.requests,[]);
});

test('two private indexers only, no release URL disclosure, no P2P before selection, stable resume id', async t => {
  const f = await mock(t);
  const c = await f.client();
  const results = await c.search();
  assert.equal(results.length,1);
  assert.match(results[0].id,/^[A-Za-z0-9_-]{16,128}$/);
  assert.equal(results[0].bytes,size);
  assert.doesNotMatch(JSON.stringify(results),/secret|magnet|bbbbbbbb|invalid\.local|demo-jackett/);
  assert.deepEqual(await c.search(),results);
  assert.deepEqual(f.requests.map(r => r.url.pathname).sort(),[
    '/api/v2.0/indexers/rutor/results','/api/v2.0/indexers/rutracker-ru/results'
  ]);
  assert.ok(f.requests.every(r => !r.headers.authorization && r.url.searchParams.get('apikey') === key &&
    r.url.searchParams.get('query') === movie.title));
  const other = await f.client('B'.repeat(32));
  const body = {...movie,id:results[0].id};
  assert.equal((await other.request('play','POST',body)).status,404);
  assert.equal(f.actions.length,0);
  const fresh = await f.client();
  const path = await fresh.play(movie,body.id);
  assert.equal((await other.request(path)).status,404);
  assert.equal(f.settings.CacheSize,cacheBytes);
  assert.equal(f.settings.UseDisk,false);
  assert.equal(f.settings.ReaderReadAHead,33);
  assert.deepEqual(f.actions, [{action:'add',link:'magnet:?xt=urn:btih:' + hash, save_to_db:false}]);
});

test('partial catalog outage is tolerated and total outage never leaks the API key', async t => {
  const f = await mock(t,{reject:['rutor']});
  assert.equal((await (await f.client()).search())[0].provider,'RuTracker.RU');
  f.reject.push('rutracker-ru');
  const res = await (await f.client()).request('search','POST',movie);
  assert.equal(res.status,502);
  assert.doesNotMatch(await res.text(), /demo-jackett/);
  assert.equal(f.actions.length,0);
});

test('ranges on a 20 GiB object seek both directions, 416 at EOF, DELETE invalidates only one session', async t => {
  const f = await mock(t);
  const c = await f.client();
  const path = await c.play();
  assert.match(path,/^stream\/[A-Za-z0-9_-]{16,128}$/);
  const head = await c.request(path,'HEAD');
  assert.equal(head.status,200);
  assert.equal(Number(head.headers.get('Content-Length')),size);
  assert.equal(f.streamRequests.length,0);
  for (const [range,expected,n] of [['0-15','0-15',16],[(size-8)+'-',(size-8)+'-'+(size-1),8],
    ['200-220','200-220',21],['-10',(size-10)+'-'+(size-1),10]]) {
    const res = await c.request(path,'GET',null,{Range:'bytes='+range});
    assert.equal(res.status,206);
    assert.equal(res.headers.get('Content-Range'),'bytes ' + expected + '/' + size);
    assert.equal(res.headers.get('X-Secret'),null);
    assert.equal(res.headers.get('Set-Cookie'),null);
    assert.deepEqual(Buffer.from(await res.arrayBuffer()), Buffer.alloc(n,42));
  }
  for (const range of [size + '-', '1-0','-0','0-2,3-4']) {
    const res = await c.request(path,'GET',null,{Range:'bytes='+range});
    assert.equal(res.status,416);
    assert.equal(res.headers.get('Content-Range'),'bytes */' + size);
  }
  assert.equal(f.streamRequests.length,4);
  assert.ok(f.streamRequests.every(r => r.url.searchParams.get('index') === '13'));
  assert.equal((await c.request(path,'DELETE')).status,204);
  assert.equal((await c.request(path)).status,404);
  const newer = await c.play();
  assert.equal((await c.request(path,'DELETE')).status,204);
  assert.equal((await c.request(newer,'HEAD')).status,200);
  assert.deepEqual(f.actions.map(a => a.action),['add','rem','add']);
});

test('metadata polling selects the requested episode by actual file id', async t => {
  const f = await mock(t,{pending:true,title:'Круг S1E1-9 (2022) | RUS MVO',
    files:[{id:14,length:size,path:'video.S01E02.mkv'}, {id:24,length:size,path:'video.S01E03.mkv'}]});
  const c = await f.client();
  const path = await c.play({...movie,season:1,episode:3});
  const res = await c.request(path,'GET',null,{Range:'bytes=0-9'});
  assert.equal(res.status,206);
  assert.equal(f.streamRequests[0].url.searchParams.get('index'),'24');
  assert.deepEqual(f.actions.map(a => a.action),['add','get']);
});

test('default Media3 GET needs no Range header or redirect', async t => {
  const f = await mock(t,{files:[{id:1,length:5,path:'movie.mp4'}]});
  const c = await f.client();
  const path = await c.play();
  const res = await c.request(path);
  assert.equal(res.status,200);
  assert.equal(res.headers.get('Content-Length'),'5');
  assert.equal(await res.text(),'first');
  const {url, range} = f.streamRequests[0];
  assert.equal(range,undefined);
  assert.ok(url.searchParams.has('play'));
  assert.equal(url.searchParams.get('link'),hash);
  assert.equal(url.searchParams.get('index'),'1');
});

test('no file match or unsafe cache setting gives an error and no active torrent', async t => {
  const f = await mock(t,{files:[{id:3,length:20,path:'cover.jpg'}]});
  const c = await f.client();
  const body = {...movie,id:(await c.search())[0].id};
  assert.equal((await c.request('play','POST',body)).status,422);
  assert.deepEqual(f.actions.map(a => a.action),['add','rem']);
  f.rejectSettings = true;
  f.settings.UseDisk = true;
  assert.equal((await c.request('play','POST',body)).status,502);
  assert.equal(f.actions.filter(a => a.action === 'add').length,1);
});

test('cancelled preparation and idle expiry stop downloads', async t => {
  const f = await mock(t,{pending:true,idleMs:80});
  const c = await f.client();
  const body = {...movie,id:(await c.search())[0].id};
  const controller = new AbortController();
  const cancelled = c.request('play','POST',body,{},controller.signal);
  await until(() => f.actions.length > 0);
  controller.abort();
  await assert.rejects(cancelled, {name:'AbortError'});
  await until(() => f.actions[1]?.action === 'rem');
  f.pending = false;
  const path = await c.play();
  await until(() => f.actions[3]?.action === 'rem');
  assert.equal((await c.request(path)).status,404);
});

test('upstream interruption and redirection fail closed, DELETE aborts an active read', async t => {
  const f = await mock(t,{redirect:true});
  const c = await f.client();
  const path = await c.play();
  const read = () => c.request(path,'GET',null,{Range:'bytes=0-'});
  assert.equal((await read()).status,502);
  assert.ok(!f.requests.some(r => r.url.pathname === '/untrusted'));
  f.redirect = false;
  f.interrupt = true;
  assert.equal((await read()).status,502);
  f.interrupt = false;
  f.hang = true;
  const res = await read();
  assert.equal(res.status,206);
  const broken = assert.rejects(res.arrayBuffer());
  assert.equal((await c.request(path,'DELETE')).status,204);
  await broken;
  await until(() => f.stopped);
  assert.deepEqual(f.actions.map(a => a.action),['add','rem']);
});
