#![forbid(unsafe_code)]

mod release_feed;

use std::process::ExitCode;

fn main() -> ExitCode {
    let mut args = std::env::args_os().skip(1);
    match (args.next(), args.next(), args.next()) {
        (None, None, None) => {
            run_engine();
            ExitCode::SUCCESS
        }
        (Some(command), Some(mode), None) if command == "release-feed" => {
            let series = match mode.to_str() {
                Some("movie") => Some(false),
                Some("tv") => Some(true),
                Some("all") => None,
                _ => return ExitCode::FAILURE,
            };
            match release_feed::run(series) {
                Ok(()) => ExitCode::SUCCESS,
                Err(_) => ExitCode::FAILURE,
            }
        }
        _ => ExitCode::FAILURE,
    }
}

#[tokio::main(worker_threads = 2)]
async fn run_engine() {
    vesper_torrent::run().await;
}
