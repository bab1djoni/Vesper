use super::*;
use tokio::net::{TcpListener, TcpStream};

const INFO: &[u8] =
    b"d6:lengthi16384e4:name5:a.mp412:piece lengthi16384e6:pieces20:01234567890123456789e";

async fn serve_peer(listener: TcpListener, id: u8, has_metadata: bool) {
    let (mut socket, _) = listener.accept().await.unwrap();
    let mut hello = [0; 68];
    socket.read_exact(&mut hello).await.unwrap();
    hello[48..].fill(id);
    if !has_metadata {
        hello[25] = 0;
    }
    socket.write_all(&hello).await.unwrap();
    // An unchoked peer can offer video even if it cannot supply metadata.
    socket.write_all(&[0, 0, 0, 1, 1]).await.unwrap();
    if has_metadata {
        serve_metadata(&mut socket).await;
    }
    let mut buf = [0; 128];
    while let Ok(1..) = socket.read(&mut buf).await {}
}

async fn serve_metadata(socket: &mut TcpStream) {
    let ext = format!("d1:md11:ut_metadatai1ee13:metadata_sizei{}ee", INFO.len());
    let mut out = Vec::new();
    frame(&mut out, &[&[20, 0][..], ext.as_bytes()].concat());
    socket.write_all(&out).await.unwrap();
    loop {
        let n = socket.read_u32().await.unwrap();
        assert!(n <= 1024);
        let mut msg = vec![0; n as usize];
        socket.read_exact(&mut msg).await.unwrap();
        if msg.starts_with(&[20, 1]) {
            break;
        }
    }
    out.clear();
    let header = format!("d8:msg_typei1e5:piecei0e10:total_sizei{}ee", INFO.len());
    frame(&mut out, &[&[20, 1][..], header.as_bytes(), INFO].concat());
    socket.write_all(&out).await.unwrap();
}

async fn https_peers(count: u8, source: Option<u8>) -> (Arc<Shared>, JoinSet<()>) {
    let (send, discovered) = mpsc::channel(1);
    let (_, udp) = mpsc::channel(1);
    let (from_https, https) = mpsc::channel(count.into());
    let mut tasks = JoinSet::new();
    for position in 1..=count {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        from_https.try_send(listener.local_addr().unwrap()).unwrap();
        tasks.spawn(serve_peer(listener, position, source == Some(position)));
    }
    let queues = Candidates {
        known: vec![],
        discovered,
        udp,
        https,
    };
    let shared = Arc::new(peer_state(0));
    tasks.spawn(queues.run(
        shared.clone(),
        Sha1::digest(INFO).into(),
        [0xff; 20],
        send,
        |addr| addr.ip().is_loopback(),
    ));
    (shared, tasks)
}

#[tokio::test]
async fn unchoked_peers_without_extensions_do_not_block_late_metadata_source() {
    let (shared, _tasks) = https_peers(50, Some(49)).await;
    let mut changed = shared.changed.subscribe();
    timeout(Duration::from_secs(10), async {
        while shared.metadata.get().is_none() {
            changed.changed().await.unwrap();
        }
    })
    .await
    .expect("the 49th HTTPS candidate should deliver metadata within ten seconds");
    assert_eq!(shared.metadata.get().unwrap().as_slice(), INFO);
}

#[tokio::test]
async fn keep_peer_without_extensions_when_no_replacement_is_available() {
    let (shared, _tasks) = https_peers(1, None).await;
    timeout(Duration::from_secs(3), async {
        while shared.connected.load(Relaxed) == 0 {
            sleep(Duration::from_millis(10)).await;
        }
    })
    .await
    .expect("the only peer should connect");
    sleep(Duration::from_millis(2500)).await;
    assert_eq!(shared.connected.load(Relaxed), 1);
    assert_eq!(shared.attempts.load(Relaxed), 1);
}

#[test]
fn only_a_slot_that_admits_the_next_peer_can_be_replaced() {
    use Source::*;
    let mut queue = Waiting::default();
    queue.running[Udp as usize] = PER_TRACKER_TRANSPORT;
    queue.running[Https as usize] = PER_TRACKER_TRANSPORT;
    let addr = Address::from(([127, 0, 0, 1], 12345));
    queue.next[Https as usize].push_back(addr);
    assert!(queue.take().is_none());
    assert!(queue.replace(Udp).is_none());
    assert!(queue.replace(Https) == Some((addr, Https)));
    assert!(queue.replace(Https).is_none());
    assert_eq!(queue.running[Https as usize], PER_TRACKER_TRANSPORT);
    assert_eq!(queue.running[Udp as usize], PER_TRACKER_TRANSPORT);
}

#[test]
fn repeated_addresses_cool_down_independently() {
    let mut recent = Recent::default();
    let now = Instant::now();
    let peer = Address::from(([127, 0, 0, 1], 1));
    recent.record(peer, now);
    assert!(recent.cooling(peer, now + Duration::from_secs(7)));
    assert!(!recent.cooling(Address::from(([127, 0, 0, 1], 2)), now));
    assert!(!recent.cooling(peer, now + Duration::from_secs(8)));
}

#[tokio::test]
async fn cached_metadata_does_not_let_idle_peers_block_video() {
    let (shared, _tasks) = https_peers(25, None).await;
    shared.metadata.set(INFO.to_vec()).unwrap();
    sleep(Duration::from_millis(1800)).await;
    assert_eq!(
        shared.attempts.load(Relaxed),
        24,
        "keep peers while choosing a file"
    );
    let mut window = crate::Window::new(BLOCK as u64, BLOCK, &[0; 20]).unwrap();
    window.start(0..BLOCK as u64, 1 << 20);
    *shared.window.lock().unwrap() = Some(window);
    shared.wake();
    timeout(Duration::from_secs(4), async {
        while shared.attempts.load(Relaxed) < 25 {
            sleep(Duration::from_millis(20)).await;
        }
    })
    .await
    .expect("try another peer when no one offers the first video block");
}

#[test]
fn pex_accepts_both_families_and_ignores_local_addresses() {
    let (peers, mut rx) = mpsc::channel(4);
    let raw = [
        b"\x14\x02d5:added6:\x08\x08\x08\x08\x1a\xe16:added636:".as_slice(),
        &[0; 16],
        &[0x1a, 0xe1],
        b"\x26\x06\x47\x00\0\0\0\0\0\0\0\0\0\0\0\x01\x1a\xe1e",
    ]
    .concat();
    Peer::new()
        .message(&raw, &peer_state(0), 1, &peers, &[0; 20])
        .unwrap();
    assert_eq!(rx.try_recv().unwrap(), "8.8.8.8:6881".parse().unwrap());
    assert_eq!(
        rx.try_recv().unwrap(),
        "[2606:4700::1]:6881".parse().unwrap()
    );
    assert!(rx.try_recv().is_err());
}
