//! Outbound peer transport. Only open a UDP socket when TCP fails or stalls.
//! Each family shares one dispatcher for the lifetime of this torrent.
use super::{Address, MAX_PEERS};
use librqbit_utp::{SocketOpts, UtpSocketUdp};
use std::{io, num::NonZeroUsize, sync::Arc, time::Duration};
use tokio::{
    io::{AsyncRead, AsyncWrite},
    net::TcpStream,
    sync::OnceCell,
    time::{sleep, timeout},
};

pub(super) trait PeerStream: AsyncRead + AsyncWrite + Unpin + Send {}
impl<T: AsyncRead + AsyncWrite + Unpin + Send> PeerStream for T {}
type Stream = Box<dyn PeerStream>;

#[derive(Default)]
pub(super) struct Transport {
    v4: OnceCell<Arc<UtpSocketUdp>>,
    v6: OnceCell<Arc<UtpSocketUdp>>,
    opts: SocketOpts,
}

impl Drop for Transport {
    fn drop(&mut self) {
        // The dispatcher holds an Arc to its socket until cancelled.
        self.opts.cancellation_token.cancel();
    }
}

impl Transport {
    async fn utp(&self, addr: Address) -> io::Result<Stream> {
        let (socket, bind) = if addr.is_ipv4() {
            (&self.v4, Address::from(([0; 4], 0)))
        } else {
            (&self.v6, Address::from(([0u16; 8], 0)))
        };
        let socket = socket
            .get_or_try_init(|| async {
                let opts = SocketOpts {
                    disable_nagle: true,
                    max_live_vsocks: NonZeroUsize::new(MAX_PEERS),
                    vsock_rx_bufsize_bytes: NonZeroUsize::new(512 * 1024),
                    vsock_tx_bufsize_bytes_initial: NonZeroUsize::new(8192),
                    vsock_tx_bufsize_bytes_max: NonZeroUsize::new(64 * 1024),
                    ..self.opts.clone()
                };
                UtpSocketUdp::new_udp_with_opts(bind, opts, Default::default()).await
            })
            .await
            .map_err(io::Error::other)?;
        let stream = socket.connect(addr).await.map_err(io::Error::other)?;
        Ok(Box::new(stream))
    }

    async fn tcp(addr: Address) -> io::Result<Stream> {
        let stream = TcpStream::connect(addr).await?;
        stream.set_nodelay(true)?;
        Ok(Box::new(stream))
    }

    pub(super) async fn dial(&self, addr: Address) -> io::Result<Stream> {
        timeout(Duration::from_millis(1800), async {
            let tcp = Self::tcp(addr);
            tokio::pin!(tcp);
            tokio::select! {
                result = &mut tcp => return match result {
                    Ok(stream) => Ok(stream),
                    Err(_) => self.utp(addr).await,
                },
                _ = sleep(Duration::from_millis(350)) => {}
            }
            // One failed transport must not cancel a pending connection on the other.
            let udp = self.utp(addr);
            tokio::pin!(udp);
            tokio::select! {
                result = &mut tcp => match result {
                    Ok(stream) => Ok(stream),
                    Err(_) => udp.await,
                },
                result = &mut udp => match result {
                    Ok(stream) => Ok(stream),
                    Err(_) => tcp.await,
                },
            }
        })
        .await?
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use tokio::io::{AsyncReadExt, AsyncWriteExt};

    #[tokio::test]
    async fn fallback_exchanges_bytes_with_a_utp_only_peer() {
        check_utp(Address::from(([127, 0, 0, 1], 0))).await;
        if tokio::net::UdpSocket::bind("[::1]:0").await.is_ok() {
            check_utp("[::1]:0".parse().unwrap()).await;
        }
    }

    #[tokio::test]
    async fn fast_tcp_does_not_open_a_udp_socket() {
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let transport = Transport::default();
        let _stream = transport
            .dial(listener.local_addr().unwrap())
            .await
            .unwrap();
        assert!(!transport.v4.initialized() && !transport.v6.initialized());
    }

    async fn check_utp(bind: Address) {
        let options = SocketOpts::default();
        let server = UtpSocketUdp::new_udp_with_opts(bind, options.clone(), Default::default())
            .await
            .unwrap();
        let transport = Transport::default();
        let addr = server.bind_addr();
        let client = async {
            let mut stream = transport.dial(addr).await.unwrap();
            stream.write_all(b"hello").await.unwrap();
            let mut answer = [0; 5];
            stream.read_exact(&mut answer).await.unwrap();
            assert_eq!(&answer, b"world");
        };
        let peer = async {
            let mut stream = server.accept().await.unwrap();
            let mut message = [0; 5];
            stream.read_exact(&mut message).await.unwrap();
            assert_eq!(&message, b"hello");
            stream.write_all(b"world").await.unwrap();
            stream.flush().await.unwrap();
        };
        timeout(Duration::from_secs(5), async { tokio::join!(client, peer) })
            .await
            .unwrap();
        options.cancellation_token.cancel();
    }
}
