use crate::{
    bencode::{header, Value},
    swarm_cache, Hash,
};
use futures_util::{stream, Stream, StreamExt};
use std::{
    collections::{BTreeSet, HashMap, HashSet},
    io,
    net::{IpAddr, SocketAddr},
    time::Duration,
};
use tokio::{
    net::{lookup_host, UdpSocket},
    sync::mpsc,
    time::{timeout, Instant},
};

pub type Address = SocketAddr;
pub type Peers = mpsc::Sender<Address>;

pub fn public(addr: Address) -> bool {
    if addr.port() == 0 {
        return false;
    }
    match addr {
        Address::V4(a) => {
            let ip = a.ip();
            !ip.is_private()
                && !ip.is_loopback()
                && !ip.is_link_local()
                && !ip.is_documentation()
                && !matches!(
                    ip.octets(),
                    [0 | 224..=255, ..]
                        | [100, 64..=127, ..]
                        | [198, 18 | 19, ..]
                        | [192, 0, 0, _]
                        | [192, 88, 99, _]
                )
        }
        // Native global unicast only. In particular, never turn a compact peer
        // into a mapped IPv4, NAT64, Teredo, 6to4 or interface-scoped connection.
        Address::V6(a) => {
            let [first, second, ..] = a.ip().segments();
            a.scope_id() == 0
                && (0x2000..=0x3fff).contains(&first)
                && !matches!(
                    (first, second),
                    (0x2001, 0..=0x1ff | 0xdb8) | (0x2002, _) | (0x3fff, 0..=0xfff)
                )
        }
    }
}

fn compact(bytes: &[u8]) -> Option<Address> {
    let [ip @ .., hi, lo] = bytes else {
        return None;
    };
    let ip = match ip {
        &[a, b, c, d] => IpAddr::from([a, b, c, d]),
        _ => IpAddr::from(<[u8; 16]>::try_from(ip).ok()?),
    };
    let address = Address::new(ip, u16::from_be_bytes([*hi, *lo]));
    public(address).then_some(address)
}

pub fn offer(peers: &Peers, bytes: &[u8]) -> bool {
    offer_compact(peers, bytes, 6)
}

pub fn offer6(peers: &Peers, bytes: &[u8]) -> bool {
    offer_compact(peers, bytes, 18)
}

fn offer_compact(peers: &Peers, bytes: &[u8], width: usize) -> bool {
    if bytes.len() % width != 0 {
        return false;
    }
    let mut offered = false;
    for addr in bytes.chunks_exact(width).filter_map(compact).take(160) {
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
    ipv6: bool,
) -> Option<()> {
    let msg = header(&mut packet).ok()?;
    if !packet.is_empty() || msg.field(b"t")?.bytes()? != tx || msg.field(b"y")?.bytes()? != b"r" {
        return None;
    }
    let reply = msg.field(b"r")?;
    if let Some(Value::List(list)) = reply.field(b"values") {
        // BEP 32 permits mixed peer families. Each string is exactly one peer.
        for addr in list.iter().filter_map(Value::bytes).filter_map(compact) {
            if peers.try_send(addr).is_err() {
                break;
            }
        }
    }
    let (field, width): (&[u8], usize) = if ipv6 {
        (b"nodes6", 38)
    } else {
        (b"nodes", 26)
    };
    if let Some(nodes) = reply.field(field).and_then(Value::bytes) {
        for node in nodes.chunks_exact(width) {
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
) -> io::Result<Vec<Address>> {
    let ipv6 = socket.local_addr()?.is_ipv6();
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
        if let Ok(Ok((n, addr))) = packet {
            if let Some(&(tx, _)) = pending.get(&addr) {
                if response(&buf[..n], tx, hash, &mut queue, peers, ipv6).is_some() {
                    pending.remove(&addr);
                    if responsive.len() < 24 {
                        responsive.push(addr);
                        if matches!(responsive.len(), 4 | 12 | 24) {
                            swarm_cache::remember_nodes(ipv6, &responsive);
                        }
                    }
                    if warm && responsive.len() >= 12 {
                        return Ok(responsive);
                    }
                }
            }
        }
        pending.retain(|_, (_, deadline)| *deadline > Instant::now());
    }
    Ok(responsive)
}

const BOOTSTRAP: [&str; 3] = [
    "router.bittorrent.com",
    "router.utorrent.com",
    "dht.transmissionbt.com",
];
fn bootstrap(ipv6: bool) -> impl Stream<Item = Address> {
    let mut seen = HashSet::new();
    BOOTSTRAP
        .iter()
        .map(|&host| timeout(Duration::from_secs(2), lookup_host((host, 6881))))
        .collect::<stream::FuturesUnordered<_>>()
        .flat_map(|answer| stream::iter(answer.ok().and_then(Result::ok).into_iter().flatten()))
        .filter(move |&addr| {
            std::future::ready(addr.is_ipv6() == ipv6 && public(addr) && seen.insert(addr))
        })
        .take(2)
}

// Opening a tab warms routing only. No swarm ID is advertised until Play.
pub async fn warm() {
    let mut id = [0; 20];
    if getrandom::fill(&mut id).is_err() {
        return;
    }
    tokio::join!(warm_family(&id, false), warm_family(&id, true));
}

async fn bind(ipv6: bool) -> io::Result<UdpSocket> {
    UdpSocket::bind(if ipv6 { "[::]:0" } else { "0.0.0.0:0" }).await
}

async fn warm_family(id: &Hash, ipv6: bool) {
    if !swarm_cache::nodes(ipv6).is_empty() {
        return;
    }
    if let Ok(socket) = bind(ipv6).await {
        // Slow DNS must not consume the two seconds reserved for DHT replies.
        let mut roots = bootstrap(ipv6);
        let Some(first) = roots.next().await else {
            return;
        };
        let nodes = stream::iter([first]).chain(roots);
        let (tx, _rx) = mpsc::channel(1);
        let _ = timeout(
            Duration::from_secs(2),
            lookup(&socket, id, id, nodes, &tx, true),
        )
        .await;
    }
}

pub async fn discover(id: Hash, hash: Hash, peers: Peers) {
    // Separate traversal queues and sockets: an IPv6 bind failure or a slow
    // IPv6 route cannot consume the IPv4 lookup budget (and vice versa).
    tokio::join!(
        discover_family(&id, &hash, &peers, false),
        discover_family(&id, &hash, &peers, true)
    );
}

async fn discover_family(id: &Hash, hash: &Hash, peers: &Peers, ipv6: bool) {
    let Ok(socket) = bind(ipv6).await else {
        return;
    };
    let mut roots = swarm_cache::nodes(ipv6);
    loop {
        // Reuse the last responders. Rotate through stale cache entries in
        // small batches, leaving room for DNS roots when the network changes.
        let batch = roots.len().min(4);
        let nodes = stream::iter(roots.drain(..batch)).chain(bootstrap(ipv6));
        if let Ok(fresh) = lookup(&socket, id, hash, nodes, peers, false).await {
            if !fresh.is_empty() {
                roots = fresh;
            }
        }
        tokio::time::sleep(Duration::from_secs(3)).await;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const IPV6: &[u8; 18] = b"\x26\x06\x47\x00\0\0\0\0\0\0\0\0\0\0\0\x01\x1a\xe1";

    #[test]
    fn compact_ipv6_rejects_truncation_private_and_mapped_addresses() {
        let (tx, mut rx) = mpsc::channel(2);
        let mut invalid = [0u8; 18];
        invalid[10..].copy_from_slice(b"\xff\xff\x7f\0\0\x01\x1a\xe1");
        assert!(!offer6(&tx, &invalid));
        assert!(!offer6(&tx, &IPV6[..17]));
        let both = [invalid.as_slice(), IPV6].concat();
        assert!(offer6(&tx, &both));
        assert_eq!(
            rx.try_recv().unwrap(),
            "[2606:4700::1]:6881".parse().unwrap()
        );
        assert!(rx.try_recv().is_err());
    }

    #[test]
    fn mixed_values_do_not_mix_dht_routing_tables() {
        let packet = [
            b"d1:rd5:nodes26:".as_slice(),
            &[1; 20],
            b"\x08\x08\x08\x08\x1a\xe1",
            b"6:nodes638:",
            &[2; 20],
            IPV6,
            b"6:valuesl6:\x08\x08\x08\x08\x1a\xe118:",
            IPV6,
            b"ee1:t4:abcd1:y1:re",
        ]
        .concat();
        for ipv6 in [false, true] {
            let (tx, mut rx) = mpsc::channel(4);
            let mut queue = Candidates::new();
            response(&packet, *b"abcd", &[1; 20], &mut queue, &tx, ipv6).unwrap();
            let v4 = rx.try_recv().unwrap();
            let v6 = rx.try_recv().unwrap();
            assert_eq!(v4, "8.8.8.8:6881".parse().unwrap());
            assert_eq!(v6, "[2606:4700::1]:6881".parse().unwrap());
            assert!(rx.try_recv().is_err());
            assert_eq!(queue.len(), 1);
            assert_eq!(queue.pop_first().unwrap().1, if ipv6 { v6 } else { v4 });
        }
    }

    #[tokio::test]
    async fn udp_lookup_returns_ipv6_peer_and_remembers_responder() {
        let client = match UdpSocket::bind("[::1]:0").await {
            Ok(socket) => socket,
            Err(e)
                if matches!(
                    e.kind(),
                    io::ErrorKind::AddrNotAvailable | io::ErrorKind::Unsupported
                ) =>
            {
                return
            }
            Err(e) => panic!("{e}"),
        };
        let node = UdpSocket::bind("[::1]:0").await.unwrap();
        let addr = node.local_addr().unwrap();
        let (tx, mut rx) = mpsc::channel(1);
        let reply = async {
            let mut buf = [0; 256];
            let (n, from) = node.recv_from(&mut buf).await.unwrap();
            let query = header(&mut &buf[..n]).unwrap();
            let tag = query.field(b"t").unwrap().bytes().unwrap();
            let packet = [
                b"d1:rd6:valuesl18:".as_slice(),
                IPV6,
                b"ee1:t4:",
                tag,
                b"1:y1:re",
            ]
            .concat();
            node.send_to(&packet, from).await.unwrap();
        };
        let found = timeout(Duration::from_secs(2), async {
            let (result, ()) = tokio::join!(
                lookup(
                    &client,
                    &[1; 20],
                    &[2; 20],
                    stream::iter([addr]),
                    &tx,
                    false
                ),
                reply
            );
            result.unwrap()
        })
        .await
        .unwrap();
        assert_eq!(found, vec![addr]);
        assert_eq!(
            rx.try_recv().unwrap(),
            "[2606:4700::1]:6881".parse().unwrap()
        );
    }

    #[tokio::test]
    async fn first_root_is_queried_while_other_dns_answers_are_pending() {
        let client = UdpSocket::bind("127.0.0.1:0").await.unwrap();
        let node = UdpSocket::bind("127.0.0.1:0").await.unwrap();
        let addr = node.local_addr().unwrap();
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
            "192.88.99.1:80",
            "8.8.8.8:0",
            "[::1]:80",
            "[::]:80",
            "[::ffff:8.8.8.8]:80",
            "[64:ff9b::7f00:1]:80",
            "[64:ff9b:1::1]:80",
            "[fc00::1]:80",
            "[fe80::1]:80",
            "[ff02::1]:80",
            "[2001::1]:80",
            "[2001:2::1]:80",
            "[2001:db8::1]:80",
            "[2002:7f00:1::1]:80",
            "[3fff:fff::1]:80",
            "[2606:4700::1%1]:80",
            "[2606:4700::1]:0",
        ] {
            assert!(!public(addr.parse().unwrap()), "{addr}");
        }
        let packet =
            b"d1:rd6:valuesl6:\x7f\0\0\x01\x1a\xe16:\x08\x08\x08\x08\x1a\xe1ee1:t4:abcd1:y1:re";
        let (tx, mut rx) = mpsc::channel(10);
        let mut queue = Candidates::new();
        assert!(response(packet, *b"fake", &[1; 20], &mut queue, &tx, false).is_none());
        response(packet, *b"abcd", &[1; 20], &mut queue, &tx, false).unwrap();
        assert_eq!(rx.try_recv().unwrap(), "8.8.8.8:6881".parse().unwrap());
        assert!(rx.try_recv().is_err());
    }
}
