#[cfg(test)]
mod startup_tests;
mod transport;
use crate::{
    bencode::{header, Value},
    discovery::{self, Address, Peers},
    window::{Request, BLOCK},
    Hash, Shared,
};
use sha1::{Digest, Sha1};
use std::{
    collections::{HashSet, VecDeque},
    io::{self, ErrorKind::InvalidData},
    sync::{atomic::Ordering::Relaxed, Arc, Mutex},
    time::Duration,
};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    sync::{mpsc, Semaphore},
    task::JoinSet,
    time::{sleep, sleep_until, timeout, Instant},
};

const PIPELINE: usize = 24;
const MAX_METADATA: usize = 8 << 20;
const START_GRACE: Duration = Duration::from_millis(1500);
const WAIT: Duration = Duration::from_secs(5);

async fn needs_tracker(state: &Shared, delay: Duration) -> bool {
    let deadline = Instant::now() + Duration::from_secs(2);
    sleep(delay).await;
    // A handshake gives the peer time to deliver data, not a permanent veto.
    if state.connected.load(Relaxed) > 0 && state.received.load(Relaxed) == 0 {
        sleep_until(deadline).await;
    }
    crate::trackers::stalled(state).await
}

#[cfg(test)]
pub(super) fn peer_state(connected: u64) -> Shared {
    Shared {
        attempts: Default::default(),
        connected: connected.into(),
        received: Default::default(),
        sources: Default::default(),
        metadata: Default::default(),
        metadata_blocks: Default::default(),
        metadata_slots: Semaphore::new(2),
        window: Default::default(),
        changed: tokio::sync::watch::channel(()).0,
    }
}

#[tokio::test]
async fn stale_cache_releases_trackers_early_and_active_transfer_skips_them() {
    let state = peer_state(0);
    let stale = needs_tracker(&state, Duration::from_millis(350));
    assert!(timeout(Duration::from_secs(1), stale).await.unwrap());
    state.connected.store(1, Relaxed);
    state.received.store(1, Relaxed);
    assert!(!needs_tracker(&state, Duration::from_millis(350)).await);
}

#[tokio::test]
async fn handshake_without_metadata_or_blocks_needs_backup_unless_choosing_a_file() {
    let waiting = peer_state(1);
    let choosing = peer_state(1);
    choosing.metadata.set(vec![1]).unwrap();
    let playing = peer_state(1);
    playing.metadata.set(vec![1]).unwrap();
    *playing.window.lock().unwrap() =
        Some(crate::Window::new(BLOCK as u64, BLOCK, &[0; 20]).unwrap());
    let delay = Duration::from_millis(750);
    let start = Instant::now();
    let decisions = tokio::join!(
        needs_tracker(&waiting, delay),
        timeout(Duration::from_millis(2500), needs_tracker(&choosing, delay)),
        needs_tracker(&playing, delay),
    );
    assert!(start.elapsed() >= Duration::from_secs(2));
    assert!(decisions.0 && decisions.1.is_err() && decisions.2);
}

pub async fn run(shared: Arc<Shared>, hash: Hash, id: Hash, local_port: u16) {
    let (send, receive) = mpsc::channel(160);
    // Two trackers per transport, up to 50 addresses per address family.
    let (udp, udp_peers) = mpsc::channel(100);
    let (https, https_peers) = mpsc::channel(200);
    let local = local_port != 0;
    let local_addr = Address::new(std::net::Ipv4Addr::LOCALHOST.into(), local_port);
    let known = if local {
        vec![local_addr]
    } else {
        let known = crate::swarm_cache::addresses(&hash);
        let cold = known.is_empty();
        let stats = shared.clone();
        tokio::spawn(async move {
            if needs_tracker(&stats, Duration::from_millis(750)).await {
                crate::trackers::https(id, hash, &https, &stats).await;
            }
        });
        let state = shared.clone();
        tokio::spawn(async move {
            if (cold && state.metadata.get().is_none())
                || needs_tracker(&state, Duration::from_millis(350)).await
            {
                crate::trackers::discover(id, hash, udp).await
            }
        });
        tokio::spawn(discovery::discover(id, hash, send.clone()));
        known
    };
    let queues = Candidates {
        known,
        discovered: receive,
        udp: udp_peers,
        https: https_peers,
    };
    queues
        .run(shared, hash, id, send, move |addr| {
            if local {
                addr == local_addr
            } else {
                discovery::public(addr)
            }
        })
        .await;
}

struct Candidates {
    known: Vec<Address>,
    discovered: mpsc::Receiver<Address>,
    udp: mpsc::Receiver<Address>,
    https: mpsc::Receiver<Address>,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Source {
    Cache,
    Discovery,
    Udp,
    Https,
}

const MAX_DIALS: usize = 32;
const MAX_CACHED: usize = 16;
const MAX_PEERS: usize = 48;
const MAX_DIRECT: usize = 32;
const PER_TRACKER_TRANSPORT: usize = 24;

struct DialSlots {
    all: Semaphore,
    cached: Semaphore,
}

impl DialSlots {
    fn new() -> Self {
        Self {
            all: Semaphore::new(MAX_DIALS),
            cached: Semaphore::new(MAX_CACHED / 2),
        }
    }

    async fn acquire(
        &self,
        source: Source,
    ) -> (
        tokio::sync::SemaphorePermit<'_>,
        Option<tokio::sync::SemaphorePermit<'_>>,
    ) {
        // A waiting cached address must never hold a global slot.
        let cached = if matches!(source, Source::Cache) {
            Some(self.cached.acquire().await.unwrap())
        } else {
            None
        };
        (self.all.acquire().await.unwrap(), cached)
    }
}

// Reserve a real, validated replacement before giving up a connection. Both
// fresh dials and handoffs obey the same global and per-source limits.
#[derive(Default)]
struct Waiting {
    next: [VecDeque<Address>; 4],
    running: [usize; 4],
}

impl Waiting {
    fn available(&self) -> Option<Source> {
        use Source::*;
        if self.running.iter().sum::<usize>() >= MAX_PEERS {
            return None;
        }
        let direct = self.running[Cache as usize] + self.running[Discovery as usize];
        // Share free slots across sources even if one tracker fills its queue first.
        [Https, Udp, Discovery, Cache]
            .into_iter()
            .filter(|&src| {
                let i = src as usize;
                !self.next[i].is_empty()
                    && match src {
                        Cache => direct < MAX_DIRECT && self.running[i] < MAX_CACHED,
                        Discovery => direct < MAX_DIRECT,
                        Udp | Https => self.running[i] < PER_TRACKER_TRANSPORT,
                    }
            })
            .min_by_key(|src| self.running[*src as usize])
    }

    fn take(&mut self) -> Option<(Address, Source)> {
        let src = self.available()?;
        self.running[src as usize] += 1;
        self.next[src as usize].pop_front().map(|addr| (addr, src))
    }

    fn replace(&mut self, source: Source) -> Option<(Address, Source)> {
        if self.available().is_some() {
            return None; // No need to disconnect anyone.
        }
        self.running[source as usize] -= 1;
        let next = self.take();
        if next.is_none() {
            self.running[source as usize] += 1;
        }
        next
    }
}

// Keep a bounded history even if DHT and PEX repeatedly return the same peers.
#[derive(Default)]
struct Recent(VecDeque<(Address, Instant)>);

impl Recent {
    fn record(&mut self, address: Address, now: Instant) {
        if self.0.len() == 512 {
            self.0.pop_front();
        }
        self.0.push_back((address, now));
    }

    fn cooling(&mut self, address: Address, now: Instant) -> bool {
        while self
            .0
            .front()
            .is_some_and(|(_, t)| now.duration_since(*t) >= Duration::from_secs(8))
        {
            self.0.pop_front();
        }
        self.0.iter().any(|(a, _)| *a == address)
    }
}

impl Candidates {
    async fn run(
        mut self,
        shared: Arc<Shared>,
        hash: Hash,
        id: Hash,
        send: Peers,
        allowed: impl Fn(Address) -> bool,
    ) {
        use Source::*;
        let dialing = Arc::new(DialSlots::new());
        let transport = Arc::new(transport::Transport::default());
        let waiting = Arc::new(Mutex::new(Waiting::default()));
        let mut recent = Recent::default();
        let mut known = self.known.into_iter();
        type Candidate = (Address, Source);
        let mut tasks: JoinSet<(Candidate, Option<Candidate>)> = JoinSet::new();
        let mut active = HashSet::new();
        let mut handoff = None;
        let mut serial = 0u64;
        loop {
            let ready = handoff.take().or_else(|| waiting.lock().unwrap().take());
            let Some((addr, source)) = ready else {
                let vacant = waiting
                    .lock()
                    .unwrap()
                    .next
                    .each_ref()
                    .map(|q| q.len() < MAX_PEERS);
                let (addr, source) = tokio::select! {
                    _ = std::future::ready(()), if vacant[Cache as usize] && known.len() > 0 =>
                        (known.next().unwrap(), Cache),
                    Some(addr) = self.discovered.recv(), if vacant[Discovery as usize] => (addr, Discovery),
                    Some(addr) = self.udp.recv(), if vacant[Udp as usize] => (addr, Udp),
                    Some(addr) = self.https.recv(), if vacant[Https as usize] => (addr, Https),
                    Some(result) = tasks.join_next(), if !tasks.is_empty() => {
                        let Ok(((finished, source), replacement)) = result else { continue };
                        active.remove(&finished);
                        recent.record(finished, Instant::now());
                        if replacement.is_none() {
                            waiting.lock().unwrap().running[source as usize] -= 1;
                        }
                        handoff = replacement;
                        continue;
                    }
                    else => return,
                };
                if allowed(addr) && !recent.cooling(addr, Instant::now()) && active.insert(addr) {
                    waiting.lock().unwrap().next[source as usize].push_back(addr);
                }
                continue;
            };
            serial += 1;
            let number = serial;
            let shared = shared.clone();
            let peers = send.clone();
            let dialing = dialing.clone();
            let transport = transport.clone();
            let waiting = waiting.clone();
            tasks.spawn(async move {
                let permits = dialing.acquire(source).await;
                shared.attempts.fetch_add(1, Relaxed);
                let socket = transport.dial(addr).await;
                drop(permits);
                let mut replacement = None;
                if let Ok(stream) = socket {
                    let _ = connect(stream, addr, hash, id, number, &shared, &peers, || {
                        replacement = waiting.lock().unwrap().replace(source);
                        replacement.is_some()
                    })
                    .await;
                }
                if let Some(window) = shared.window.lock().unwrap().as_mut() {
                    window.release(number)
                }
                shared.wake();
                ((addr, source), replacement)
            });
        }
    }
}

#[tokio::test]
async fn stalled_cached_dials_leave_slots_for_new_peers() {
    use futures_util::FutureExt;
    let slots = DialSlots::new();
    let mut held = Vec::new();
    for _ in 0..8 {
        held.push(slots.acquire(Source::Cache).now_or_never().unwrap());
    }
    let next = slots.acquire(Source::Cache);
    tokio::pin!(next);
    assert!((&mut next).now_or_never().is_none());
    for source in [Source::Discovery, Source::Udp, Source::Https]
        .into_iter()
        .cycle()
        .take(MAX_DIALS - 8)
    {
        held.push(slots.acquire(source).now_or_never().unwrap());
    }
    assert!(slots.acquire(Source::Discovery).now_or_never().is_none());
    drop(held.remove(0));
    assert!(next.now_or_never().is_some());
}

#[tokio::test]
async fn pending_handshakes_allow_other_sources_to_connect_in_parallel() {
    use tokio::net::TcpListener;
    let mut listeners = Vec::new();
    let mut addresses = Vec::new();
    for _ in 0..48 {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();
        listeners.push(listener);
        addresses.push(addr);
    }
    let (send, discovered) = mpsc::channel(16);
    let (from_udp, udp) = mpsc::channel(16);
    let (from_https, https) = mpsc::channel(16);
    let queues = Candidates {
        known: addresses[..16].to_vec(),
        discovered,
        udp,
        https,
    };
    let shared = Arc::new(peer_state(0));
    let task = tokio::spawn(
        queues.run(shared.clone(), [1; 20], [2; 20], send.clone(), |a| {
            a.ip().is_loopback()
        }),
    );
    let mut open = Vec::new();
    // Keep every connection waiting for a handshake. Only the scheduler can
    // make space for the next source, no peer has finished or timed out.
    timeout(Duration::from_secs(3), async {
        for index in 0..48 {
            match index {
                16..=31 => send.try_send(addresses[index]).unwrap(),
                32..=39 => from_udp.try_send(addresses[index]).unwrap(),
                40..=47 => from_https.try_send(addresses[index]).unwrap(),
                _ => {}
            }
            let (mut socket, _) = listeners[index].accept().await.unwrap();
            let mut handshake = [0; 68];
            socket.read_exact(&mut handshake).await.unwrap();
            assert_eq!(&handshake[28..48], &[1; 20]);
            open.push(socket);
        }
    })
    .await
    .unwrap();
    assert_eq!(open.len(), MAX_PEERS);
    assert_eq!(shared.attempts.load(Relaxed), MAX_PEERS as u64);
    task.abort();
}

async fn connect(
    mut stream: Box<dyn transport::PeerStream>,
    addr: Address,
    hash: Hash,
    id: Hash,
    number: u64,
    shared: &Shared,
    peers: &Peers,
    mut replace: impl FnMut() -> bool,
) -> io::Result<()> {
    let mut handshake = [0; 68];
    handshake[..20].copy_from_slice(b"\x13BitTorrent protocol");
    handshake[25] = 0x10;
    handshake[28..48].copy_from_slice(&hash);
    handshake[48..].copy_from_slice(&id);
    let mut reply = [0; 68];
    timeout(WAIT, async {
        stream.write_all(&handshake).await?;
        stream.read_exact(&mut reply).await
    })
    .await??;
    if reply[..20] != handshake[..20] || reply[28..48] != hash || reply[48..] == id {
        return Err(InvalidData.into());
    }
    let mut initial = Vec::new();
    if reply[25] & 0x10 != 0 {
        frame(&mut initial, b"\x14\0d1:md11:ut_metadatai1e6:ut_pexi2eee");
    }
    frame(&mut initial, &[2]);
    timeout(WAIT, stream.write_all(&initial)).await??;
    struct Connection<'a>(&'a Shared);
    impl Drop for Connection<'_> {
        fn drop(&mut self) {
            self.0
                .connected
                .fetch_sub(1, std::sync::atomic::Ordering::Relaxed);
        }
    }
    shared
        .connected
        .fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    let _active = Connection(shared);
    let mut peer = Peer::new();
    let connected_at = Instant::now();
    let mut video_since = None;
    let mut recorded = false;
    let mut changed = shared.changed.subscribe();
    let mut incoming = Vec::new();
    let mut buf = [0; BLOCK];
    let mut last_write = Instant::now();
    loop {
        let mut out = Vec::new();
        if shared.metadata.get().is_none() {
            if let Some((ext, len)) = peer.extension {
                if peer.fetch.is_none() {
                    if let Ok(permit) = shared.metadata_slots.try_acquire() {
                        peer.fetch = Some(Metadata {
                            _permit: permit,
                            ext,
                            bytes: vec![0; len],
                            received: vec![false; len.div_ceil(BLOCK)],
                            sent: 0,
                            progress: Instant::now(),
                        });
                    }
                }
            }
            if let Some(fetch) = &mut peer.fetch {
                fetch.request(&mut out)?;
            }
        } else {
            peer.fetch = None;
        }
        if peer.useful && !recorded && discovery::public(addr) {
            recorded = true;
            let mut list = shared.sources.lock().unwrap();
            if list.len() < 24 && !list.contains(&addr) {
                list.push(addr);
                if matches!(list.len(), 1..=4 | 8 | 16 | 24) {
                    crate::swarm_cache::remember(&hash, &list);
                }
            }
        }
        peer.schedule(shared, number, &mut out)?;
        // Start the video grace period only after the user has picked a file.
        // Never evict a peer waiting for its turn to fetch metadata.
        let idle = if shared.metadata.get().is_none() {
            match &peer.fetch {
                Some(fetch) => {
                    fetch.progress.elapsed() >= START_GRACE && !fetch.received.iter().any(|&b| b)
                }
                None => peer.extension.is_none() && connected_at.elapsed() >= START_GRACE,
            }
        } else if shared.received.load(Relaxed) == 0 && shared.window.lock().unwrap().is_some() {
            video_since.get_or_insert_with(Instant::now).elapsed() >= START_GRACE
                && peer.pending.is_empty()
        } else {
            false
        };
        if idle && replace() {
            return Ok(());
        }
        if out.is_empty() && last_write.elapsed() > Duration::from_secs(3) {
            frame(&mut out, &[])
        }
        if !out.is_empty() {
            timeout(WAIT, stream.write_all(&out)).await??;
            last_write = Instant::now();
        }
        tokio::select! {
            _=changed.changed()=>continue,
            _=tokio::time::sleep(Duration::from_millis(250))=>continue,
            n=stream.read(&mut buf)=>{
                let n=n?;
                if n==0 {return Ok(())}
                incoming.extend_from_slice(&buf[..n]);
                let mut consumed=0;
                while incoming.len()-consumed>=4 {
                    let len=integer(&incoming[consumed..]);
                    if len>128*1024 {return Err(InvalidData.into())}
                    if incoming.len()-consumed<4+len {break}
                    let start=consumed+4;
                    peer.message(&incoming[start..start+len],shared,number,peers,&hash)?;
                    consumed=start+len;
                }
                incoming.drain(..consumed);
            }
        }
    }
}

fn integer(b: &[u8]) -> usize {
    u32::from_be_bytes(b[..4].try_into().unwrap()) as usize
}

fn frame(out: &mut Vec<u8>, msg: &[u8]) {
    out.extend_from_slice(&(msg.len() as u32).to_be_bytes());
    out.extend_from_slice(msg);
}

fn request(out: &mut Vec<u8>, kind: u8, r: Request) {
    out.extend_from_slice(&[0, 0, 0, 13, kind]);
    for n in [r.piece, r.begin, r.len] {
        out.extend_from_slice(&(n as u32).to_be_bytes())
    }
}

struct Metadata<'a> {
    _permit: tokio::sync::SemaphorePermit<'a>,
    ext: u8,
    bytes: Vec<u8>,
    received: Vec<bool>,
    sent: usize,
    progress: Instant,
}

impl Metadata<'_> {
    fn request(&mut self, out: &mut Vec<u8>) -> io::Result<()> {
        if self.progress.elapsed() > WAIT {
            return Err(io::ErrorKind::TimedOut.into());
        }
        let received = self.received.iter().filter(|&&b| b).count();
        while self.sent < self.received.len() && self.sent - received < 8 {
            let msg = format!("d8:msg_typei0e5:piecei{}ee", self.sent);
            frame(out, &[&[20, self.ext][..], msg.as_bytes()].concat());
            self.sent += 1;
        }
        Ok(())
    }

    fn accept(&mut self, mut body: &[u8]) -> io::Result<bool> {
        let fields = header(&mut body)?;
        if fields.number(b"msg_type") != Some(1) {
            return Err(InvalidData.into());
        }
        let index = fields
            .number(b"piece")
            .filter(|&i| i < self.sent)
            .ok_or(InvalidData)?;
        let start = index * BLOCK;
        let n = BLOCK.min(self.bytes.len() - start);
        if body.len() != n || self.received[index] {
            return Err(InvalidData.into());
        }
        self.bytes[start..start + n].copy_from_slice(body);
        self.received[index] = true;
        self.progress = Instant::now();
        Ok(self.received.iter().all(|&b| b))
    }
}

struct Peer<'a> {
    extension: Option<(u8, usize)>,
    fetch: Option<Metadata<'a>>,
    bits: Vec<u8>,
    choked: bool,
    pending: Vec<(Request, Instant)>,
    since: Instant,
    useful: bool,
    pipeline: usize,
}

impl Peer<'_> {
    fn new() -> Self {
        Self {
            extension: None,
            fetch: None,
            bits: Vec::new(),
            choked: true,
            pending: Vec::new(),
            since: Instant::now(),
            useful: false,
            pipeline: 4,
        }
    }

    fn schedule(&mut self, shared: &Shared, number: u64, out: &mut Vec<u8>) -> io::Result<()> {
        if self.choked && self.since.elapsed() > Duration::from_secs(15) {
            return Err(io::ErrorKind::TimedOut.into());
        }
        let mut guard = shared.window.lock().unwrap();
        let Some(window) = guard.as_mut() else {
            return Ok(());
        };
        self.pending.retain(|&(r, _)| {
            if window.pending(number, r) {
                true
            } else {
                request(out, 8, r);
                false
            }
        });
        if self.pending.iter().any(|(_, t)| t.elapsed() > WAIT) {
            return Err(io::ErrorKind::TimedOut.into());
        }
        if self.choked {
            return Ok(());
        }
        while self.pending.len() < self.pipeline {
            let Some(r) = window.claim(number, |i| {
                self.bits
                    .get(i / 8)
                    .is_some_and(|b| b & (0x80 >> (i % 8)) != 0)
            }) else {
                break;
            };
            request(out, 6, r);
            self.pending.push((r, Instant::now()));
        }
        Ok(())
    }

    fn message(
        &mut self,
        msg: &[u8],
        shared: &Shared,
        number: u64,
        peers: &Peers,
        hash: &Hash,
    ) -> io::Result<()> {
        match msg {
            [0] => {
                self.choked = true;
                self.since = Instant::now();
                self.pending.clear();
                if let Some(w) = shared.window.lock().unwrap().as_mut() {
                    w.release(number)
                }
                shared.wake();
            }
            [1] => self.choked = false,
            [4, raw @ ..] if raw.len() == 4 => {
                let i = integer(raw);
                if i < 300_000 {
                    if self.bits.len() <= i / 8 {
                        self.bits.resize(i / 8 + 1, 0)
                    }
                    self.bits[i / 8] |= 0x80 >> (i % 8);
                }
            }
            [5, raw @ ..] if raw.len() <= 37500 => self.bits = raw.to_vec(),
            [7, raw @ ..] if raw.len() >= 8 => {
                let piece = integer(raw);
                let begin = integer(&raw[4..]);
                if let Some(i) = self
                    .pending
                    .iter()
                    .position(|(r, _)| r.piece == piece && r.begin == begin)
                {
                    let (r, sent) = self.pending.swap_remove(i);
                    if raw.len() - 8 != r.len {
                        return Err(InvalidData.into());
                    }
                    shared
                        .received
                        .fetch_add(r.len as u64, std::sync::atomic::Ordering::Relaxed);
                    self.pipeline = if sent.elapsed() < Duration::from_millis(450) {
                        (self.pipeline + 2).min(PIPELINE)
                    } else if sent.elapsed() > Duration::from_secs(1) {
                        (self.pipeline / 2).max(2)
                    } else {
                        self.pipeline
                    };
                    let mut guard = shared.window.lock().unwrap();
                    if let Some(window) = guard.as_mut() {
                        if window.accept(number, r, &raw[8..])? {
                            self.useful = true;
                            shared.wake()
                        }
                    }
                }
            }
            [20, 0, raw @ ..] => {
                let info = header(&mut &raw[..])?;
                let code = info.field(b"m").and_then(|v| v.number(b"ut_metadata"));
                if let (Some(ext @ 1..=255), Some(size @ 1..=MAX_METADATA)) =
                    (code, info.number(b"metadata_size"))
                {
                    self.extension = Some((ext as u8, size));
                }
            }
            [20, 1, raw @ ..] => {
                if let Some(fetch) = &mut self.fetch {
                    let complete = fetch.accept(raw)?;
                    shared.metadata_blocks.fetch_add(1, Relaxed);
                    if complete {
                        if Sha1::digest(&fetch.bytes)[..] != *hash {
                            return Err(InvalidData.into());
                        }
                        self.useful = true;
                        let _ = shared.metadata.set(std::mem::take(&mut fetch.bytes));
                        self.fetch = None;
                        shared.wake();
                    }
                }
            }
            [20, 2, raw @ ..] => {
                let msg = header(&mut &raw[..])?;
                if let Some(added) = msg.field(b"added").and_then(Value::bytes) {
                    discovery::offer(peers, added);
                }
                if let Some(added) = msg.field(b"added6").and_then(Value::bytes) {
                    discovery::offer6(peers, added);
                }
            }
            _ => {}
        }
        Ok(())
    }
}
