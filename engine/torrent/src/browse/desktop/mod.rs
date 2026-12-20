//! One bounded, cancellable desktop request per process. No subprocesses.
use super::{dispatch, fold};
use futures_util::{stream, StreamExt};
use serde_json::{json, Value};
use std::io::{self, Read, Write};
use std::time::Duration;
use tokio::time::timeout;
mod anime;
mod bridge;
mod cache;
pub(super) mod gallery;
mod pages;
mod zona;
use cache::Session;
use vesper_torrent::provider_policy::CatalogKind::*;
const ZONA: &str = "https://w140.zona.plus";
const LIB: &str = "https://aniliberty.top/api/v1";
const SHIKI: &str = "https://shikimori.io";
fn text(v: &Value) -> &str {
    v.as_str().unwrap_or_default()
}
fn num(v: &Value) -> i64 {
    v.as_i64().unwrap_or_default()
}
fn array(v: &Value) -> &[Value] {
    v.as_array().map(Vec::as_slice).unwrap_or_default()
}
fn escape(s: &str) -> String {
    use percent_encoding::{utf8_percent_encode, NON_ALPHANUMERIC};
    const SET: &percent_encoding::AsciiSet = &NON_ALPHANUMERIC
        .remove(b'-')
        .remove(b'.')
        .remove(b'_')
        .remove(b'~');
    utf8_percent_encode(s, SET).to_string()
}

fn send(reply: Value) -> Result<(), ()> {
    let mut line = serde_json::to_vec(&reply).map_err(|_| ())?;
    if line.len() > super::LIMIT {
        return Err(());
    }
    line.push(b'\n');
    let mut out = io::stdout().lock();
    out.write_all(&line)
        .and_then(|_| out.flush())
        .map_err(|_| ())
}

async fn process(request: Value) -> Result<(), ()> {
    let film = &request["film"];
    let mut session = Session::new(request["refresh"] == true)?;
    if request["transport"] == "client" {
        session.use_client();
    }
    let release = request.get("release").filter(|v| !v.is_null());
    match text(&request["op"]) {
        "catalog" => send(pages::load(&session, &request, send).await?)?,
        "path" => {
            send(json!({"path":zona::resolve(&session,film,request["byTitle"] == true).await?}))?
        }
        "guide" => {
            if film["series"] != true || film["anime"] == true {
                return Err(());
            }
            let path = zona::path(&session, film).await?;
            if path.is_empty() {
                return Err(());
            }
            let (kind, suffix) = match request["season"].as_i64() {
                Some(n @ 1..=999) => ("zona.episodes", format!("/season-{n}")),
                None if request["season"].is_null() => ("zona.seasons", String::new()),
                _ => return Err(()),
            };
            let html = session
                .get(&format!("{ZONA}{path}{suffix}"), Detail)
                .await?;
            send(dispatch(
                &json!({"op":kind,"path":path,"season":request["season"],"html":&*html}),
            )?)?;
        }
        "gallery" => {
            let images = timeout(
                Duration::from_secs(10),
                gallery::images(&session, film, release),
            )
            .await
            .unwrap_or_default();
            send(json!({"images":images}))?;
        }
        "sources" => {
            vesper_torrent::anime_sources(
                film,
                num(&request["episode"]).try_into().map_err(|_| ())?,
                release,
                send,
            )
            .await?
        }
        _ => return Err(()),
    }
    Ok(())
}

pub(crate) async fn run() {
    use std::io::BufRead;
    let mut bytes = Vec::new();
    let result = async {
        io::stdin()
            .lock()
            .take((6 << 20) + 1)
            .read_until(b'\n', &mut bytes)
            .map_err(|_| ())?;
        if bytes.len() > 6 << 20 {
            return Err(());
        }
        let mut v: Value = serde_json::from_slice(&bytes).map_err(|_| ())?;
        if let Some(data) = v.get_mut("release").filter(|v| !v.is_null()) {
            use base64::{engine::general_purpose::STANDARD, Engine};
            let body = STANDARD.decode(text(data)).map_err(|_| ())?;
            if body.len() > 4 << 20 {
                return Err(());
            }
            *data = serde_json::from_slice(&body).map_err(|_| ())?;
        }
        process(v).await
    };
    if !matches!(timeout(Duration::from_secs(38), result).await, Ok(Ok(()))) {
        let _ = send(json!({"error":"Источник недоступен"}));
    }
}
