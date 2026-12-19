#![forbid(unsafe_code)]

#[tokio::main(worker_threads = 2)]
async fn main() {
    vesper_torrent::run().await;
}
