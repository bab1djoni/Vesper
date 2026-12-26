//! BEP 15. Never dial tracker addresses supplied by a catalog or torrent.
//! Only outbound connections. No client listener, optional extensions or URL data.
use crate::{
    discovery::{offer, public, Peers},
    Hash,
};
use std::{future::Future, io, net::SocketAddr, time::Duration};
use tokio::{
    net::{lookup_host, UdpSocket},
    time::timeout,
};

const TRACKERS: [(&str, u16); 2] = [("tracker.opentrackr.org", 1337), ("open.stealth.si", 80)];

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
        .find_map(|ip| match ip {
            SocketAddr::V4(a) if public(a) => Some(a),
            _ => None,
        })
        .ok_or(io::ErrorKind::NotFound)?;
    let socket = UdpSocket::bind("0.0.0.0:0").await?;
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
    msg[92..96].copy_from_slice(&50u32.to_be_bytes());
    msg[96..].copy_from_slice(&socket.local_addr()?.port().to_be_bytes());
    let n = exchange(&socket, &mut msg, &mut reply).await?;
    if n >= 20 && (n - 20) % 6 == 0 {
        offer(peers, &reply[20..n]);
    }
    Ok(())
}
fn compact(mut body: &[u8]) -> Option<&[u8]> {
    let response = crate::bencode::header(&mut body).ok()?;
    if !body.is_empty() || response.field(b"failure reason").is_some() {
        return None;
    }
    response
        .field(b"peers")?
        .bytes()
        .filter(|v| !v.is_empty() && v.len() % 6 == 0)
}

async fn announce_with_backup(
    primary: impl Future<Output = Option<()>>,
    backup: impl Future<Output = Option<()>>,
) -> Option<()> {
    // A fast success needs just one announce. Once both are running, keep
    // both lists: a public address does not guarantee a working connection.
    tokio::pin!(primary);
    match timeout(Duration::from_millis(350), &mut primary).await {
        Ok(Some(())) => Some(()),
        Ok(None) => backup.await,
        Err(_) => {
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
        let (result, ()) = tokio::join!(announce_with_backup(primary, backup), consume);
        result.unwrap();
    })
    .await
    .unwrap();
}

#[tokio::test]
async fn failed_backup_does_not_cancel_a_slow_primary() {
    let (send, arrival) = tokio::sync::oneshot::channel();
    let response = announce_with_backup(async { arrival.await.ok() }, async {
        send.send(()).unwrap();
        None
    });
    timeout(Duration::from_secs(2), response)
        .await
        .unwrap()
        .unwrap();
}

#[tokio::test]
async fn fast_primary_skips_backup_but_errors_fall_through() {
    announce_with_backup(async { Some(()) }, async { panic!("unexpected backup") })
        .await
        .unwrap();
    announce_with_backup(async { None }, async { Some(()) })
        .await
        .unwrap();
    assert!(announce_with_backup(async { None }, async { None })
        .await
        .is_none());
}

// Some networks pass TCP but drop all UDP, including DHT. Only use a fixed
// HTTPS endpoint, without redirects or any catalog-supplied query parameters.
pub async fn https(id: Hash, hash: Hash, peers: &Peers) -> Option<()> {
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
    let suffix=format!("/announce?info_hash={}&peer_id={}&port=6881&uploaded=0&downloaded=0&left=1&compact=1&numwant=50&event=started",
        percent_encode(&hash,NON_ALPHANUMERIC),percent_encode(&id,NON_ALPHANUMERIC));
    let announce =
        |host: &str| https_announce(client.get(format!("https://{host}{suffix}")), peers);
    announce_with_backup(announce("tracker.aburaya.live"), announce("track3r.site")).await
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
    offer(peers, compact(&bytes)?).then_some(())
}

#[test]
fn https_requires_a_complete_compact_list() {
    assert_eq!(compact(b"d5:peers6:123456e"), Some(&b"123456"[..]));
    assert!(compact(b"d5:peers3:123e").is_none());
    assert!(compact(b"d5:peers6:123456ex").is_none());
    assert!(compact(b"d14:failure reason3:bad5:peers6:123456e").is_none());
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
