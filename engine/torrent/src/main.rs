#![forbid(unsafe_code)]

mod browse;
mod catalog_session;
mod release_feed;

use std::process::ExitCode;

fn main() -> ExitCode {
    let mut args = std::env::args_os().skip(1);
    match (args.next(), args.next(), args.next()) {
        (None, None, None) => {
            run_engine();
            ExitCode::SUCCESS
        }
        (Some(command), None, None) if command == "desktop-v1" => {
            run_desktop();
            ExitCode::SUCCESS
        }
        (Some(command), None, None) if command == "catalog-v1" => {
            match catalog_session::run(std::io::stdin().lock(), std::io::stdout().lock()) {
                Ok(()) => ExitCode::SUCCESS,
                Err(_) => ExitCode::FAILURE,
            }
        }
        (Some(command), None, None) if command == "browse" => match browse::run() {
            Ok(()) => ExitCode::SUCCESS,
            Err(_) => ExitCode::FAILURE,
        },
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

#[tokio::main(worker_threads = 2)]
async fn run_desktop() {
    browse::desktop().await
}
