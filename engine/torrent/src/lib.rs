mod bencode;
mod discovery;
mod peer;
mod window;

use std::{
    sync::{Arc, Mutex, OnceLock},
    time::Duration,
};
use tokio::{
    runtime::{Builder, Runtime},
    sync::{watch, Semaphore},
    time::timeout,
};
use window::Window;

type Hash = [u8; 20];

struct Shared {
    metadata: OnceLock<Vec<u8>>,
    metadata_slots: Semaphore,
    window: Mutex<Option<Window>>,
    changed: watch::Sender<()>,
}

impl Shared {
    fn wake(&self) {
        self.changed.send_replace(());
    }
}

pub struct Session {
    runtime: Runtime,
    shared: Arc<Shared>,
    size: u64,
}

impl Session {
    fn open(hash: Hash, local_port: u16) -> Option<Self> {
        let runtime = Builder::new_multi_thread()
            .worker_threads(2)
            .enable_all()
            .build()
            .ok()?;
        let shared = Arc::new(Shared {
            metadata: OnceLock::new(),
            metadata_slots: Semaphore::new(2),
            window: Mutex::new(None),
            changed: watch::channel(()).0,
        });
        let mut id = [0; 20];
        getrandom::fill(&mut id).ok()?;
        runtime.spawn(peer::run(shared.clone(), hash, id, local_port));
        Some(Self {
            runtime,
            shared,
            size: 0,
        })
    }

    fn wait<T>(&self, mut check: impl FnMut() -> Option<T>) -> Option<T> {
        self.runtime.block_on(async {
            let mut rx = self.shared.changed.subscribe();
            timeout(Duration::from_millis(100), async {
                loop {
                    if let Some(value) = check() {
                        return value;
                    }
                    let _ = rx.changed().await;
                }
            })
            .await
            .ok()
        })
    }
}

// The Go caller owns one handle. All calls are serialized. Input slices are
// borrowed only for the duration of a call, never by a Tokio task.
#[no_mangle]
unsafe extern "C" fn vesper_open(hash: *const Hash) -> *mut Session {
    Session::open(*hash, 0).map_or(std::ptr::null_mut(), |s| Box::into_raw(Box::new(s)))
}

#[cfg(feature = "loopback-test")]
#[no_mangle]
unsafe extern "C" fn vesper_loopback(hash: *const Hash, port: u16) -> *mut Session {
    Session::open(*hash, port).map_or(std::ptr::null_mut(), |s| Box::into_raw(Box::new(s)))
}

#[no_mangle]
unsafe extern "C" fn vesper_metadata(s: &Session, len: &mut usize) -> *const u8 {
    let Some(bytes) = s.wait(|| s.shared.metadata.get()) else {
        return std::ptr::null();
    };
    *len = bytes.len();
    bytes.as_ptr()
}

#[no_mangle]
unsafe extern "C" fn vesper_configure(
    s: &mut Session,
    size: u64,
    stride: usize,
    hashes: *const u8,
    n: usize,
) -> bool {
    if s.size != 0 || n == 0 {
        return false;
    }
    let Ok(window) = Window::new(size, stride, std::slice::from_raw_parts(hashes, n)) else {
        return false;
    };
    s.size = size;
    *s.shared.window.lock().unwrap() = Some(window);
    s.shared.wake();
    true
}

#[no_mangle]
unsafe extern "C" fn vesper_read(
    s: &Session,
    offset: u64,
    end: u64,
    buf: *mut u8,
    n: usize,
) -> i32 {
    if offset >= end || end > s.size || n == 0 || n > 128 * 1024 {
        return -1;
    }
    let out = std::slice::from_raw_parts_mut(buf, (end - offset).min(n as u64) as usize);
    if s.shared
        .window
        .lock()
        .unwrap()
        .as_mut()
        .unwrap()
        .focus(offset, end)
    {
        s.shared.wake()
    }
    s.wait(|| {
        match s
            .shared
            .window
            .lock()
            .unwrap()
            .as_mut()
            .unwrap()
            .read(offset, out)
        {
            Ok(0) => None,
            Ok(len) => Some(len as i32),
            Err(_) => Some(-1),
        }
    })
    .unwrap_or(0)
}

#[no_mangle]
unsafe extern "C" fn vesper_close(s: *mut Session) {
    let session = Box::from_raw(s);
    session.runtime.shutdown_timeout(Duration::from_millis(500));
}
