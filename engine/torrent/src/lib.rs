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

pub use providers::{anime_sources, exact_mobile, lookup_value, mobile_search};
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
            let status = format!("{stage} · пиров {peers} · {rate} КиБ/с");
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
        // A stream may have concurrent Range requests, but the piece scheduler
        // tracks one active window. Release it between blocks and on cancellation.
        let _turn = self.reading.lock().await;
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
            let n = self
                .shared
                .window
                .lock()
                .unwrap()
                .as_mut()
                .unwrap()
                .read(offset, &mut data)?;
            if n > 0 {
                data.truncate(n);
                return Ok(data);
            }
            changed.changed().await.map_err(|_| ErrorKind::BrokenPipe)?;
        }
    }
}
