//! Sequential commands per worker. Only the transport and request counter survive a command.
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
mod mobile;
mod pages;
mod zona;
use cache::Session;
use vesper_torrent::endpoints::{self, escape, LIB, SHIKI, ZONA};
use vesper_torrent::provider_policy::CatalogKind::*;
fn text(v: &Value) -> &str {
    v.as_str().unwrap_or_default()
}
fn num(v: &Value) -> i64 {
    v.as_i64().unwrap_or_default()
}
fn array(v: &Value) -> &[Value] {
    v.as_array().map(Vec::as_slice).unwrap_or_default()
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

#[derive(serde::Deserialize)]
#[serde(rename_all = "lowercase")]
enum Operation {
    Health,
    Browse,
    Provider,
    Aniliberty,
    Release,
    Document,
    Catalog,
    TvListing,
    Path,
    Guide,
    Gallery,
    Sources,
}

async fn process(request: Value, bridge: &bridge::Bridge) -> Result<(), ()> {
    use Operation::*;
    let op: Operation = serde_json::from_value(request["op"].clone()).map_err(|_| ())?;
    match op {
        Provider => {
            return send(
                vesper_torrent::lookup_session(request, send)
                    .await
                    .unwrap_or_else(|e| json!({"error":e})),
            )
        }
        Aniliberty => {
            return send(
                vesper_torrent::liberty_reply(&request["query"], request.get("release"))
                    .await
                    .unwrap_or_else(|e| json!({"error":e})),
            )
        }
        Browse => return send(dispatch(&request["request"])?),
        Health => return send(json!({"ok":true,"protocol":"vesper-session-v1"})),
        _ => {}
    }
    let film = &request["film"];
    let mut session = Session::new(request["refresh"] == true)?;
    if request["transport"] == "client" {
        session.use_client(bridge.clone(), request["clientCards"] == true);
    }
    let release = request.get("release").filter(|v| !v.is_null());
    match op {
        Document if request["transport"] == "client" => {
            let kind = match text(&request["kind"]) {
                "Listing" => Listing,
                "Api" => Api,
                "Detail" => Detail,
                "Feed" => Feed,
                _ => return Err(()),
            };
            let url = text(&request["url"]);
            if !url.starts_with("https://") {
                return Err(());
            }
            let body = session.get(url, kind).await?;
            send(json!({"body":&*body,"stale":!session.cacheable()}))?;
        }
        Release => {
            // The release may contain temporary media links. Never put it in the disk cache.
            let id = request["id"]
                .as_i64()
                .filter(|n| (1..=999999999).contains(n))
                .ok_or(())?;
            send(session.release(id).await?)?;
        }
        TvListing => send(mobile::tv_listing(&session, &request).await?)?,
        Catalog => send(pages::load(&session, &request, send).await?)?,
        Path => {
            send(json!({"path":zona::resolve(&session,film,request["byTitle"] == true).await?}))?
        }
        Guide => {
            let detail = request["profile"] == "swift";
            if (film["series"] != true && !detail) || film["anime"] == true {
                return Err(());
            }
            let (kind, suffix) = match request["season"].as_i64() {
                Some(n @ 1..=999) => ("zona.episodes", format!("/season-{n}")),
                None if request["season"].is_null() => ("zona.seasons", String::new()),
                _ => return Err(()),
            };
            let id = text(&film["id"]);
            let mobile = || mobile::guide(&session, film, request["season"].as_i64());
            if id.starts_with("mzona-") || (id.starts_with("num-") && film["mobile"] == true) {
                return send(mobile().await?);
            }
            let path = match zona::path(&session, film).await {
                Ok(path) if !path.is_empty() => path,
                Err(_) if id.starts_with("num-") => return send(mobile().await?),
                _ => return Err(()),
            };
            let html = session
                .get(&format!("{ZONA}{path}{suffix}"), Detail)
                .await?;
            let reply = if detail {
                dispatch(
                    &json!({"op":"zona.detail","profile":"swift","path":path,"series":film["series"],"html":&*html}),
                )?
            } else {
                dispatch(&json!({"op":kind,"path":path,"season":request["season"],"html":&*html}))?
            };
            send(reply)?;
        }
        Gallery => {
            let images = timeout(
                Duration::from_secs(10),
                gallery::images(&session, film, release),
            )
            .await
            .unwrap_or_default();
            send(json!({"images":images}))?;
        }
        Sources => {
            vesper_torrent::anime_sources(
                film,
                num(&request["episode"]).try_into().map_err(|_| ())?,
                release,
                match request.get("studio") {
                    None | Some(Value::Null) => None,
                    Some(id) => Some(id.as_str().ok_or(())?),
                },
                send,
            )
            .await?
        }
        _ => return Err(()),
    }
    Ok(())
}

async fn request(bytes: &[u8], bridge: &bridge::Bridge) -> Result<(), ()> {
    let mut v: Value = serde_json::from_slice(bytes).map_err(|_| ())?;
    if let Some(data) = v.get_mut("release").filter(|v| !v.is_null()) {
        use base64::{engine::general_purpose::STANDARD, Engine};
        let body = STANDARD.decode(text(data)).map_err(|_| ())?;
        if body.len() > 4 << 20 {
            return Err(());
        }
        *data = serde_json::from_slice(&body).map_err(|_| ())?;
    }

    process(v, bridge).await
}

async fn execute(bytes: &[u8], bridge: &bridge::Bridge) {
    if !matches!(
        timeout(Duration::from_secs(38), request(bytes, bridge)).await,
        Ok(Ok(()))
    ) {
        let _ = send(json!({"error":"Источник недоступен"}));
    }
}

pub(crate) async fn run() {
    let (tx, mut rx) = tokio::sync::mpsc::channel(1);
    let bridge = bridge::Bridge::start(tx);
    while let Some(bytes) = rx.recv().await {
        execute(&bytes, &bridge).await;
        bridge.finish();
        if send(json!({"end":true})).is_err() {
            break;
        }
    }
}
