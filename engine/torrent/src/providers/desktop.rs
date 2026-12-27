//! Common publication lookup, deadlines and fallback for desktop clients.
use super::{direct, http, ok, planning, Error, Http, Query, Source, Stream};
use futures_util::{stream::FuturesUnordered, StreamExt};
use serde_json::json;
use std::{
    collections::HashMap,
    sync::{LazyLock, Mutex},
    time::{Duration, Instant},
};

type Publications = HashMap<(Query, String), (Instant, Vec<Source>)>;
static INDEX: LazyLock<Mutex<Publications>> = LazyLock::new(|| Mutex::new(HashMap::new()));

// Only publication ids and metadata are retained. Always resolve signed links anew.
pub(super) fn cached(q: &Query, p: &str) -> Option<Vec<Source>> {
    let index = INDEX.lock().ok()?;
    let (until, rows) = index.get(&(q.clone(), p.to_owned()))?;
    (*until > Instant::now()).then(|| rows.clone())
}
pub(super) fn remember(q: &Query, p: &str, rows: Vec<Source>) {
    if rows.is_empty() {
        return;
    }
    let Ok(mut index) = INDEX.lock() else { return };
    if index.len() >= 128 {
        if let Some(key) = index
            .iter()
            .min_by_key(|(_, entry)| entry.0)
            .map(|(key, _)| key.clone())
        {
            index.remove(&key);
        }
    }
    index.insert(
        (q.clone(), p.to_owned()),
        (Instant::now() + Duration::from_secs(600), rows),
    );
}
pub(super) fn forget(q: &Query, p: &str) {
    if let Ok(mut index) = INDEX.lock() {
        index.remove(&(q.clone(), p.to_owned()));
    }
}

pub(super) fn allowed(row: &Stream) -> bool {
    if !crate::provider_url::allowed(&row.provider, &row.url, "")
        || row.url.len() > 4096
        || !http::https(&row.url)
        || !(1..=4320).contains(&row.height)
    {
        return false;
    }
    if row.provider == "ok" {
        return ok::is_file(&row.url);
    }
    let Ok(url) = url::Url::parse(&row.url) else {
        return false;
    };
    let path = percent_encoding::percent_decode_str(url.path())
        .decode_utf8_lossy()
        .to_ascii_lowercase();
    if path.contains("..")
        || path.contains(['\\', '\0'])
        || path.contains(".mpd")
        || path.split('/').any(|part| {
            part.split(['.', '-', '_']).next() == Some("drm")
                || [
                    "license",
                    "licence",
                    "encrypted",
                    "widevine",
                    "playready",
                    "fairplay",
                ]
                .iter()
                .any(|key| part.contains(key))
        })
    {
        return false;
    }
    match row.provider.as_str() {
        "rutube" | "mosfilm" => url.path().to_ascii_lowercase().ends_with(".m3u8"),
        "archive" => path.ends_with(".mp4"),
        "commons" => url.path().starts_with("/wikipedia/commons/") && path.ends_with(".webm"),
        _ => false,
    }
}

type ProviderResult<'a> = (&'a str, Result<Vec<Stream>, Error>);
pub(super) type Preview<'a> = &'a mut (dyn FnMut(serde_json::Value) -> Result<(), ()> + Send);

fn merge(results: &[ProviderResult<'_>], minutes: i32) -> Result<Vec<Stream>, Error> {
    let mut rows = Vec::new();
    let mut failure = None;
    for &(name, ref result) in results {
        match result {
            Ok(items) => rows.extend(items.iter().filter(|row| allowed(row))),
            Err(Error::Legal | Error::Status(451)) => failure = Some(Error::Legal),
            Err(err) if name != "mobile" && failure.is_none() => failure = Some(*err),
            _ => {}
        }
    }
    if rows.is_empty() {
        return failure.map_or(Ok(Vec::new()), Err);
    }
    let mut links = HashMap::new();
    let choices: Vec<_> = rows
        .iter()
        .map(|s| {
            let next = links.len();
            planning::Resolved {
                provider: &s.provider,
                key: &s.key,
                height: s.height,
                seconds: s.seconds,
                link: *links.entry(&s.url).or_insert(next),
            }
        })
        .collect();
    Ok(planning::order(&choices, minutes, false)
        .into_iter()
        .take(64)
        .map(|i| rows[i].clone())
        .collect())
}

pub(super) async fn resolve(
    http: &Http,
    q: &Query,
    preview: Option<Preview<'_>>,
) -> Result<Vec<Stream>, Error> {
    let pending = crate::provider_policy::DIRECT
        .iter()
        .copied()
        .filter(|(name, _)| {
            crate::provider_policy::supports(name, &q.title, q.year, q.series(), false)
        })
        .enumerate()
        .map(|(index, (name, seconds))| async move {
            let result = tokio::time::timeout(Duration::from_secs(seconds), direct(http, q, name))
                .await
                .unwrap_or(Err(Error::Status(408)));
            (index, name, result)
        })
        .collect();
    collect(pending, if q.series() { 0 } else { q.minutes }, preview).await
}

async fn collect(
    mut pending: FuturesUnordered<
        impl std::future::Future<Output = (usize, &'static str, Result<Vec<Stream>, Error>)>,
    >,
    minutes: i32,
    mut preview: Option<Preview<'_>>,
) -> Result<Vec<Stream>, Error> {
    // Completion order must not break ties or change error precedence.
    let mut results = vec![("", Ok(Vec::new())); pending.len()];
    let mut last = Vec::new();
    while let Some((index, name, result)) = pending.next().await {
        let added = result.as_ref().is_ok_and(|rows| !rows.is_empty());
        results[index] = (name, result);
        let Some(send) = preview.as_mut() else {
            continue;
        };
        if !added || pending.is_empty() {
            continue;
        }
        let Ok(rows) = merge(&results, minutes) else {
            continue;
        };
        if !rows.is_empty() && rows != last {
            send(json!({"preview":true,"streams":rows})).map_err(|_| Error::Network)?;
            last = rows;
        }
    }
    merge(&results, minutes)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[tokio::test]
    async fn early_snapshot_unblocks_a_later_higher_priority_source() {
        let first = tokio::sync::Notify::new();
        let second = tokio::sync::Notify::new();
        let pending = (0..3)
            .map(|index| {
                let (first, second) = (&first, &second);
                async move {
                    match index {
                        0 => first.notified().await,
                        1 => second.notified().await,
                        _ => {}
                    }
                    if index == 1 {
                        return (index, "ok", Err(Error::Network));
                    }
                    let name = if index == 0 { "rutube" } else { "mosfilm" };
                    let mut row = Stream::new(
                        720,
                        format!("https://cache.rtbcdn.ru/{index}.m3u8"),
                        "Студия",
                    );
                    row.provider = name.into();
                    row.key = index.to_string();
                    let mut invalid = row.clone();
                    invalid.url = "https://rutube.ru.example.org/1.m3u8".into();
                    (index, name, Ok(vec![row, invalid]))
                }
            })
            .collect();
        let mut count = 0;
        let mut preview = |packet: serde_json::Value| {
            count += 1;
            assert_eq!(packet["preview"], true);
            let rows = packet["streams"].as_array().unwrap();
            assert_eq!(rows.len(), count);
            assert_eq!(rows.last().unwrap()["key"], "2");
            if count == 1 {
                first.notify_one()
            } else {
                second.notify_one()
            }
            Ok(())
        };
        let rows = tokio::time::timeout(
            Duration::from_secs(2),
            collect(pending, 0, Some(&mut preview)),
        )
        .await
        .unwrap()
        .unwrap();
        assert_eq!(count, 2);
        assert_eq!(rows.len(), 2);
        assert_eq!(rows[0].key, "0");
        assert_eq!(rows[1].key, "2");
    }

    #[tokio::test]
    async fn closed_preview_channel_drops_remaining_lookups() {
        let pending = (0..2)
            .map(|index| async move {
                if index == 1 {
                    std::future::pending::<()>().await;
                }
                let mut row = Stream::new(720, "https://cache.rtbcdn.ru/a.m3u8", "Оригинал");
                row.provider = "rutube".into();
                (index, "rutube", Ok(vec![row]))
            })
            .collect();
        let result = tokio::time::timeout(
            Duration::from_secs(2),
            collect(pending, 0, Some(&mut |_| Err(()))),
        )
        .await
        .unwrap();
        assert_eq!(result, Err(Error::Network));
    }

    #[tokio::test]
    async fn cached_ids_do_not_cross_episodes_and_failed_extracts_try_the_next_key() {
        let q = Query {
            title: "serial".into(),
            season: 1,
            episode: 2,
            ..Default::default()
        };
        let rows: Vec<_> = ["first", "second"]
            .into_iter()
            .map(|key| Source {
                provider: "ok".into(),
                key: key.into(),
                ..Default::default()
            })
            .collect();
        remember(&q, "ok", rows);
        assert!(cached(&q, "rutube").is_none());
        assert!(cached(
            &Query {
                episode: 3,
                ..q.clone()
            },
            "ok"
        )
        .is_none());
        let rows = cached(&q, "ok").unwrap();
        let calls = std::cell::Cell::new(0);
        let result = super::super::resolve_publications(&q, "ok", &rows, |s| {
            calls.set(calls.get() + 1);
            std::future::ready(if s.key == "first" {
                Err(Error::Network)
            } else {
                Ok(vec![Stream {
                    key: s.key.clone(),
                    ..Default::default()
                }])
            })
        })
        .await
        .unwrap();
        assert_eq!(calls.get(), 2);
        assert_eq!(result[0].key, "second");
        assert_eq!(result[0].publication.as_ref().unwrap().key, "second");
        forget(&q, "ok");
        assert!(cached(&q, "ok").is_none());
    }
    #[test]
    fn optional_failures_and_signed_links() {
        let mut row = Stream::new(720, "https://cache.rtbcdn.ru/one.m3u8?t=a", "Дубляж");
        row.provider = "rutube".into();
        row.key = "42".into();
        let mut other = row.clone();
        other.provider = "mosfilm".into();
        other.url = "https://rutube.ru/one.m3u8?t=b".into();
        let mut bad = row.clone();
        bad.url = "https://rutube.ru.example.org/one.m3u8".into();
        assert!(!allowed(&bad));
        assert_eq!(
            merge(
                &[
                    ("ok", Err(Error::Legal)),
                    ("rutube", Ok(vec![row.clone(), other, bad]))
                ],
                90
            ),
            Ok(vec![row])
        );
        assert_eq!(merge(&[("mobile", Err(Error::Network))], 90), Ok(vec![]));
        assert_eq!(
            merge(
                &[
                    ("rutube", Err(Error::Network)),
                    ("ok", Err(Error::Status(451)))
                ],
                90
            ),
            Err(Error::Legal)
        );
    }
}
