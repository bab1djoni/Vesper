//! The macOS helper used to launch a process per provider and per publication.
//! Use one deadline per provider and keep mobile hints optional.
use super::{direct, http, ok, planning, Error, Http, Query, Stream};
use std::{collections::HashMap, time::Duration};

fn allowed(row: &Stream) -> bool {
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

fn merge(
    results: Vec<(&str, Result<Vec<Stream>, Error>)>,
    minutes: i32,
) -> Result<Vec<Stream>, Error> {
    let mut rows = Vec::new();
    let mut failure = None;
    for (name, result) in results {
        match result {
            Ok(items) => rows.extend(items.into_iter().filter(allowed)),
            Err(Error::Legal | Error::Status(451)) => failure = Some(Error::Legal),
            Err(err) if name != "mobile" && failure.is_none() => failure = Some(err),
            _ => {}
        }
    }
    if rows.is_empty() {
        return failure.map_or(Ok(rows), Err);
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
        .map(|i| rows[i].clone())
        .collect())
}

pub(super) async fn resolve(http: &Http, q: &Query) -> Result<Vec<Stream>, Error> {
    let sources = crate::provider_policy::DIRECT
        .iter()
        .copied()
        .filter(|(name, _)| {
            crate::provider_policy::supports(name, &q.title, q.year, q.series(), false)
        });
    let results = futures_util::future::join_all(sources.map(|(name, seconds)| async move {
        let result = tokio::time::timeout(Duration::from_secs(seconds), direct(http, q, name))
            .await
            .unwrap_or(Err(Error::Network));
        (name, result)
    }))
    .await;
    merge(results, if q.series() { 0 } else { q.minutes })
}

#[cfg(test)]
mod tests {
    use super::*;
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
                vec![
                    ("ok", Err(Error::Legal)),
                    ("rutube", Ok(vec![row.clone(), other, bad]))
                ],
                90
            ),
            Ok(vec![row])
        );
        assert_eq!(merge(vec![("mobile", Err(Error::Network))], 90), Ok(vec![]));
        assert_eq!(
            merge(
                vec![
                    ("rutube", Err(Error::Network)),
                    ("ok", Err(Error::Status(451)))
                ],
                90
            ),
            Err(Error::Legal)
        );
    }
}
