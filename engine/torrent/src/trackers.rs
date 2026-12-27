//! BEP 7 and 15. Never dial tracker addresses supplied by a catalog or torrent.
//! Only outbound connections. No client listener, optional extensions or URL data.
use crate::{
    discovery::{offer, offer6, public, Peers},
    Hash, Shared,
};
use std::{future::Future, io, sync::atomic::Ordering::Relaxed, time::Duration};
use tokio::{
    net::{lookup_host, UdpSocket},
    time::timeout,
};

const TRACKERS: [(&str, u16); 2] = [("tracker.opentrackr.org", 1337), ("open.stealth.si", 80)];
const NUM_WANT: u32 = 50;
const PEER_GRACE: Duration = Duration::from_millis(1500);

fn payload<'a>(data: &'a [u8], action: u32, tx: &[u8]) -> Option<&'a [u8]> {
    (data.get(..4)? == action.to_be_bytes() && data.get(4..8)? == tx).then_some(&data[8..])
}
async fn exchange(socket: &UdpSocket, request: &mut [u8], reply: &mut [u8]) -> io::Result<usize> {
    getrandom::fill(&mut request[12..16]).map_err(|_| io::ErrorKind::Other)?;
    socket.send(request).await?;
    let n = socket.recv(reply).await?;
    payload(
        &reply[..n],
        u32::from_be_bytes(request[8..12].try_into().unwrap()),
        &request[12..16],
    )
    .ok_or(io::ErrorKind::InvalidData)?;
    Ok(n)
}

async fn announce(host: (&str, u16), id: Hash, hash: Hash, peers: &Peers) -> io::Result<()> {
    let addr = lookup_host(host)
        .await?
        .filter(|&addr| public(addr))
        .min_by_key(|addr| addr.is_ipv6())
        .ok_or(io::ErrorKind::NotFound)?;
    let socket = UdpSocket::bind(if addr.is_ipv6() {
        "[::]:0"
    } else {
        "0.0.0.0:0"
    })
    .await?;
    socket.connect(addr).await?;
    let mut reply = [0; 4096];
    let mut connect = [0; 16];
    connect[..8].copy_from_slice(&0x41727101980u64.to_be_bytes());
    if exchange(&socket, &mut connect, &mut reply).await? != 16 {
        return Err(io::ErrorKind::InvalidData.into());
    }
    let mut msg = [0; 98];
    msg[..8].copy_from_slice(&reply[8..16]);
    msg[8..12].copy_from_slice(&1u32.to_be_bytes());
    msg[16..36].copy_from_slice(&hash);
    msg[36..56].copy_from_slice(&id);
    msg[64..72].copy_from_slice(&1u64.to_be_bytes()); // unknown remaining size, never a seed
    msg[80..84].copy_from_slice(&2u32.to_be_bytes());
    msg[88..92].copy_from_slice(&id[..4]);
    msg[92..96].copy_from_slice(&NUM_WANT.to_be_bytes());
    msg[96..].copy_from_slice(&socket.local_addr()?.port().to_be_bytes());
    let n = exchange(&socket, &mut msg, &mut reply).await?;
    if n >= 20 {
        // BEP 15 selects the address format by the family of the UDP packet.
        if addr.is_ipv6() {
            offer6(peers, compact(&reply[20..n], 18));
        } else {
            offer(peers, compact(&reply[20..n], 6));
        }
    }
    Ok(())
}

fn compact(bytes: &[u8], stride: usize) -> &[u8] {
    if bytes.len() % stride != 0 {
        return &[];
    }
    // Leave room for the other address family and the backup tracker.
    &bytes[..bytes.len().min(NUM_WANT as usize * stride)]
}

fn https_peers(peers: &Peers, mut body: &[u8]) -> Option<()> {
    let response = crate::bencode::header(&mut body).ok()?;
    if !body.is_empty() || response.field(b"failure reason").is_some() {
        return None;
    }
    let list = |key: &[u8]| {
        response
            .field(key)
            .and_then(|v| v.bytes())
            .unwrap_or_default()
    };
    // Try both families in the first batch even on a full 50+50 response.
    let mut v4 = compact(list(b"peers"), 6).chunks_exact(6);
    let mut v6 = compact(list(b"peers6"), 18).chunks_exact(18);
    let mut offered = false;
    while v4.len() > 0 || v6.len() > 0 {
        if let Some(raw) = v4.next() {
            offered |= offer(peers, raw);
        }
        if let Some(raw) = v6.next() {
            offered |= offer6(peers, raw);
        }
    }
    offered.then_some(())
}

// File selection pauses the decision, not the already running announce. The
// user can still need the backup if the original peers disappear meanwhile.
pub(super) async fn stalled(state: &Shared) -> bool {
    if state.received.load(Relaxed) != 0 {
        return false;
    }
    if state.metadata.get().is_some() && state.window.lock().unwrap().is_none() {
        let mut changed = state.changed.subscribe();
        let selected = async {
            // Recheck after subscribing so we cannot miss the window opening.
            while state.window.lock().unwrap().is_none() {
                if changed.changed().await.is_err() {
                    return false;
                }
            }
            true
        };
        // Match protocol::choose. A cancelled selection never needs a tracker.
        if !timeout(Duration::from_secs(180), selected)
            .await
            .unwrap_or(false)
        {
            return false;
        }
        tokio::time::sleep(PEER_GRACE).await;
    }
    state.received.load(Relaxed) == 0
}

async fn announce_with_backup(
    primary: impl Future<Output = Option<()>>,
    backup: impl Future<Output = Option<()>>,
    state: &Shared,
) -> Option<()> {
    let backup = async {
        if stalled(state).await {
            backup.await
        } else {
            None
        }
    };
    tokio::pin!(primary);
    match timeout(Duration::from_millis(350), &mut primary).await {
        Ok(Some(())) => {
            // Give the advertised peers time to deliver before announcing again.
            tokio::time::sleep(PEER_GRACE).await;
            backup.await;
            Some(())
        }
        Ok(None) => backup.await,
        Err(_) => {
            // Even a late primary response can still add useful addresses.
            let (first, second) = tokio::join!(primary, backup);
            first.or(second)
        }
    }
}

#[tokio::test]
async fn backup_adds_peers_before_the_slow_primary_finishes_and_both_lists_survive() {
    let (peers, mut rx) = tokio::sync::mpsc::channel(2);
    let (resume, ready) = tokio::sync::oneshot::channel();
    let primary = async {
        ready.await.ok()?;
        offer(&peers, b"\x08\x08\x08\x08\x1a\xe1").then_some(())
    };
    let backup = async { offer(&peers, b"\x09\x09\x09\x09\x1a\xe1").then_some(()) };
    let consume = async {
        assert_eq!(rx.recv().await.unwrap(), "9.9.9.9:6881".parse().unwrap());
        resume.send(()).unwrap();
        assert_eq!(rx.recv().await.unwrap(), "8.8.8.8:6881".parse().unwrap());
    };
    timeout(Duration::from_secs(2), async {
        let state = crate::peer::peer_state(0);
        let (result, ()) = tokio::join!(announce_with_backup(primary, backup, &state), consume);
        result.unwrap();
    })
    .await
    .unwrap();
}

#[tokio::test]
async fn failed_backup_does_not_cancel_a_slow_primary() {
    let (send, arrival) = tokio::sync::oneshot::channel();
    let state = crate::peer::peer_state(0);
    let response = announce_with_backup(
        async { arrival.await.ok() },
        async {
            send.send(()).unwrap();
            None
        },
        &state,
    );
    timeout(Duration::from_secs(2), response)
        .await
        .unwrap()
        .unwrap();
}

#[tokio::test]
async fn empty_primary_falls_through() {
    let state = crate::peer::peer_state(0);
    announce_with_backup(async { None }, async { Some(()) }, &state)
        .await
        .unwrap();
    assert!(announce_with_backup(async { None }, async { None }, &state)
        .await
        .is_none());
}

#[tokio::test]
async fn addresses_do_not_guarantee_transfer() {
    let state = crate::peer::peer_state(1);
    let mut backup_started = false;
    announce_with_backup(
        async { Some(()) },
        async {
            backup_started = true;
            None
        },
        &state,
    )
    .await
    .unwrap();
    assert!(backup_started);
}

#[tokio::test]
async fn video_after_selection_stops_backup() {
    use futures_util::FutureExt;
    let state = crate::peer::peer_state(1);
    state.metadata.set(vec![1]).unwrap();
    let response = announce_with_backup(
        async { None },
        async { panic!("unexpected backup") },
        &state,
    );
    tokio::pin!(response);
    assert!(response.as_mut().now_or_never().is_none());
    state.wake(); // A peer disconnect is not a file selection.
    assert!(response.as_mut().now_or_never().is_none());
    *state.window.lock().unwrap() = Some(crate::Window::new(16384, 16384, &[0; 20]).unwrap());
    state.wake();
    assert!(response.as_mut().now_or_never().is_none());
    state.received.store(1, Relaxed);
    assert!(timeout(Duration::from_secs(3), response)
        .await
        .unwrap()
        .is_none());
}

#[tokio::test]
async fn slow_primary_is_polled_while_backup_waits_for_selection() {
    use futures_util::FutureExt;
    let state = crate::peer::peer_state(0);
    let (resume, ready) = tokio::sync::oneshot::channel();
    let answered = std::cell::Cell::new(false);
    let backup_started = std::cell::Cell::new(false);
    let response = announce_with_backup(
        async {
            ready.await.unwrap();
            answered.set(true);
            Some(())
        },
        async {
            backup_started.set(true);
            Some(())
        },
        &state,
    );
    tokio::pin!(response);
    assert!(response.as_mut().now_or_never().is_none());
    state.metadata.set(vec![1]).unwrap();
    assert!(timeout(Duration::from_millis(500), &mut response)
        .await
        .is_err());
    resume.send(()).unwrap();
    assert!(response.as_mut().now_or_never().is_none());
    assert!(answered.get());
    assert!(!backup_started.get());
    let selected = tokio::time::Instant::now();
    *state.window.lock().unwrap() = Some(crate::Window::new(16384, 16384, &[0; 20]).unwrap());
    state.wake();
    timeout(Duration::from_secs(3), response)
        .await
        .unwrap()
        .unwrap();
    assert!(backup_started.get());
    assert!(selected.elapsed() >= PEER_GRACE);
}

// Some networks pass TCP but drop all UDP, including DHT. Only use a fixed
// HTTPS endpoint, without redirects or any catalog-supplied query parameters.
pub async fn https(id: Hash, hash: Hash, peers: &Peers, state: &Shared) -> Option<()> {
    use percent_encoding::{percent_encode, NON_ALPHANUMERIC};
    let client = reqwest::Client::builder()
        .no_proxy()
        .no_gzip()
        .https_only(true)
        .dns_resolver(std::sync::Arc::new(crate::transfer::PublicDns))
        .redirect(reqwest::redirect::Policy::none())
        .timeout(Duration::from_secs(8))
        .build()
        .ok()?;
    let suffix=format!("/announce?info_hash={}&peer_id={}&port=6881&uploaded=0&downloaded=0&left=1&compact=1&numwant={NUM_WANT}&event=started",
        percent_encode(&hash,NON_ALPHANUMERIC),percent_encode(&id,NON_ALPHANUMERIC));
    let announce =
        |host: &str| https_announce(client.get(format!("https://{host}{suffix}")), peers);
    announce_with_backup(
        announce("tracker.aburaya.live"),
        announce("track3r.site"),
        state,
    )
    .await
}

async fn https_announce(request: reqwest::RequestBuilder, peers: &Peers) -> Option<()> {
    let mut response = request.send().await.ok()?;
    if !response.status().is_success() {
        return None;
    }
    let mut bytes = Vec::new();
    while let Some(chunk) = response.chunk().await.ok()? {
        if bytes.len() + chunk.len() > 16384 {
            return None;
        }
        bytes.extend_from_slice(&chunk);
    }
    https_peers(peers, &bytes)
}

#[test]
fn https_requires_a_complete_compact_list() {
    let (peers, mut rx) = tokio::sync::mpsc::channel(2);
    assert!(https_peers(&peers, b"d5:peers3:123e").is_none());
    assert!(https_peers(&peers, b"d6:peers66:123456e").is_none());
    assert!(https_peers(&peers, b"d5:peers6:123456ex").is_none());
    assert!(https_peers(&peers, b"d14:failure reason3:bad5:peers6:123456e").is_none());
    assert!(rx.try_recv().is_err());
}

#[test]
fn accepts_both_address_families_or_ipv6_alone() {
    let (peers, mut rx) = tokio::sync::mpsc::channel(3);
    let addr = "[2606:4700:4700::1111]:6881"
        .parse::<std::net::SocketAddrV6>()
        .unwrap();
    for ipv4 in [true, false] {
        let mut body = vec![b'd'];
        if ipv4 {
            body.extend_from_slice(b"5:peers12:\x08\x08\x08\x08\x1a\xe1\x09\x09\x09\x09\x1a\xe1");
        }
        body.extend_from_slice(b"6:peers618:");
        body.extend_from_slice(&addr.ip().octets());
        body.extend_from_slice(&addr.port().to_be_bytes());
        body.push(b'e');
        https_peers(&peers, &body).unwrap();
        if ipv4 {
            assert_eq!(rx.try_recv().unwrap(), "8.8.8.8:6881".parse().unwrap());
        }
        assert_eq!(rx.try_recv().unwrap(), std::net::SocketAddr::V6(addr));
        if ipv4 {
            assert_eq!(rx.try_recv().unwrap(), "9.9.9.9:6881".parse().unwrap());
        }
    }
}

pub async fn discover(id: Hash, hash: Hash, peers: Peers) {
    futures_util::future::join_all(
        TRACKERS.map(|host| timeout(Duration::from_secs(4), announce(host, id, hash, &peers))),
    )
    .await;
}

#[test]
fn rejects_unrelated_or_truncated_replies() {
    let packet = [0, 0, 0, 1, 1, 2, 3, 4, 42];
    assert_eq!(payload(&packet, 1, &[1, 2, 3, 4]), Some(&[42][..]));
    assert!(payload(&packet, 0, &[1, 2, 3, 4]).is_none());
    assert!(payload(&packet, 1, &[4, 3, 2, 1]).is_none());
    assert!(payload(&packet[..6], 1, &[1, 2, 3, 4]).is_none());
}
