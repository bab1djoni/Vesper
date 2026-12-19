// The public archive supplies only metadata. Follow neither arbitrary links on a
// release page nor the trackers, web seeds or nodes inside a .torrent file.
use super::{
    audio::SUBTITLES, compare, media_format, read_body, release_id, select, words, Query, Release,
};
use crate::{bencode, metadata};
use reqwest::{Client, StatusCode};
use scraper::{ElementRef, Html, Selector};
use serde::Deserialize;
use sha1::{Digest, Sha1};
use std::collections::{BTreeSet, HashMap, HashSet};
use std::sync::{Arc, LazyLock, Mutex};
use std::time::{Duration, Instant};

const ORIGIN: &str = "https://senu.pro";
const INDEX_TTL: Duration = Duration::from_secs(600);
const MAX_PAGES: usize = 4;
const MAX_TORRENTS: usize = 8;

pattern!(PAGE_PATH, r"^/p/[A-Za-z0-9_-]{1,64}/$");
pattern!(
    MARKER,
    r"(?i)(?:^|[^a-zа-яё])(?:тв|tv|ова|ova|она|ona|фильм|film|movie|спешл|спэшл|special)(?:[^a-zа-яё]|$)"
);
pattern!(BRACKETS, r"\[([^\]]*)\]");
pattern!(TV_TAG, r"(?i)^(?:тв|tv)\s*[-–—]?\s*([0-9]{1,2})?$");
pattern!(
    SEASON_AFTER,
    r"(?i)(?:season|сезон[а-яё]*)\s*[-:]?\s*([0-9]{1,2})"
);
pattern!(
    SEASON_BEFORE,
    r"(?i)(?:^|[^0-9])([0-9]{1,2})\s*(?:-?(?:й|ой|ий)|st|nd|rd|th)?\s*(?:season|сезон[а-яё]*)"
);
pattern!(
    ORDINAL,
    r"(?i)(перв|втор|трет|четв[её]рт|пят|шест|седьм|восьм|девят|десят)\p{L}*\s+сезон"
);
pattern!(
    EPISODES,
    r"(?i)([0-9]{1,5})\s*(?:эп(?:изод\w*)?\.?|episodes?|eps?)(?:[^a-zа-яё]|$)"
);
pattern!(YEAR, r"(?:^|[^0-9])((?:18|19|20)[0-9]{2})(?:[^0-9]|$)");
pattern!(
    SUBTITLE_ONLY,
    r"(?i)(?:только|лишь)\s+(?:перевед[её]нн\p{L}*\s+)?субтитр|(?:^|[^а-яё])без\s+озвучки(?:[^а-яё]|$)"
);
pattern!(MEDIA_PATH, r"^/media/[0-9]{1,12}\.torrent$");

#[derive(Default, Deserialize)]
#[serde(default)]
struct Entry {
    title: String,
    content: String,
    date: String,
    permalink: String,
}

struct Index {
    expires: Instant,
    entries: Arc<[Entry]>,
}

static INDEXES: LazyLock<Mutex<HashMap<String, Index>>> =
    LazyLock::new(|| Mutex::new(HashMap::new()));

async fn fetch(client: &Client, url: String, accept: &str, limit: usize) -> Result<Vec<u8>, ()> {
    let response = client
        .get(url)
        .header("Accept", accept)
        .header("User-Agent", "Vesper/1.8.2")
        .send()
        .await
        .map_err(|_| ())?;
    if response.status() != StatusCode::OK {
        return Err(());
    }
    read_body(response, limit).await
}

async fn index(client: &Client, origin: &str) -> Result<Arc<[Entry]>, ()> {
    if let Some(item) = INDEXES.lock().map_err(|_| ())?.get(origin) {
        if Instant::now() < item.expires {
            return Ok(item.entries.clone());
        }
    }
    let bytes = fetch(
        client,
        format!("{origin}/search/index.json"),
        "application/json",
        2 << 20,
    )
    .await?;
    let mut entries: Vec<Entry> = serde_json::from_slice(&bytes).map_err(|_| ())?;
    if entries.len() > 4096 {
        return Err(());
    }
    entries.retain(|e| {
        !e.title.trim().is_empty()
            && !e.permalink.trim().is_empty()
            && e.title.len() <= 4096
            && e.content.len() <= 8192
            && e.permalink.len() <= 2048
    });
    let entries: Arc<[Entry]> = entries.into();
    let mut cache = INDEXES.lock().map_err(|_| ())?;
    if cache.len() >= 4 && !cache.contains_key(origin) {
        if let Some(oldest) = cache
            .iter()
            .min_by_key(|(_, v)| v.expires)
            .map(|(k, _)| k.clone())
        {
            cache.remove(&oldest);
        }
    }
    cache.insert(
        origin.to_owned(),
        Index {
            expires: Instant::now() + INDEX_TTL,
            entries: entries.clone(),
        },
    );
    Ok(entries)
}

// Only accept absolute URLs from the original host, or plain relative paths.
// Validate before any URL normalization can turn a traversal into a valid path.
fn page_path<'a>(origin: &str, link: &'a str) -> Option<&'a str> {
    let link = link.trim();
    let path = if link.starts_with('/') {
        link
    } else {
        let (base, path) = link.split_at_checked(origin.len())?;
        if !base.eq_ignore_ascii_case(origin) {
            return None;
        }
        path
    };
    PAGE_PATH.is_match(path).then_some(path)
}

fn strip_markers(mut raw: &str) -> &str {
    raw = raw.trim();
    while let Some((head, tail)) = raw.strip_suffix(']').and_then(|v| v.rsplit_once('[')) {
        if !MARKER.is_match(tail) {
            break;
        }
        raw = head.trim_end();
    }
    raw
}

fn aliases(raw: &str) -> impl Iterator<Item = String> + '_ {
    let raw = raw.trim();
    std::iter::once(raw)
        .chain(raw.split(" / ").filter(move |s| *s != raw))
        .chain(raw.split(" | ").filter(move |s| *s != raw))
        .map(|s| words(strip_markers(s)))
        .filter(|s| !s.is_empty())
}

struct Titles {
    title: HashSet<String>,
    original: HashSet<String>,
}

impl Titles {
    fn new(q: &Query) -> Self {
        Self {
            title: aliases(&q.title).collect(),
            original: aliases(&q.original).collect(),
        }
    }

    fn matches(&self, names: impl Iterator<Item = String>) -> bool {
        let mut title = false;
        let mut original = self.original.is_empty();
        for key in names {
            title |= self.title.contains(&key);
            original |= self.original.contains(&key);
            if title && original {
                return true;
            }
        }
        false
    }
}

fn candidates<'a>(origin: &str, entries: &'a [Entry], names: &Titles, year: i32) -> Vec<&'a str> {
    let mut seen = HashSet::new();
    let mut matches = Vec::new();
    let date = format!("{year}-");
    for entry in entries {
        let Some(path) = page_path(origin, &entry.permalink) else {
            continue;
        };
        let original = entry.content.trim().lines().next().unwrap_or_default();
        if names.matches(aliases(&entry.title).chain(aliases(original))) && seen.insert(path) {
            matches.push((!entry.date.starts_with(&date), path));
        }
    }
    matches.sort_by_key(|m| m.0);
    matches
        .into_iter()
        .take(MAX_PAGES)
        .map(|(_, path)| path)
        .collect()
}

fn seasons(title: &str, subtitle: &str) -> BTreeSet<i32> {
    let mut found = BTreeSet::new();
    for tag in BRACKETS.captures_iter(title) {
        for part in tag[1].split(',') {
            if let Some(m) = TV_TAG.captures(part.trim()) {
                let n = m
                    .get(1)
                    .and_then(|s| s.as_str().parse::<i32>().ok())
                    .unwrap_or(1);
                if n > 0 {
                    found.insert(n);
                }
            }
        }
    }
    if !found.is_empty() {
        return found;
    }
    let text = format!("{} {subtitle}", strip_markers(title));
    for regex in [&SEASON_AFTER, &SEASON_BEFORE] {
        for m in regex.captures_iter(&text) {
            if let Ok(n @ 1..=99) = m[1].parse::<i32>() {
                found.insert(n);
            }
        }
    }
    let stems = [
        "перв",
        "втор",
        "трет",
        "четв",
        "пят",
        "шест",
        "седьм",
        "восьм",
        "девят",
        "десят",
    ];
    for m in ORDINAL.captures_iter(&text) {
        let stem = m[1].to_lowercase();
        if let Some(i) = stems.iter().position(|s| stem.starts_with(s)) {
            found.insert(i as i32 + 1);
        }
    }
    if found.is_empty() {
        found.insert(1);
    }
    found
}

fn span(kind: &str, title: &str, subtitle: &str, q: &Query) -> Option<[i32; 4]> {
    let kind = kind.to_lowercase();
    if q.season == 0 {
        return ["фильм", "film", "movie"]
            .iter()
            .any(|s| kind.starts_with(s))
            .then_some([0; 4]);
    }
    if ![
        "сериал",
        "тв",
        "tv",
        "ova",
        "ова",
        "ona",
        "она",
        "спешл",
        "спэшл",
        "special",
    ]
    .iter()
    .any(|s| kind.starts_with(s))
    {
        return None;
    }
    let seasons = seasons(title, subtitle);
    if !seasons.contains(&q.season) {
        return None;
    }
    let mut episodes = 0;
    for m in EPISODES.captures_iter(&kind) {
        let n = m[1].parse::<i32>().ok()?;
        if n <= 99999 - episodes {
            episodes += n;
        }
    }
    if episodes > 0 && q.episode > episodes {
        return None;
    }
    Some([*seasons.first()?, *seasons.last()?, 1, episodes.max(1)])
}

fn visible(element: ElementRef<'_>) -> String {
    element
        .descendants()
        .filter_map(|node| {
            let text = node.value().as_text()?;
            let parent = ElementRef::wrap(node.parent()?)?;
            (!matches!(parent.value().name(), "script" | "style")).then_some(text.text.as_ref())
        })
        .flat_map(str::split_whitespace)
        .collect::<Vec<_>>()
        .join(" ")
}

fn field(element: ElementRef<'_>, selector: &str) -> String {
    let query = Selector::parse(selector).unwrap();
    element
        .select(&query)
        .next()
        .map(visible)
        .unwrap_or_default()
}

fn year(text: &str) -> Option<i32> {
    YEAR.captures(text)?[1].parse().ok()
}

struct Page {
    span: [i32; 4],
    torrents: Vec<(String, String)>,
}

fn page(html: &str, q: &Query, names: &Titles) -> Option<Page> {
    let doc = Html::parse_document(html);
    let root = doc.root_element();
    let title = field(root, "h2.article-title");
    let subtitle = field(root, "h3.article-subtitle");
    let content = doc
        .select(&Selector::parse("section.article-content").unwrap())
        .next()
        .unwrap_or(root);
    let mut fields = HashMap::new();
    let strong = Selector::parse("strong").unwrap();
    let code = Selector::parse("code").unwrap();
    for item in content.select(&Selector::parse("li").unwrap()) {
        let Some(key) = item.select(&strong).next() else {
            continue;
        };
        let Some(value) = item.select(&code).next() else {
            continue;
        };
        let key = visible(key).to_lowercase();
        fields
            .entry(key.trim_end_matches(':').to_owned())
            .or_insert_with(|| visible(value));
    }
    if !names.matches(
        aliases(&title).chain(aliases(&subtitle)).chain(
            fields
                .get("альтернативные названия")
                .into_iter()
                .flat_map(|s| aliases(s)),
        ),
    ) {
        return None;
    }
    let released = fields
        .get("даты выпуска")
        .and_then(|s| year(s))
        .or_else(|| year(&field(root, "time.article-time--published")))?;
    if released != q.year {
        return None;
    }
    let voices = words(fields.get("роли озвучивали")?);
    if matches!(voices.as_str(), "" | "нет" | "отсутствует")
        || SUBTITLES.is_match(&voices)
        || SUBTITLE_ONLY.is_match(&words(&visible(content)))
    {
        return None;
    }
    let span = span(fields.get("тип")?, &title, &subtitle, q)?;
    let mut seen = HashSet::new();
    let mut torrents = Vec::new();
    let mut text_budget = 1 << 20;
    for anchor in content.select(&Selector::parse("a[href]").unwrap()) {
        let href = anchor.attr("href")?;
        if !MEDIA_PATH.is_match(href) || !seen.insert(href) {
            continue;
        }
        let context = anchor
            .ancestors()
            .filter_map(ElementRef::wrap)
            .take_while(|node| node.id() != content.id())
            .find(|node| node.value().name() == "li")
            .or_else(|| anchor.parent().and_then(ElementRef::wrap))
            .unwrap_or(anchor);
        let text = visible(context);
        // Several anchors may share a large parent. Bound retained text, too.
        if text.len() > text_budget {
            break;
        }
        text_budget -= text.len();
        torrents.push((href.to_owned(), text));
    }
    torrents.sort_by_cached_key(|(_, text)| match media_format(text).0 {
        1080 => 0,
        2160 => 1,
        720 => 2,
        _ => 3,
    });
    torrents.truncate(MAX_TORRENTS);
    Some(Page { span, torrents })
}

// Hash the original bytes of "info". Re-encoding a dictionary changes the
// swarm ID if its keys arrived in a different order.
fn public_info(data: &[u8]) -> Result<Option<&[u8]>, ()> {
    let mut input = data.strip_prefix(b"d").ok_or(())?;
    let mut budget = 200_000;
    let mut info = None;
    while !input.starts_with(b"e") {
        let key = bencode::parse(&mut input, 1, &mut budget)
            .and_then(|v| v.bytes())
            .ok_or(())?;
        let raw = input;
        let value = bencode::parse(&mut input, 1, &mut budget).ok_or(())?;
        if key == b"info" {
            if info.is_some() {
                return Err(());
            }
            let bencode::Value::Dict(fields) = value else {
                return Err(());
            };
            if fields
                .iter()
                .any(|(key, value)| *key == b"private" && !matches!(value, bencode::Value::Int(0)))
            {
                return Ok(None);
            }
            info = Some(&raw[..raw.len() - input.len()]);
        }
    }
    if input != b"e" || info.is_none() {
        return Err(());
    }
    Ok(info)
}

fn row_format(text: &str, paths: &[String]) -> (i32, String) {
    let (height, codec) = media_format(text);
    if height > 0 && !codec.is_empty() {
        return (height, codec);
    }
    let mut sample = text.to_owned();
    for path in paths.iter().take(4) {
        if sample.len() + path.len() > 8192 {
            break;
        }
        sample.push(' ');
        sample.push_str(path);
    }
    let (other_height, other_codec) = media_format(&sample);
    (
        if height == 0 { other_height } else { height },
        if codec.is_empty() { other_codec } else { codec },
    )
}

fn release(data: &[u8], text: &str, span: [i32; 4], q: &Query) -> Result<Option<Release>, ()> {
    let Some(info) = public_info(data)? else {
        return Ok(None);
    };
    let files = metadata::parse(info).ok_or(())?;
    if files.size == 0
        || files.paths.len() > 4096
        || files.paths.iter().any(|path| {
            path.len() > 4096
                || path.contains('\0')
                || path
                    .split(['/', '\\'])
                    .any(|part| matches!(part, "" | "." | ".."))
        })
    {
        return Err(());
    }
    let key = format!("{:x}", Sha1::digest(info));
    let (height, codec) = row_format(text, &files.paths);
    let row = Release {
        id: release_id(&key, q),
        key,
        span,
        title: q.title.clone(),
        provider: "SENU".into(),
        audio: "Русская озвучка".into(),
        studios: vec!["SENU".into()],
        height,
        codec,
        seeds: -1,
        bytes: files.size.try_into().map_err(|_| ())?,
        ..Default::default()
    };
    Ok(select(&files.paths, &files.sizes, q, &row)
        .is_ok()
        .then_some(row))
}

async fn lookup(client: &Client, origin: &str, q: &Query) -> Result<Vec<Release>, ()> {
    let entries = index(client, origin).await?;
    let names = Titles::new(q);
    let mut rows = Vec::new();
    let mut failed = false;
    for path in candidates(origin, &entries, &names, q.year) {
        let Ok(body) = fetch(client, format!("{origin}{path}"), "text/html", 1 << 20).await else {
            failed = true;
            continue;
        };
        let Some(page) = page(&String::from_utf8_lossy(&body), q, &names) else {
            continue;
        };
        for (link, text) in page.torrents {
            let item = fetch(
                client,
                format!("{origin}{link}"),
                "application/x-bittorrent",
                4 << 20,
            )
            .await
            .and_then(|bytes| release(&bytes, &text, page.span, q));
            match item {
                Ok(Some(row)) => rows.push(row),
                Ok(None) => {}
                Err(()) => failed = true,
            }
        }
    }
    if failed && rows.is_empty() {
        return Err(());
    }
    rows.sort_by(|a, b| compare(a, b, q.chiq));
    let mut seen = HashSet::new();
    rows.retain(|row| seen.insert(row.key.clone()));
    Ok(rows)
}

pub(super) async fn search(client: &Client, q: &Query) -> Result<Vec<Release>, ()> {
    tokio::time::timeout(Duration::from_secs(5), lookup(client, ORIGIN, q))
        .await
        .map_err(|_| ())?
}

#[cfg(test)]
mod tests {
    use super::*;
    fn query() -> Query {
        Query {
            title: "Человек-бензопила".into(),
            original: "Chainsaw Man".into(),
            season: 1,
            episode: 2,
            year: 2022,
            anime: true,
            ..Default::default()
        }
    }

    fn detail() -> String {
        r#"<h2 class="article-title">Человек-бензопила [ТВ]</h2>
          <h3 class="article-subtitle">Chainsaw Man</h3>
          <section class="article-content">
          <ul><li><strong>Тип</strong>: <code>Сериал, 12 эп., ~24 мин.</code></li>
          <li><strong>Даты выпуска:</strong> <code>с 12.10.2022</code></li>
          <li><strong>Роли озвучивали</strong> <code>Amutyan, Absurd</code></li></ul>
          <ul><li><a href="/media/1.torrent">Chainsaw Man</a> [720p]</li>
          <li><a href="/media/2.torrent">Chainsaw Man</a> [AVC 1080p]</li>
          <li><a href="/media/2.torrent">Duplicate</a></li>
          <li><a href="/media/../file.torrent">Traversal</a></li>
          <li><a href="https://example.invalid/media/3.torrent">Other host</a></li>
          </ul></section>"#
            .to_owned()
    }

    #[test]
    fn archive_limits_links_and_prefers_exact_year() {
        for link in [
            "https://senu.pro.invalid/p/4/",
            "//senu.pro/p/1/",
            "http://senu.pro/p/2/",
            "/p/123/?q=x",
            "https://senu.pro@invalid/p/2/",
            "/p/2/../1/",
            "/p/%2e%2e/",
            "https://senu.pro:444/p/2/",
            "/p/2/#other",
            "/p/a/b/",
        ] {
            assert!(page_path(ORIGIN, link).is_none(), "{link}");
        }
        let entries = (1..=6)
            .map(|id| Entry {
                title: "Человек-бензопила [ТВ]".into(),
                content: "Chainsaw Man\nОписание".into(),
                date: if id == 6 {
                    "2022-10-12".into()
                } else {
                    "2001-01-01".into()
                },
                permalink: format!("{ORIGIN}/p/{id}/"),
            })
            .collect::<Vec<_>>();
        let mut q = query();
        assert_eq!(
            candidates(ORIGIN, &entries, &Titles::new(&q), 2022),
            vec!["/p/6/", "/p/1/", "/p/2/", "/p/3/"]
        );
        q.original = "Chainsaw Man 2".into();
        assert!(candidates(ORIGIN, &entries, &Titles::new(&q), 2022).is_empty());
    }

    #[test]
    fn page_requires_voice_year_season_episode_and_both_titles() {
        let q = query();
        let html = detail();
        let found = page(&html, &q, &Titles::new(&q)).unwrap();
        assert_eq!(found.span, [1, 1, 1, 12]);
        assert_eq!(found.torrents.len(), 2);
        assert_eq!(found.torrents[0].0, "/media/2.torrent");
        assert_eq!(media_format(&found.torrents[0].1), (1080, "H.264".into()));
        for invalid in [
            html.replace("Amutyan, Absurd", "Нет"),
            html.replace("Amutyan, Absurd", "Субтитры"),
            html.replace("</section>", "Только переведённые субтитры</section>"),
            html.replace("2022", "2020"),
            html.replace("12 эп.", "1 эп."),
            html.replace("[ТВ]", "[ТВ-2]"),
            html.replace("Сериал", "Фильм"),
            html.replace("Chainsaw Man", "Different title"),
        ] {
            assert!(page(&invalid, &q, &Titles::new(&q)).is_none(), "{invalid}");
        }
        assert_eq!(seasons("второй сезон", ""), BTreeSet::from([2]));
        assert_eq!(seasons("Сезон 4", ""), BTreeSet::from([4]));
        assert_eq!(seasons("Тест [ТВ, ТВ-2]", ""), BTreeSet::from([1, 2]));
        assert_eq!(
            span("Сериал, 12 эп. + OVA + 12 эп.", "Фильм", "", &q),
            Some([1, 1, 1, 24])
        );
    }

    fn torrent_info(file: &str) -> String {
        format!("d6:lengthi12582912e4:name{}:{}12:piece lengthi16777216e6:pieces20:12345678901234567890e",file.len(),file)
    }

    #[test]
    fn torrent_extracts_only_info_and_rejects_private_or_invalid() {
        let q = query();
        let info = torrent_info("Chainsaw_Man_-_[02]_[Absurd_&_Amutyan]_[10bit]_[AAC].mkv");
        let body = format!("d8:announce7:ignored4:info{info}e");
        assert_eq!(public_info(body.as_bytes()), Ok(Some(info.as_bytes())));
        let row = release(body.as_bytes(), "[AVC 1080p]", [1, 1, 1, 12], &q)
            .unwrap()
            .unwrap();
        assert_eq!(row.key, format!("{:x}", Sha1::digest(info.as_bytes())));
        assert_eq!(row.bytes, 12582912);
        assert_eq!(row.id, release_id(&row.key, &q));
        assert_eq!(row.studios, ["SENU"]);
        assert_eq!(row.seeds, -1);
        assert!(!serde_json::to_string(&row).unwrap().contains("ignored"));
        let private = body.replace("6:pieces", "7:privatei1e6:pieces");
        assert_eq!(public_info(private.as_bytes()), Ok(None));
        let unsafe_path = format!("d4:info{}e", torrent_info("../movie.mkv"));
        assert!(release(unsafe_path.as_bytes(), "", [0; 4], &q).is_err());
        for malformed in ["", "d4:infoi4ee", "d4:infode4:infodee", "de", "d4:infodeex"] {
            assert!(public_info(malformed.as_bytes()).is_err());
        }
    }

    #[test]
    fn movie_keeps_64_bit_length_and_resolution_from_filename() {
        let q = Query {
            title: "Твоё имя".into(),
            original: "Your Name".into(),
            year: 2016,
            anime: true,
            ..Default::default()
        };
        let filename = "Kim_ no_Na_wa_[Onibaku_&_Ko]_[BDRip_720p_10bit]_[Vorbis].mkv";
        let info = torrent_info(filename)
            .replace("12582912", "3650598443")
            .replace(
                "20:12345678901234567890",
                &format!("4360:{}", "x".repeat(4360)),
            );
        let movie = format!("d4:info{info}e");
        let row = release(movie.as_bytes(), "", [0; 4], &q).unwrap().unwrap();
        assert_eq!(row.height, 720);
        assert_eq!(row.codec, "");
        assert_eq!(row.bytes, 3650598443);
    }

    #[tokio::test]
    async fn lookup_caches_only_index_and_refuses_redirects() {
        use axum::{response::Redirect, routing::get, Router};
        use std::sync::atomic::{AtomicUsize, Ordering};
        let reads = Arc::new(AtomicUsize::new(0));
        let hits = Arc::new(AtomicUsize::new(0));
        let read_count = reads.clone();
        let hit_count = hits.clone();
        let routes = Router::new()
            .route("/search/index.json",get(move ||async move {
                read_count.fetch_add(1,Ordering::Relaxed);
                r#"[{"title":"Человек-бензопила","content":"Chainsaw Man","date":"2022-10-12","permalink":"/p/1/"}]"#
            }))
            .route("/p/1/",get(||async {detail()}))
            .route("/media/1.torrent",get(||async {Redirect::temporary("/elsewhere")}))
            .route("/media/2.torrent",get(||async {
                format!("d4:info{}e",torrent_info("Chainsaw_Man_-_[02]_[10bit].mkv"))
            }))
            .route("/elsewhere",get(move ||async move {
                hit_count.fetch_add(1,Ordering::Relaxed);
                "redirected"
            }));
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let origin = format!("http://{}", listener.local_addr().unwrap());
        let task = tokio::spawn(async move { axum::serve(listener, routes).await.unwrap() });
        let client = Client::builder()
            .no_proxy()
            .redirect(reqwest::redirect::Policy::none())
            .timeout(Duration::from_secs(3))
            .build()
            .unwrap();
        for _ in 0..2 {
            let rows = lookup(&client, &origin, &query()).await.unwrap();
            assert_eq!(rows.len(), 1);
            assert_eq!(rows[0].height, 1080);
            assert_eq!(rows[0].span, [1, 1, 1, 12]);
        }
        assert_eq!(reads.load(Ordering::Relaxed), 1);
        assert_eq!(hits.load(Ordering::Relaxed), 0);
        INDEXES.lock().unwrap().get_mut(&origin).unwrap().expires = Instant::now();
        index(&client, &origin).await.unwrap();
        assert_eq!(reads.load(Ordering::Relaxed), 2);
        task.abort();
    }
}
