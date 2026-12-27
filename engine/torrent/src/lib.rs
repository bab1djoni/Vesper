#![forbid(unsafe_code)]

mod aniliberty;
mod bencode;
#[path = "playback/cache_policy.rs"]
mod cache_policy;
pub mod catalog;
mod discovery;
#[path = "playback/endpoints.rs"]
pub mod endpoints;
#[path = "playback/image_url.rs"]
pub mod image_url;
#[path = "playback/manifest.rs"]
mod manifest;
mod metadata;
mod peer;
mod protocol;
#[path = "playback/provider_policy.rs"]
pub mod provider_policy;
#[path = "playback/provider_url.rs"]
pub mod provider_url;
mod providers;
#[path = "playback/rewind.rs"]
mod rewind;
mod swarm_cache;
mod trackers;

pub use providers::{anime_sources, exact_mobile, lookup_session, lookup_value, mobile_search};
mod stream;
#[path = "playback/transfer.rs"]
mod transfer;
mod window;

pub use aniliberty::{release_document, valid_hls};

pub async fn liberty_reply(
    query: &serde_json::Value,
    release: Option<&serde_json::Value>,
) -> Result<serde_json::Value, &'static str> {
    let query: catalog::Query = serde_json::from_value(query.clone()).map_err(|_| "invalid")?;
    let streams = aniliberty::streams(&query, release)
        .await
        .map_err(|_| "network")?;
    Ok(serde_json::json!({"streams":streams}))
}

/// Byte range of the season marker and its number. Sites may only strip a trailing marker.
pub fn anime_season(title: &str) -> Option<(std::ops::Range<usize>, i32)> {
    static SEASON: std::sync::LazyLock<regex::Regex> = std::sync::LazyLock::new(|| {
        regex::Regex::new(r"(?i)(?:^|\s|[(\[])\s*(?:(?:сезон|season)\s+([0-9]{1,2})|([0-9]{1,2})(?:-й|st|nd|rd|th)?\s+(?:сезон|season))\s*[\])]?(?:$|[.:]|\s)").unwrap()
    });
    let m = SEASON.captures(title)?;
    let n = m.get(1).or_else(|| m.get(2))?.as_str().parse().ok()?;
    Some((m.get(0)?.range(), n))
}
pub use protocol::run;
use std::sync::{
    atomic::{AtomicU64, Ordering},
    Arc, Mutex, OnceLock,
};
use tokio::sync::{watch, Semaphore};
use window::Window;

type Hash = [u8; 20];

struct Shared {
    attempts: AtomicU64,
    connected: AtomicU64,
    received: AtomicU64,
    sources: Mutex<Vec<discovery::Address>>,
    metadata: OnceLock<Vec<u8>>,
    metadata_blocks: AtomicU64,
    metadata_slots: Semaphore,
    window: Mutex<Option<Window>>,
    changed: watch::Sender<()>,
}

impl Shared {
    fn wake(&self) {
        self.changed.send_replace(());
    }

    fn duration(&self, ms: u64) {
        if self
            .window
            .lock()
            .unwrap()
            .as_mut()
            .is_some_and(|w| w.duration(ms))
        {
            self.wake()
        }
    }
    async fn report(self: Arc<Self>) {
        use std::{
            io::Write,
            time::{Duration, Instant},
        };
        let mut last = Instant::now();
        let mut before = 0;
        loop {
            let peers = self.connected.load(Ordering::Relaxed);
            let bytes = self.received.load(Ordering::Relaxed);
            let rate = ((bytes - before) as f64 / last.elapsed().as_secs_f64().max(0.001) / 1024.)
                .round() as u64;
            before = bytes;
            last = Instant::now();
            let coverage = self.window.lock().unwrap().as_ref().map(Window::coverage);
            let (end, length) = coverage.unwrap_or_default();
            let stage = if coverage.is_some() {
                if end > 0 {
                    "Загрузка"
                } else {
                    "Первые фрагменты"
                }
            } else if self.metadata.get().is_some() {
                "Выбор файла"
            } else if peers > 0 {
                "Метаданные"
            } else {
                if self.attempts.load(Ordering::Relaxed) == 0 {
                    "Поиск"
                } else {
                    "Подключение"
                }
            };
            let status = if coverage.is_none() && self.metadata.get().is_none() {
                let attempts = self.attempts.load(Ordering::Relaxed);
                format!("{stage} · попыток {attempts} · пиров {peers}")
            } else {
                format!("{stage} · пиров {peers} · {rate} КиБ/с")
            };
            if writeln!(
                std::io::stderr(),
                "{}",
                serde_json::json!({"torrent":status,"end":end,"length":length,"attempts":self.attempts.load(Ordering::Relaxed),"peers":peers,"speedKiB":rate})
            )
            .is_err()
            {
                break;
            }
            tokio::time::sleep(Duration::from_millis(650)).await;
        }
    }

    fn start(hash: Hash, local_port: u16) -> Option<Arc<Self>> {
        let shared = Arc::new(Shared {
            attempts: AtomicU64::new(0),
            connected: AtomicU64::new(0),
            received: AtomicU64::new(0),
            sources: Mutex::default(),
            metadata: OnceLock::new(),
            metadata_blocks: Default::default(),
            metadata_slots: Semaphore::new(2),
            window: Mutex::new(None),
            changed: watch::channel(()).0,
        });
        if local_port == 0 {
            if let Some(info) = swarm_cache::info(&hash) {
                let _ = shared.metadata.set(info);
            }
        }
        if std::env::var_os("VESPER_PROGRESS").is_some() {
            tokio::spawn(shared.clone().report());
        }
        let mut id = [0; 20];
        getrandom::fill(&mut id).ok()?;
        tokio::spawn(peer::run(shared.clone(), hash, id, local_port));
        Some(shared)
    }
}

#[derive(Clone)]
struct Video {
    shared: Arc<Shared>,
    start: u64,
    length: u64,
    extension: &'static str,
    reading: Arc<tokio::sync::Mutex<()>>,
}

impl Video {
    async fn read(&self, at: u64, len: usize) -> std::io::Result<Vec<u8>> {
        use std::io::ErrorKind;
        if at > self.length {
            return Err(ErrorKind::UnexpectedEof.into());
        }
        if at == self.length {
            return Ok(Vec::new());
        }
        let mut data = vec![0; (len as u64).min(self.length - at) as usize];
        let offset = self.start + at;
        let cached = |out: &mut [u8]| {
            self.shared
                .window
                .lock()
                .unwrap()
                .as_mut()
                .unwrap()
                .read(offset, out)
        };
        // Only one Range can steer prefetch. A concurrent cache hit may finish
        // immediately without redirecting the window away from a pending miss.
        let _turn = match self.reading.try_lock() {
            Ok(turn) => turn,
            Err(_) => {
                let n = cached(&mut data)?;
                if n > 0 {
                    data.truncate(n);
                    return Ok(data);
                }
                self.reading.lock().await
            }
        };
        let mut changed = self.shared.changed.subscribe();
        if self
            .shared
            .window
            .lock()
            .unwrap()
            .as_mut()
            .unwrap()
            .focus(offset, self.start + self.length)
        {
            self.shared.wake();
        }
        loop {
            let n = cached(&mut data)?;
            if n > 0 {
                data.truncate(n);
                return Ok(data);
            }
            changed.changed().await.map_err(|_| ErrorKind::BrokenPipe)?;
        }
    }
}

#[tokio::test]
async fn cached_range_does_not_wait_for_or_redirect_a_missing_piece() {
    use futures_util::FutureExt;
    use sha1::{Digest, Sha1};
    use window::BLOCK;

    let piece = vec![7; BLOCK];
    let length = 4 * BLOCK as u64;
    let mut window = Window::new(length, BLOCK, &Sha1::digest(&piece).repeat(4)).unwrap();
    window.start(0..length, 0);
    let first = window.claim(1, |i| i == 0).unwrap();
    assert!(window.accept(1, first, &piece).unwrap());
    let video = Video {
        shared: Arc::new(Shared {
            attempts: Default::default(),
            connected: Default::default(),
            received: Default::default(),
            sources: Default::default(),
            metadata: Default::default(),
            metadata_blocks: Default::default(),
            metadata_slots: Semaphore::new(2),
            window: Mutex::new(Some(window)),
            changed: watch::channel(()).0,
        }),
        start: 0,
        length,
        extension: ".mkv",
        reading: Default::default(),
    };
    let coverage = || {
        video
            .shared
            .window
            .lock()
            .unwrap()
            .as_ref()
            .unwrap()
            .coverage()
            .0
    };
    let missing = video.read(BLOCK as u64, 2);
    tokio::pin!(missing);
    assert!(futures_util::poll!(&mut missing).is_pending());
    assert_eq!(coverage(), 0);

    // A second miss must still queue. A hit stops exactly at the next piece.
    assert!(video.read(2 * BLOCK as u64, 1).now_or_never().is_none());
    let cached = video.read(BLOCK as u64 - 1, 2).now_or_never();
    assert_eq!(
        cached.expect("cached Range blocked by a miss").unwrap(),
        [7]
    );
    assert_eq!(coverage(), 0);

    {
        let mut guard = video.shared.window.lock().unwrap();
        let window = guard.as_mut().unwrap();
        let next = window.claim(1, |_| true).unwrap();
        assert_eq!(next.piece, 1);
        assert!(window.accept(1, next, &piece).unwrap());
    }
    video.shared.wake();
    assert_eq!(missing.now_or_never().unwrap().unwrap(), [7, 7]);
    // Uncontended reads must still move the normal prefetch window on cache hits.
    assert!(video.read(2 * BLOCK as u64, 1).now_or_never().is_none());
    assert_eq!(coverage(), 0);
    assert_eq!(video.read(0, 1).await.unwrap(), [7]);
    assert_eq!(coverage(), 2 * BLOCK as u64);
}
