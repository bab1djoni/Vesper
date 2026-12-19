use super::{magnet_hash, mirrors, read_body, Client, Query, Raw, Release};
use encoding_rs::WINDOWS_1251;
use percent_encoding::percent_decode_str;
use scraper::{ElementRef, Html, Selector};
use std::time::Duration;
use tokio::time::{timeout, timeout_at, Instant};

#[derive(Clone, Copy)]
pub(super) struct Site {
    pub name: &'static str,
    pub origin: &'static str,
}

pub(super) const SITES: [Site; 3] = [
    Site {
        name: "RuTor",
        origin: "https://rutor.info",
    },
    Site {
        name: "MegaPeer",
        origin: "https://megapeer.vip",
    },
    Site {
        name: "The Pirate Bay",
        origin: "https://thepiratebay10.xyz",
    },
];

pattern!(
    RELEASE_PATH,
    r"^/torrent/[0-9]{1,14}(/[\p{L}\p{N}_.~-]+)?/?$"
);
pattern!(SIZE_TEXT, r"(?i)^(\d+(?:[.,]\d+)?)\s*([kmgt])i?b$");
pattern!(
    AUDIO_LINE,
    r"(?i)^(?:перевод|аудио(?:дорожка)?|звук|озвучка|audio(?: track)?|spoken language(?:s|\(s\))?)\s*(?:#?\d+)?\s*:\s*(.+)$"
);

fn visible(element: ElementRef<'_>) -> String {
    let mut text = String::new();
    for child in element.descendants() {
        if let Some(value) = child.value().as_text() {
            if child
                .parent()
                .and_then(|p| p.value().as_element())
                .is_some_and(|p| matches!(p.name(), "script" | "style"))
            {
                continue;
            }
            text.push_str(value);
            text.push(' ');
        } else if child
            .value()
            .as_element()
            .is_some_and(|e| matches!(e.name(), "br" | "p" | "div" | "tr" | "li"))
        {
            text.push('\n');
        }
    }
    text.trim().into()
}
fn compact(text: &str) -> String {
    text.split_whitespace().collect::<Vec<_>>().join(" ")
}
fn size(text: &str) -> Option<f64> {
    let s = compact(text);
    let m = SIZE_TEXT.captures(&s)?;
    let value = m[1].replace(',', ".").parse::<f64>().ok()?;
    let power = "kmgt".find(&m[2].to_ascii_lowercase())? + 1;
    Some(value * (1u64 << (10 * power)) as f64)
}
pub(super) struct Listing {
    raw: Raw,
    page: String,
}

impl Site {
    fn search_url(self, q: &Query) -> Result<String, ()> {
        let escape = |text: &str| {
            url::form_urlencoded::byte_serialize(text.as_bytes())
                .collect::<String>()
                .replace('+', "%20")
        };
        Ok(match self.name {
            "RuTor" => format!("{}/search/0/0/100/0/{}", self.origin, escape(&q.title)),
            "MegaPeer" => {
                let (encoded, _, error) = WINDOWS_1251.encode(&q.title);
                let bytes = if error {
                    q.original.as_bytes()
                } else {
                    encoded.as_ref()
                };
                if bytes.is_empty() {
                    return Err(());
                }
                let term = url::form_urlencoded::byte_serialize(bytes).collect::<String>();
                format!("{}/browse.php?search={term}", self.origin)
            }
            "The Pirate Bay" => format!("{}/search/{}/0/99/0", self.origin, escape(q.term())),
            _ => return Err(()),
        })
    }

    fn detail_url(self, href: &str) -> Option<String> {
        // Validate the decoded path before URL normalization can hide dot segments.
        let path = href.strip_prefix(self.origin).unwrap_or(href);
        let path = percent_decode_str(path).decode_utf8().ok()?;
        if path.len() > 1024 || path.contains("/.") || !RELEASE_PATH.is_match(&path) {
            return None;
        }
        Some(format!("{}{path}", self.origin))
    }

    async fn page(self, client: &Client, uri: &str) -> Result<Html, ()> {
        let response = client
            .get(uri)
            .header("Accept", "text/html")
            .send()
            .await
            .map_err(|_| ())?;
        if response.status() != 200 && !(self.name == "MegaPeer" && response.status() == 404) {
            return Err(());
        }
        let data = read_body(response, 1 << 20).await?;
        let text = if self.name == "MegaPeer" {
            WINDOWS_1251.decode(&data).0
        } else {
            String::from_utf8_lossy(&data)
        };
        Ok(Html::parse_document(&text))
    }

    fn parse_row(self, tr: ElementRef<'_>) -> Option<Listing> {
        let mut raw = Raw {
            tracker: self.name.into(),
            ..Default::default()
        };
        let mut page = None;
        let mut cells = Vec::new();
        for element in tr.descendants().filter_map(ElementRef::wrap) {
            match element.value().name() {
                "a" => {
                    let href = element.attr("href").unwrap_or_default();
                    if href.starts_with("magnet:?") {
                        raw.magnet_uri = href.into()
                    } else if page.is_none() {
                        if let Some(url) = self.detail_url(href) {
                            raw.title = compact(&visible(element));
                            page = Some(url);
                        }
                    }
                }
                "td" if element.parent().is_some_and(|p| p.id() == tr.id()) => {
                    let text = visible(element);
                    if let Some(bytes) = size(&text) {
                        raw.size = bytes;
                    }
                    cells.push(text);
                }
                "font" | "span"
                    if element.attr("class") == Some("green")
                        || element.attr("color") == Some("#008000") =>
                {
                    if let Ok(n) = visible(element).parse() {
                        raw.seeders = Some(n)
                    }
                }
                _ => {}
            }
        }
        if self.name == "The Pirate Bay" && cells.len() > 2 {
            if let Ok(n) = cells[cells.len() - 2].parse() {
                raw.seeders = Some(n)
            }
        }
        Some(Listing { raw, page: page? })
    }

    fn listings(self, doc: &Html, q: &Query) -> Result<Vec<Listing>, ()> {
        let tables = Selector::parse("#index, #searchResult").unwrap();
        if let Some(table) = doc.select(&tables).next() {
            let tr = Selector::parse("tr").unwrap();
            return Ok(table
                .select(&tr)
                .filter_map(|row| self.parse_row(row))
                .filter(|r| r.raw.title.len() <= 4096 && r.raw.matches_title(q).is_some())
                .take(100)
                .collect());
        }
        let message = visible(doc.root_element()).to_lowercase();
        if ["ничего не найдено", "no hits", "поиск не дал результатов"]
            .iter()
            .any(|s| message.contains(s))
        {
            Ok(vec![])
        } else {
            Err(())
        }
    }

    fn details(self, doc: &Html, mut raw: Raw) -> Option<Raw> {
        for element in doc
            .root_element()
            .descendants()
            .filter_map(ElementRef::wrap)
        {
            if element.attr("id") == Some("index") {
                break;
            }
            let href = element.attr("href").unwrap_or_default();
            if element.value().name() == "a" && href.starts_with("magnet:?") {
                let hash = magnet_hash(href, None)?;
                if !raw.magnet_uri.is_empty() && raw.hash()? != hash {
                    return None;
                }
                raw.info_hash = hash;
                break;
            }
        }
        raw.hash()?;
        let selector = if self.name == "The Pirate Bay" {
            "#descr,#details,pre"
        } else {
            "#descr,#details"
        };
        if let Some(el) = doc.select(&Selector::parse(selector).unwrap()).next() {
            for line in visible(el).lines() {
                let text = compact(line);
                if let Some(m) = AUDIO_LINE.captures(&text) {
                    if m[1].len() <= 512 {
                        raw.description.push_str(&format!("Audio: {}\n", &m[1]))
                    }
                }
            }
        }
        Some(raw)
    }

    pub(super) async fn fetch(self, client: &Client, q: &Query) -> Result<Vec<Listing>, ()> {
        let doc = self.page(client, &self.search_url(q)?).await?;
        self.listings(&doc, q)
    }

    pub(super) async fn find(self, client: &Client, q: &Query) -> Result<Vec<Release>, ()> {
        let budget = Duration::from_secs(if q.anime { 4 } else { 8 });
        let deadline = Instant::now() + budget;
        let (site, rows) = timeout(budget, mirrors::search(self, client, q, budget))
            .await
            .map_err(|_| ())??;
        let mut results = vec![];
        let mut pending = vec![];
        for row in rows {
            if let Some(result) = row.raw.matched(q) {
                results.push(result)
            } else {
                pending.push(row)
            }
        }
        pending.sort_by_key(|r| std::cmp::Reverse(r.raw.seeders.unwrap_or(-1)));
        let mut failed = false;
        for row in pending.into_iter().take(2) {
            match timeout_at(deadline, site.page(client, &row.page)).await {
                Ok(Ok(doc)) => {
                    if let Some(result) = site.details(&doc, row.raw).and_then(|r| r.matched(q)) {
                        results.push(result)
                    }
                }
                _ => failed = true,
            }
        }
        if failed && results.is_empty() {
            Err(())
        } else {
            Ok(results)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn confined_links() {
        for site in SITES {
            let url = format!("{}/torrent/123/a-test", site.origin);
            assert_eq!(site.detail_url(&url), Some(url));
            for link in [
                "//host/torrent/2",
                "https://host/torrent/2",
                "/torrent/2/../x",
                "/torrent/2/%2E%2e",
                "/torrent/2?x=3",
                "/download/2",
                "magnet:?xt=bogus",
                "/torrent/2#tab",
            ] {
                assert!(site.detail_url(link).is_none());
            }
        }
    }
    #[test]
    fn search_pages() {
        let q = Query {
            title: "Круг".into(),
            original: "Circle".into(),
            year: 2022,
            ..Default::default()
        };
        assert!(SITES[1]
            .search_url(&q)
            .unwrap()
            .ends_with("search=%CA%F0%F3%E3"));
        for site in SITES {
            let magnet = r#"<a href="magnet:?xt=urn:btih:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb&amp;tr=not-used">M</a>"#;
            let (title, count) = match site.name {
                "MegaPeer" => (
                    "Круг (2022) 1080p",
                    r##"<td><font color="#008000">8</font></td>"##,
                ),
                "The Pirate Bay" => ("Circle.2022.1080p.RUS.DUB", "<td>8</td><td>11</td>"),
                _ => (
                    "Круг (2022) 1080p",
                    r#"<td><span class="green">&nbsp;8</span></td>"#,
                ),
            };
            let doc = Html::parse_document(&format!(
                r#"<div id="index"><table><tr><td><a href="/torrent/5/item">{title}</a></td><td>1.5&nbsp;GiB</td>{count}</tr>
                <tr><td><a href="/torrent/7/year">Круг (2021) 720p</a></td></tr></table></div>"#
            ));
            let mut rows = site.listings(&doc, &q).unwrap();
            assert_eq!(rows.len(), 1);
            let detail = Html::parse_document(&format!(
                r#"{magnet}<div id="descr">Аудио #1: Русский дубляж<br>Субтитры: English</div>"#
            ));
            let hit = site
                .details(&detail, rows.remove(0).raw)
                .unwrap()
                .matched(&q)
                .unwrap();
            assert_eq!(
                (
                    hit.audio.as_str(),
                    hit.seeds,
                    hit.height,
                    hit.bytes,
                    hit.provider.as_str()
                ),
                ("Русский дубляж", 8, 1080, 1536 << 20, site.name)
            );
        }
    }
}
