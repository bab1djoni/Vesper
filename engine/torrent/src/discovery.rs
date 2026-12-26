use crate::{
    bencode::{header, Value},
    swarm_cache, Hash,
};
use futures_util::{stream, Stream, StreamExt};
use std::{
    collections::{BTreeSet, HashMap, HashSet},
    io,
    net::{Ipv4Addr, SocketAddr, SocketAddrV4},
    time::Duration,
};
use tokio::{
    net::{lookup_host, UdpSocket},
    sync::mpsc,
    time::{timeout, Instant},
};

pub type Address = SocketAddrV4;
pub type Peers = mpsc::Sender<Address>;

pub fn public(addr: Address) -> bool {
    let ip = addr.ip();
    let [a, b, _, _] = ip.octets();
    addr.port() != 0
        && !ip.is_private()
        && !ip.is_loopback()
        && !ip.is_link_local()
        && !ip.is_documentation()
        && (1..224).contains(&a)
        && !(a == 100 && (64..=127).contains(&b))
        && !(a == 198 && (18..=19).contains(&b))
        && !(a == 192 && b == 0 && ip.octets()[2] == 0)
}

fn compact(bytes: &[u8]) -> Option<Address> {
    let &[a, b, c, d, hi, lo] = bytes else {
        return None;
    };
    let address = Address::new(Ipv4Addr::new(a, b, c, d), u16::from_be_bytes([hi, lo]));
    public(address).then_some(address)
}

pub fn offer(peers: &Peers, bytes: &[u8]) -> bool {
    let mut offered = false;
    for addr in bytes
        .as_chunks::<6>()
        .0
        .iter()
        .filter_map(|b| compact(b))
        .take(160)
    {
        if peers.try_send(addr).is_err() {
            break;
        }
        offered = true;
    }
    offered
}

fn query(id: &Hash, hash: &Hash, tx: [u8; 4]) -> Vec<u8> {
    [
        b"d1:ad2:id20:".as_slice(),
        id,
        b"9:info_hash20:",
        hash,
        b"e1:q9:get_peers2:roi1e1:t4:",
        &tx,
        b"1:y1:qe",
    ]
    .concat()
}

type Candidates = BTreeSet<(Hash, Address)>;

fn response(
    mut packet: &[u8],
    tx: [u8; 4],
    hash: &Hash,
    queue: &mut Candidates,
    peers: &Peers,
) -> Option<()> {
    let msg = header(&mut packet).ok()?;
    if !packet.is_empty() || msg.field(b"t")?.bytes()? != tx || msg.field(b"y")?.bytes()? != b"r" {
        return None;
    }
    let reply = msg.field(b"r")?;
    if let Some(Value::List(list)) = reply.field(b"values") {
        for raw in list
            .iter()
            .filter_map(Value::bytes)
            .filter(|v| v.len() == 6)
        {
            offer(peers, raw);
        }
    }
    if let Some(nodes) = reply.field(b"nodes").and_then(Value::bytes) {
        for node in nodes.as_chunks::<26>().0 {
            if let Some(addr) = compact(&node[20..]) {
                let distance = std::array::from_fn(|i| node[i] ^ hash[i]);
                queue.insert((distance, addr));
                if queue.len() > 128 {
                    queue.pop_last();
                }
            }
        }
    }
    Some(())
}

async fn lookup(
    socket: &UdpSocket,
    id: &Hash,
    hash: &Hash,
    roots: impl Stream<Item = Address> + Unpin,
    peers: &Peers,
    warm: bool,
) -> io::Result<()> {
    let mut queue = Candidates::new();
    let mut roots = roots.fuse();
    let mut responsive = Vec::new();
    let mut visited = HashSet::new();
    let mut pending = HashMap::new();
    let mut buf = [0; 4096];
    while visited.len() < 160 || !pending.is_empty() {
        while pending.len() < 10 && visited.len() < 160 {
            let Some((_, addr)) = queue.pop_first() else {
                break;
            };
            if !visited.insert(addr) {
                continue;
            }
            let mut tx = [0; 4];
            getrandom::fill(&mut tx).map_err(|_| io::ErrorKind::Other)?;
            let request = if warm {
                [
                    b"d1:ad2:id20:".as_slice(),
                    id,
                    b"6:target20:",
                    hash,
                    b"e1:q9:find_node2:roi1e1:t4:",
                    &tx,
                    b"1:y1:qe",
                ]
                .concat()
            } else {
                query(id, hash, tx)
            };
            if socket.send_to(&request, addr).await.is_ok() {
                pending.insert(addr, (tx, Instant::now() + Duration::from_millis(1500)));
            }
        }
        // Start with cached nodes or the first DNS answer. Slower lookups
        // can still contribute roots while we process replies.
        let packet = tokio::select! {
            Some(addr) = roots.next(), if visited.len() < 160 => {
                queue.insert(([0; 20], addr));
                if queue.len() > 128 {
                    queue.pop_last();
                }
                continue;
            }
            reply = timeout(Duration::from_millis(200), socket.recv_from(&mut buf)),
                if !pending.is_empty() => reply,
            else => break,
        };
        if let Ok(Ok((n, SocketAddr::V4(addr)))) = packet {
            if let Some(&(tx, _)) = pending.get(&addr) {
                if response(&buf[..n], tx, hash, &mut queue, peers).is_some() {
                    pending.remove(&addr);
                    if responsive.len() < 24 {
                        responsive.push(addr);
                        if matches!(responsive.len(), 4 | 12 | 24) {
                            swarm_cache::remember(None, &responsive);
                        }
                    }
                    if warm && responsive.len() >= 12 {
                        return Ok(());
                    }
                }
            }
        }
        pending.retain(|_, (_, deadline)| *deadline > Instant::now());
    }
    Ok(())
}

const BOOTSTRAP: [&str; 3] = [
    "router.bittorrent.com",
    "router.utorrent.com",
    "dht.transmissionbt.com",
];
fn bootstrap() -> impl Stream<Item = Address> {
    let mut seen = HashSet::new();
    BOOTSTRAP
        .iter()
        .map(|&host| timeout(Duration::from_secs(2), lookup_host((host, 6881))))
        .collect::<stream::FuturesUnordered<_>>()
        .flat_map(|answer| stream::iter(answer.ok().and_then(Result::ok).into_iter().flatten()))
        .filter_map(move |addr| {
            std::future::ready(match addr {
                SocketAddr::V4(a) if public(a) && seen.insert(a) => Some(a),
                _ => None,
            })
        })
        .take(2)
}

// Opening a tab warms routing only. No swarm ID is advertised until Play.
pub async fn warm() {
    if !swarm_cache::addresses(None).is_empty() {
        return;
    }
    let mut id = [0; 20];
    if getrandom::fill(&mut id).is_err() {
        return;
    }
    if let Ok(socket) = UdpSocket::bind("0.0.0.0:0").await {
        // Slow DNS must not consume the two seconds reserved for DHT replies.
        let mut roots = bootstrap();
        let Some(first) = roots.next().await else {
            return;
        };
        let nodes = stream::iter([first]).chain(roots);
        let (tx, _rx) = mpsc::channel(1);
        let _ = timeout(
            Duration::from_secs(2),
            lookup(&socket, &id, &id, nodes, &tx, true),
        )
        .await;
    }
}

pub async fn discover(id: Hash, hash: Hash, peers: Peers) {
    let Ok(socket) = UdpSocket::bind("0.0.0.0:0").await else {
        return;
    };
    let mut roots = swarm_cache::addresses(None);
    // Keep room for bootstrap and closer nodes even when the network changed.
    roots.truncate(4);
    loop {
        let nodes = stream::iter(roots.drain(..)).chain(bootstrap());
        let _ = lookup(&socket, &id, &hash, nodes, &peers, false).await;
        tokio::time::sleep(Duration::from_secs(3)).await;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[tokio::test]
    async fn first_root_is_queried_while_other_dns_answers_are_pending() {
        let client = UdpSocket::bind("127.0.0.1:0").await.unwrap();
        let node = UdpSocket::bind("127.0.0.1:0").await.unwrap();
        let SocketAddr::V4(addr) = node.local_addr().unwrap() else {
            unreachable!()
        };
        let roots = stream::iter([addr]).chain(stream::pending());
        let (tx, _rx) = mpsc::channel(1);
        let mut buf = [0; 256];
        tokio::select! {
            _ = lookup(&client, &[1; 20], &[2; 20], roots, &tx, false) => panic!("lookup stopped early"),
            result = timeout(Duration::from_secs(2), node.recv_from(&mut buf)) => {
                let (len, _) = result.unwrap().unwrap();
                let query = header(&mut &buf[..len]).unwrap();
                assert_eq!(query.field(b"q").unwrap().bytes(), Some(&b"get_peers"[..]));
            }
        }
    }

    #[test]
    fn tracker_needs_at_least_one_usable_address() {
        let (tx, mut rx) = mpsc::channel(1);
        assert!(!offer(&tx, b"\x7f\0\0\x01\x1a\xe1"));
        assert!(offer(&tx, b"\x08\x08\x08\x08\x1a\xe1"));
        assert_eq!(rx.try_recv().unwrap(), "8.8.8.8:6881".parse().unwrap());
    }

    #[test]
    fn only_matching_public_peers() {
        for addr in [
            "127.0.0.1:42",
            "169.254.169.254:1",
            "10.0.0.1:9",
            "192.168.1.1:1",
            "224.0.0.1:2",
            "100.64.0.21:1",
            "198.18.0.1:1",
            "8.8.8.8:0",
        ] {
            assert!(!public(addr.parse().unwrap()));
        }
        let packet =
            b"d1:rd6:valuesl6:\x7f\0\0\x01\x1a\xe16:\x08\x08\x08\x08\x1a\xe1ee1:t4:abcd1:y1:re";
        let (tx, mut rx) = mpsc::channel(10);
        let mut queue = Candidates::new();
        assert!(response(packet, *b"fake", &[1; 20], &mut queue, &tx).is_none());
        response(packet, *b"abcd", &[1; 20], &mut queue, &tx).unwrap();
        assert_eq!(rx.try_recv().unwrap(), "8.8.8.8:6881".parse().unwrap());
        assert!(rx.try_recv().is_err());
    }
}
