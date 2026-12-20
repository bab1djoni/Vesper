//! Frames are (id, length) in network byte order. Zero starts a command.
//! HTTP replies may arrive out of order or after their page timed out.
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
#[derive(Clone)]
pub(super) struct Bridge(Arc<Mutex<State>>);
impl Bridge {
    pub fn start(commands: tokio::sync::mpsc::Sender<Vec<u8>>) -> Self {
        let state = Arc::new(Mutex::new(State::default()));
        let target = state.clone();
        std::thread::spawn(move || {
            let mut reader = io::stdin().lock();
            let mut header = [0; 8];
            while reader.read_exact(&mut header).is_ok() {
                let id = u32::from_be_bytes(header[..4].try_into().unwrap());
                let len = u32::from_be_bytes(header[4..].try_into().unwrap()) as usize;
                if len
                    > if id == 0 {
                        super::super::LIMIT
                    } else {
                        4 << 20
                    }
                {
                    break;
                }
                let mut body = vec![0; len];
                if reader.read_exact(&mut body).is_err() {
                    break;
                }
                if id == 0 {
                    if commands.blocking_send(body).is_err() {
                        break;
                    }
                    continue;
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
    // A timed-out subrequest can finish late. Never reuse its id for another page.
    pub fn finish(&self) {
        if let Ok(mut state) = self.0.lock() {
            state.waiters.clear()
        }
    }
    pub async fn fetch(&self, url: &str, kind: &str) -> Result<Vec<u8>, ()> {
        let (tx, rx) = oneshot::channel();
        let id = {
            let mut state = self.0.lock().map_err(|_| ())?;
            if state.closed {
                return Err(());
            }
            state.next = state.next.checked_add(1).ok_or(())?;
            let id = state.next;
            state.waiters.insert(id, tx);
            id
        };
        send(json!({"fetch":id,"kind":kind,"url":url}))?;
        let body = rx.await.map_err(|_| ())?;
        if body.is_empty() {
            return Err(());
        }
        Ok(body)
    }
}
