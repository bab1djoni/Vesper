//! Windows owns the HTTP client and raw cache. Keep one process for the page;
//! replies can arrive out of order. Frames are (id, length) in network byte order.
use super::*;
use std::collections::HashMap;
use std::sync::{Arc, Mutex};
use tokio::sync::oneshot;
type Waiters = HashMap<u32, oneshot::Sender<Vec<u8>>>;

#[derive(Default)]
struct State {
    next: u32,
    waiters: Waiters,
    closed: bool,
}
pub(super) struct Bridge(Arc<Mutex<State>>);
impl Bridge {
    pub fn start() -> Self {
        let state = Arc::new(Mutex::new(State::default()));
        let target = state.clone();
        std::thread::spawn(move || {
            let mut reader = io::stdin().lock();
            let mut header = [0; 8];
            while reader.read_exact(&mut header).is_ok() {
                let id = u32::from_be_bytes(header[..4].try_into().unwrap());
                let len = u32::from_be_bytes(header[4..].try_into().unwrap()) as usize;
                if len > 4 << 20 {
                    break;
                }
                let mut body = vec![0; len];
                if reader.read_exact(&mut body).is_err() {
                    break;
                }
                let Ok(mut state) = target.lock() else { break };
                if let Some(tx) = state.waiters.remove(&id) {
                    let _ = tx.send(body);
                }
            }
            if let Ok(mut state) = target.lock() {
                state.closed = true;
                state.waiters.clear();
            }
        });
        Self(state)
    }
    pub async fn fetch(&self, url: &str, kind: &str) -> Result<String, ()> {
        let (tx, rx) = oneshot::channel();
        let id = {
            let mut state = self.0.lock().map_err(|_| ())?;
            if state.closed {
                return Err(());
            }
            state.next += 1;
            let id = state.next;
            state.waiters.insert(id, tx);
            id
        };
        send(json!({"fetch":id,"kind":kind,"url":url}))?;
        let body = rx.await.map_err(|_| ())?;
        if body.is_empty() {
            return Err(());
        }
        String::from_utf8(body).map_err(|_| ())
    }
}
