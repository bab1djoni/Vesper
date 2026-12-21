use crate::{
    bencode::{header, Value},
    discovery::{self, Address, Peers},
    window::{Request, BLOCK},
    Hash, Shared,
};
use sha1::{Digest, Sha1};
use std::{
    collections::HashSet,
    io::{self, ErrorKind::InvalidData},
    sync::Arc,
    time::Duration,
};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    net::TcpStream,
    sync::{mpsc, Semaphore},
    task::JoinSet,
    time::{timeout, Instant},
};

const PIPELINE: usize = 24;
const MAX_METADATA: usize = 8 << 20;
const WAIT: Duration = Duration::from_secs(5);

pub async fn run(shared: Arc<Shared>, hash: Hash, id: Hash, local_port: u16) {
    let (send, mut receive) = mpsc::channel(160);
    let (trackers, mut candidates) = mpsc::channel(160);
    let local = local_port != 0;
    let local_addr = Address::new(std::net::Ipv4Addr::LOCALHOST, local_port);
    if local {
        let _ = send.try_send(local_addr);
    } else {
        let known = crate::swarm_cache::addresses(Some(&hash));
        for &peer in &known {
            let _ = send.try_send(peer);
        }
        let fallback = trackers.clone();
        let stats = shared.clone();
        tokio::spawn(async move {
            tokio::time::sleep(Duration::from_millis(750)).await;
            if stats.connected.load(std::sync::atomic::Ordering::Relaxed) == 0 {
                crate::trackers::https(id, hash, &fallback).await;
            }
        });
        let tracker_peers = trackers;
        let state = shared.clone();
        tokio::spawn(async move {
            if !known.is_empty() {
                tokio::time::sleep(Duration::from_secs(2)).await;
                if state.received.load(std::sync::atomic::Ordering::Relaxed) > 0 {
                    return;
                }
            }
            crate::trackers::discover(id, hash, tracker_peers).await
        });
        tokio::spawn(discovery::discover(id, hash, send.clone()));
    }
    // Do not let a large tracker response occupy every TCP slot before
    // DHT and PEX can offer peers. Keep cached, proven sources first.
    let dialing = Arc::new(Semaphore::new(16));
    let mut tasks = JoinSet::new();
    let mut active = HashSet::new();
    let mut tracker_active = 0usize;
    let mut serial = 0u64;
    loop {
        let (addr, tracker) = tokio::select! {
            Some(addr) = receive.recv(), if tasks.len() < 28 => (addr, false),
            Some(addr) = candidates.recv(), if tracker_active < 6 && tasks.len() < 28 => (addr, true),
            Some(result) = tasks.join_next(), if !tasks.is_empty() => {
                let Ok((finished, from_tracker)) = result else { continue };
                active.remove(&finished);
                tracker_active -= usize::from(from_tracker);
                continue;
            }
        };
        let allowed = if local {
            addr == local_addr
        } else {
            discovery::public(addr)
        };
        if !allowed || !active.insert(addr) {
            continue;
        }
        tracker_active += usize::from(tracker);
        serial += 1;
        let number = serial;
        let shared = shared.clone();
        let peers = send.clone();
        let dialing = dialing.clone();
        tasks.spawn(async move {
            let _ = connect(addr, hash, id, number, &shared, &peers, dialing).await;
            if let Some(window) = shared.window.lock().unwrap().as_mut() {
                window.release(number)
            }
            shared.wake();
            (addr, tracker)
        });
    }
}

async fn connect(
    addr: Address,
    hash: Hash,
    id: Hash,
    number: u64,
    shared: &Shared,
    peers: &Peers,
    dialing: Arc<Semaphore>,
) -> io::Result<()> {
    let permit = dialing.acquire().await.unwrap();
    shared
        .attempts
        .fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    // Allow one TCP retransmission, then let the next candidate try.
    let mut stream = timeout(Duration::from_millis(1800), TcpStream::connect(addr)).await??;
    drop(permit);
    stream.set_nodelay(true)?;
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
                    crate::swarm_cache::remember(Some(&hash), &list);
                }
            }
        }
        peer.schedule(shared, number, &mut out)?;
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
                    if fetch.accept(raw)? {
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
                if let Some(added) = header(&mut &raw[..])?
                    .field(b"added")
                    .and_then(Value::bytes)
                {
                    discovery::offer(peers, added);
                }
            }
            _ => {}
        }
        Ok(())
    }
}
