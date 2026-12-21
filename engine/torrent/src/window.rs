use sha1::{Digest, Sha1};
use std::{
    collections::{BTreeMap, HashMap},
    fs::File,
    io::{self, Read, Seek, SeekFrom, Write},
    ops::Range,
    time::{Duration, Instant},
};

pub const BLOCK: usize = 16 * 1024;
const CACHE: usize = 128 << 20;
const UNVERIFIED: usize = 32 << 20;
const AHEAD: usize = 12 << 20;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Request {
    pub piece: usize,
    pub begin: usize,
    pub len: usize,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Status {
    Free,
    Requested(u64, Instant, Option<u64>),
    Received,
}

struct Partial {
    data: Vec<u8>,
    blocks: Vec<Status>,
    missing: usize,
}

impl Partial {
    fn new(size: usize) -> Self {
        let missing = size.div_ceil(BLOCK);
        Self {
            data: vec![0; size],
            blocks: vec![Status::Free; missing],
            missing,
        }
    }
}

struct Cache {
    file: File,
    slots: HashMap<usize, (u64, u64)>,
    tick: u64,
    stride: usize,
    capacity: usize,
}

impl Cache {
    fn new(stride: usize, limit: usize) -> io::Result<Self> {
        Ok(Self {
            file: tempfile::tempfile_in(".")?,
            slots: HashMap::new(),
            tick: 0,
            stride,
            capacity: limit / stride,
        })
    }

    fn put(&mut self, piece: usize, data: &[u8]) -> io::Result<()> {
        let base = if self.slots.len() == self.capacity {
            let victim = *self.slots.iter().min_by_key(|(_, (_, age))| age).unwrap().0;
            self.slots.remove(&victim).unwrap().0
        } else {
            (self.slots.len() * self.stride) as u64
        };
        self.file.seek(SeekFrom::Start(base))?;
        self.file.write_all(data)?;
        self.tick += 1;
        self.slots.insert(piece, (base, self.tick));
        Ok(())
    }

    fn read(&mut self, piece: usize, offset: usize, out: &mut [u8]) -> io::Result<bool> {
        let Some((base, age)) = self.slots.get_mut(&piece) else {
            return Ok(false);
        };
        self.tick += 1;
        *age = self.tick;
        self.file.seek(SeekFrom::Start(*base + offset as u64))?;
        self.file.read_exact(out)?;
        Ok(true)
    }
}

pub struct Window {
    size: u64,
    stride: usize,
    hashes: Vec<u8>,
    wanted: Range<usize>,
    tail: Option<usize>,
    ahead: u64,
    file: Range<u64>,
    offset: u64,
    partial: BTreeMap<usize, Partial>,
    cache: Cache,
    failed: bool,
}

impl Window {
    pub fn new(size: u64, stride: usize, hashes: &[u8]) -> io::Result<Self> {
        if !(BLOCK..=UNVERIFIED).contains(&stride)
            || size == 0
            || size.div_ceil(stride as u64) > 300_000
            || hashes.len() != size.div_ceil(stride as u64) as usize * 20
        {
            return Err(io::ErrorKind::InvalidData.into());
        }
        Ok(Self {
            size,
            stride,
            hashes: hashes.to_vec(),
            wanted: 0..0,
            tail: None,
            ahead: AHEAD as u64,
            file: 0..size,
            offset: 0,
            partial: BTreeMap::new(),
            cache: Cache::new(stride, CACHE)?,
            failed: false,
        })
    }

    fn piece_size(&self, index: usize) -> usize {
        (self.size - index as u64 * self.stride as u64).min(self.stride as u64) as usize
    }

    pub fn start(&mut self, file: Range<u64>, budget: u64) {
        if budget > 0 {
            let limit = budget.clamp(32 << 20, crate::cache_policy::MAX_CACHE);
            self.cache.capacity = limit as usize / self.stride;
        }
        self.file = file;
        self.tail = Some(((self.file.end - 1) / self.stride as u64) as usize);
        self.focus(self.file.start, self.file.end);
    }
    pub fn duration(&mut self, ms: u64) -> bool {
        if !(1000..=604800000).contains(&ms) {
            return false;
        }
        let length = self.file.end - self.file.start;
        let bytes = (u128::from(length) * u128::from(crate::cache_policy::AHEAD_MS)
            / u128::from(ms))
        .min(u128::from(length)) as u64;
        if bytes == self.ahead {
            return false;
        }
        self.ahead = bytes;
        self.focus(self.offset, self.file.end)
    }
    pub fn coverage(&self) -> (u64, u64) {
        let mut i = self.wanted.start;
        while i < self.wanted.end && self.cache.slots.contains_key(&i) {
            i += 1
        }
        if i == self.wanted.start {
            return (0, self.file.end - self.file.start);
        }
        let end = (i as u64 * self.stride as u64).min(self.file.end);
        (
            end.saturating_sub(self.file.start),
            self.file.end - self.file.start,
        )
    }
    pub fn focus(&mut self, offset: u64, end: u64) -> bool {
        let first = (offset / self.stride as u64) as usize;
        // A short probe at EOF must not cancel the first frame in flight.
        if self.tail == Some(first)
            && !self.wanted.is_empty()
            && self.cache.capacity > 1
            && self.stride <= UNVERIFIED / 2
        {
            return false;
        }
        self.offset = offset;
        let last = end
            .min(offset.saturating_add(self.ahead))
            .div_ceil(self.stride as u64) as usize;
        let wanted = first..last.min(first + (self.cache.capacity * 3 / 4).max(1));
        if self.wanted == wanted {
            return false;
        }
        self.partial.retain(|i, _| {
            wanted.contains(i) || (self.tail == Some(*i) && self.stride <= UNVERIFIED / 2)
        });
        self.wanted = wanted;
        true
    }

    pub fn read(&mut self, offset: u64, out: &mut [u8]) -> io::Result<usize> {
        if self.failed {
            return Err(io::ErrorKind::Other.into());
        }
        let piece = (offset / self.stride as u64) as usize;
        let start = (offset % self.stride as u64) as usize;
        let n = out.len().min(self.piece_size(piece) - start);
        Ok(if self.cache.read(piece, start, &mut out[..n])? {
            n
        } else {
            0
        })
    }

    pub fn claim(&mut self, peer: u64, has: impl Fn(usize) -> bool) -> Option<Request> {
        let first = self.wanted.start;
        let tail = self
            .tail
            .filter(|&t| t != first && self.cache.capacity > 1 && self.stride <= UNVERIFIED / 2);
        // Prefer the first frame and the container index, then fill the forward window.
        let order = self
            .wanted
            .clone()
            .take(1)
            .chain(tail)
            .chain(self.wanted.clone().skip(1).filter(|i| Some(*i) != tail));
        for piece in order {
            if self.cache.slots.contains_key(&piece) || !has(piece) {
                continue;
            }
            let priority = piece == first || Some(piece) == tail;
            if !self.partial.contains_key(&piece) && self.partial.len() >= UNVERIFIED / self.stride
            {
                if !priority {
                    continue;
                }
                // A rare first piece may become available after the scratch space fills up.
                let Some(victim) = self
                    .partial
                    .keys()
                    .rev()
                    .copied()
                    .find(|&i| i != first && Some(i) != tail)
                else {
                    continue;
                };
                self.partial.remove(&victim);
            }
            let size = self.piece_size(piece);
            let part = self
                .partial
                .entry(piece)
                .or_insert_with(|| Partial::new(size));
            let block = part
                .blocks
                .iter()
                .position(|s| *s == Status::Free)
                .or_else(|| {
                    if !priority {
                        return None;
                    }
                    part.blocks.iter().position(|s| {
                        matches!(s, Status::Requested(owner, at, None)
                        if *owner != peer && at.elapsed() >= Duration::from_millis(650))
                    })
                });
            if let Some(i) = block {
                part.blocks[i] = match part.blocks[i] {
                    Status::Requested(owner, at, _) => Status::Requested(owner, at, Some(peer)),
                    _ => Status::Requested(peer, Instant::now(), None),
                };
                let begin = i * BLOCK;
                return Some(Request {
                    piece,
                    begin,
                    len: BLOCK.min(size - begin),
                });
            }
        }
        None
    }

    pub fn pending(&self, peer: u64, r: Request) -> bool {
        self.partial
            .get(&r.piece)
            .is_some_and(|p| matches!(p.blocks[r.begin/BLOCK], Status::Requested(owner,_,other) if owner==peer || other==Some(peer)))
    }

    pub fn release(&mut self, peer: u64) {
        for part in self.partial.values_mut() {
            for status in &mut part.blocks {
                *status = match *status {
                    Status::Requested(owner, at, Some(other)) if owner == peer => {
                        Status::Requested(other, at, None)
                    }
                    Status::Requested(owner, _, None) if owner == peer => Status::Free,
                    Status::Requested(owner, at, Some(other)) if other == peer => {
                        Status::Requested(owner, at, None)
                    }
                    current => current,
                };
            }
        }
    }

    pub fn accept(&mut self, peer: u64, r: Request, bytes: &[u8]) -> io::Result<bool> {
        if !self.pending(peer, r) {
            return Ok(false);
        }
        if bytes.len() != r.len {
            return Err(io::ErrorKind::InvalidData.into());
        }
        let part = self.partial.get_mut(&r.piece).unwrap();
        part.data[r.begin..r.begin + r.len].copy_from_slice(bytes);
        part.blocks[r.begin / BLOCK] = Status::Received;
        part.missing -= 1;
        if part.missing != 0 {
            return Ok(false);
        }
        let data = self.partial.remove(&r.piece).unwrap().data;
        if Sha1::digest(&data)[..] != self.hashes[r.piece * 20..r.piece * 20 + 20] {
            return Err(io::ErrorKind::InvalidData.into());
        }
        if let Err(e) = self.cache.put(r.piece, &data) {
            self.failed = true;
            return Err(e);
        }
        Ok(true)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn preloads_first_and_tail_then_five_minutes_with_bounded_scratch() {
        let stride = 1 << 20;
        let length = 600 * stride;
        let mut w = Window::new(length as u64, stride, &[0; 600 * 20]).unwrap();
        w.start(0..length as u64, 256 << 20);
        assert_eq!(w.claim(1, |_| true).unwrap().piece, 0);
        assert_eq!(w.claim(2, |i| i > 0).unwrap().piece, 599);
        assert!(!w.focus(length as u64 - 1, length as u64));
        assert_eq!(w.wanted.start, 0);
        assert!(w.duration(1800_000));
        assert_eq!(w.wanted, 0..100);
        assert!(w.duration(600_000));
        assert_eq!(w.wanted, 0..192);
        assert!(!w.duration(0));
        assert!(w.focus(250 << 20, length as u64));
        assert_eq!(w.wanted.start, 250);
        assert!(!w.partial.contains_key(&0));
        assert!(w.partial.contains_key(&599));
    }

    #[test]
    fn late_first_piece_can_displace_speculative_work_after_seek() {
        let size = 100 << 20;
        let mut w = Window::new(size, 1 << 20, &[0; 100 * 20]).unwrap();
        w.start(0..size, 128 << 20);
        w.duration(310_000);
        w.focus(10 << 20, size);
        assert_eq!(w.coverage(), (0, size));
        for i in 11..43 {
            assert_eq!(w.claim(1, |n| n == i).unwrap().piece, i);
        }
        assert_eq!(w.claim(2, |_| true).unwrap().piece, 10);
        assert_eq!(w.claim(3, |n| n == 99).unwrap().piece, 99);
        assert_eq!(w.partial.len(), 32);
        assert!(w.partial.contains_key(&10));
    }

    #[test]
    fn slow_first_block_can_be_completed_by_another_peer() {
        let bytes = vec![7; BLOCK];
        let mut w = Window::new(BLOCK as u64, BLOCK, &Sha1::digest(&bytes)).unwrap();
        w.start(0..BLOCK as u64, 32 << 20);
        let req = w.claim(1, |_| true).unwrap();
        assert!(w.claim(2, |_| true).is_none());
        w.partial.get_mut(&0).unwrap().blocks[0] =
            Status::Requested(1, Instant::now() - Duration::from_secs(1), None);
        assert_eq!(w.claim(2, |_| true), Some(req));
        assert!(w.claim(3, |_| true).is_none());
        assert!(w.accept(2, req, &bytes).unwrap());
        assert!(!w.pending(1, req));
        assert!(!w.accept(1, req, &bytes).unwrap());
        assert_eq!(w.coverage(), (BLOCK as u64, BLOCK as u64));
    }

    #[test]
    fn bounded_scratch_and_eviction() {
        let mut c = Cache::new(BLOCK, BLOCK * 4).unwrap();
        for i in 0..48 {
            c.put(i, &vec![i as u8; BLOCK]).unwrap();
        }
        assert_eq!(c.file.metadata().unwrap().len(), 4 * BLOCK as u64);
        let mut b = [0];
        assert!(!c.read(0, 0, &mut b).unwrap());
        assert!(c.read(47, BLOCK - 1, &mut b).unwrap());
        assert_eq!(b, [47]);
    }

    #[test]
    fn corrupt_or_stale_blocks_never_reach_the_player() {
        let data = vec![7; BLOCK];
        let hash = Sha1::digest(&data);
        let mut w = Window::new(2 * BLOCK as u64, BLOCK, &hash.repeat(2)).unwrap();
        w.focus(0, BLOCK as u64);
        let req = w.claim(1, |_| true).unwrap();
        assert!(w.accept(1, req, &vec![3; BLOCK]).is_err());
        assert_eq!(w.read(0, &mut [0]).unwrap(), 0);
        let retry = w.claim(2, |_| true).unwrap();
        w.focus(BLOCK as u64, 2 * BLOCK as u64);
        assert!(!w.accept(2, retry, &data).unwrap());
        let next = w.claim(3, |_| true).unwrap();
        assert_eq!(next.piece, 1);
        w.release(3);
        assert_eq!(w.claim(4, |_| true), Some(next));
        assert!(w.accept(4, next, &data).unwrap());
        assert_eq!(w.read(BLOCK as u64, &mut [0]).unwrap(), 1);
    }
}
