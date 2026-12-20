//! Parse one catalog document without starting the network runtime. Only
//! metadata crosses back to the client, never tracker links or magnet URIs.
use serde::{Deserialize, Serialize};
use serde_json::{value::RawValue, Value};
use std::collections::HashSet;
use std::io::{self, Read, Write};

pub(super) const MAX_BYTES: usize = 4 << 20;
const MAX_ROWS: usize = 3000;

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct Item {
    id: u32,
    title: String,
    series: bool,
    year: u32,
    rating: f64,
    fresh_ticks: i64,
    genre_ids: Vec<u32>,
    countries: Vec<String>,
}

#[derive(Deserialize)]
struct Feed<'a> {
    #[serde(borrow, deserialize_with = "first_rows")]
    items: Vec<&'a RawValue>,
}

// Borrow each row from the input. Avoid a full JSON tree for a 4 MiB feed
// and keep only the first 3000 references even in an array of tiny values.
fn first_rows<'de, D: serde::Deserializer<'de>>(d: D) -> Result<Vec<&'de RawValue>, D::Error> {
    struct Rows;
    impl<'de> serde::de::Visitor<'de> for Rows {
        type Value = Vec<&'de RawValue>;
        fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
            f.write_str("release feed items")
        }
        fn visit_seq<A: serde::de::SeqAccess<'de>>(
            self,
            mut seq: A,
        ) -> Result<Self::Value, A::Error> {
            let mut rows = Vec::new();
            while let Some(row) = seq.next_element::<&RawValue>()? {
                if rows.len() < MAX_ROWS {
                    rows.push(row);
                }
            }
            Ok(rows)
        }
    }
    d.deserialize_seq(Rows)
}

fn number(value: &Value) -> Option<u32> {
    if let Some(text) = value.as_str() {
        return text.trim().parse().ok();
    }
    value.as_u64()?.try_into().ok()
}

fn title(value: &str) -> String {
    let decoded;
    let text = if value.contains('&') {
        // Treat literal angle brackets as title text, not markup.
        decoded = scraper::Html::parse_fragment(&value.replace('<', "&lt;"))
            .root_element()
            .text()
            .collect::<String>();
        &decoded
    } else {
        value
    };
    text.split(|c: char| c.is_whitespace() || c.is_control())
        .filter(|s| !s.is_empty())
        .collect::<Vec<_>>()
        .join(" ")
}

fn release_year(text: &str) -> Option<u32> {
    let text = text.trim_end();
    let (prefix, year) = text.split_at_checked(text.len().checked_sub(4)?)?;
    if prefix.ends_with(|c: char| c.is_ascii_digit()) {
        return None;
    }
    year.parse()
        .ok()
        .filter(|year| (1900..=2099).contains(year))
}

// Midnight in .NET ticks, used by the desktop clients when merging feeds.
fn date_ticks(text: &str) -> Option<i64> {
    let text = text.trim();
    let (year, month, day) = if let Some((day, rest)) = text.split_once('.') {
        let (month, year) = rest.split_once('.')?;
        (year, month, day)
    } else {
        let (year, rest) = text.split_once('-')?;
        let (month, day) = rest.split_once('-')?;
        if month.len() != 2 || day.len() != 2 {
            return None;
        }
        (year, month, day)
    };
    if year.len() != 4
        || month.len() > 2
        || day.len() > 2
        || ![year, month, day]
            .iter()
            .all(|s| s.bytes().all(|b| b.is_ascii_digit()))
    {
        return None;
    }
    let y: i64 = year.parse().ok()?;
    let m: usize = month.parse().ok()?;
    let d: i64 = day.parse().ok()?;
    let leap = y % 4 == 0 && (y % 100 != 0 || y % 400 == 0);
    let lengths = [
        31,
        if leap { 29 } else { 28 },
        31,
        30,
        31,
        30,
        31,
        31,
        30,
        31,
        30,
        31,
    ];
    if y == 0 || !(1..=12).contains(&m) || !(1..=lengths[m - 1]).contains(&d) {
        return None;
    }
    let n = y - 1;
    let days = n * 365 + n / 4 - n / 100 + n / 400 + lengths[..m - 1].iter().sum::<i64>() + d - 1;
    Some(days * 864_000_000_000)
}

fn item(row: &Value, filter: Option<bool>) -> Option<Item> {
    let series = match row["media_type"].as_str()? {
        "movie" => false,
        "tv" => true,
        _ => return None,
    };
    if filter.is_some_and(|wanted| wanted != series) {
        return None;
    }
    let id = number(&row["id"]).filter(|id| (1..=999_999_999).contains(id))?;
    let date = row["release_date"].as_str()?;
    let year = release_year(date)?;
    let (title, first) = row["torrent"]
        .as_array()?
        .iter()
        .take(40)
        .find_map(|release| {
            let name = title(release["name"].as_str()?);
            (!name.is_empty()).then_some((name, release))
        })?;
    if title.encode_utf16().count() > 180
        || title.contains("://")
        || title.to_ascii_lowercase().contains("magnet:")
    {
        return None;
    }
    let fresh_ticks = first["date"]
        .as_str()
        .and_then(date_ticks)
        .or_else(|| date_ticks(date))
        .unwrap_or_default();
    let vote = &row["vote_average"];
    let rating = vote
        .as_f64()
        .or_else(|| vote.as_str()?.trim().parse().ok())
        .filter(|r| r.is_finite())
        .unwrap_or_default()
        .clamp(0.0, 10.0);
    let genre_ids = row["genre_ids"]
        .as_array()
        .into_iter()
        .flatten()
        .take(10)
        .filter_map(number)
        .filter(|n| (1..=i32::MAX as u32).contains(n))
        .collect();
    let countries = row["countries"]
        .as_array()
        .into_iter()
        .flatten()
        .take(12)
        .filter_map(Value::as_str)
        .filter(|s| s.len() == 2 && s.bytes().all(|c| c.is_ascii_uppercase()))
        .map(str::to_owned)
        .collect();
    Some(Item {
        id,
        title,
        series,
        year,
        rating,
        fresh_ticks,
        genre_ids,
        countries,
    })
}

fn parse(data: &[u8], filter: Option<bool>) -> io::Result<Vec<Item>> {
    if data.len() > MAX_BYTES || data.trim_ascii_start().first() != Some(&b'{') {
        return Err(io::ErrorKind::InvalidData.into());
    }
    let feed: Feed = serde_json::from_slice(data)?;
    let mut seen = HashSet::new();
    let mut items = Vec::new();
    for raw in &feed.items {
        if raw.get().len() > 128 << 10 {
            continue;
        }
        let Ok(row) = serde_json::from_str::<Value>(raw.get()) else {
            continue;
        };
        if let Some(entry) = item(&row, filter) {
            if seen.insert((entry.series, entry.id)) {
                items.push(entry);
            }
        }
    }
    if items.is_empty() && !feed.items.is_empty() {
        return Err(io::ErrorKind::InvalidData.into());
    }
    items.sort_by_key(|row| std::cmp::Reverse(row.fresh_ticks));
    Ok(items)
}

pub fn run(series: Option<bool>) -> io::Result<()> {
    let mut data = Vec::new();
    io::stdin()
        .lock()
        .take((MAX_BYTES + 1) as u64)
        .read_to_end(&mut data)?;
    let output = reply(data, series)?;
    io::stdout().lock().write_all(&output)
}

// Some endpoints serve a gzip file without Content-Encoding. Apply the
// size cap to both the wire representation and the decoded document.
pub(super) fn unpack(data: Vec<u8>, limit: usize) -> io::Result<Vec<u8>> {
    if data.len() > limit {
        return Err(io::ErrorKind::InvalidData.into());
    }
    if !data.starts_with(&[0x1f, 0x8b]) {
        return Ok(data);
    }
    let mut plain = Vec::new();
    flate2::read::MultiGzDecoder::new(data.as_slice())
        .take(limit as u64 + 1)
        .read_to_end(&mut plain)?;
    if plain.len() > limit {
        return Err(io::ErrorKind::InvalidData.into());
    }
    Ok(plain)
}

pub(super) fn reply(data: Vec<u8>, series: Option<bool>) -> io::Result<Vec<u8>> {
    let mut data = unpack(data, MAX_BYTES)?;
    let items = parse(&data, series)?;
    data.clear();
    serde_json::to_writer(&mut data, &items)?;
    if data.len() > MAX_BYTES {
        return Err(io::ErrorKind::InvalidData.into());
    }
    Ok(data)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn gzip_is_bounded_and_verified() {
        let mut zip = flate2::write::GzEncoder::new(Vec::new(), flate2::Compression::default());
        let data = [b' '; 4096];
        zip.write_all(&data).unwrap();
        let mut bytes = zip.finish().unwrap();
        assert_eq!(unpack(bytes.clone(), 4096).unwrap(), data);
        assert!(unpack(bytes.clone(), 4095).is_err());
        bytes.pop();
        assert!(unpack(bytes, 4096).is_err());
        assert!(unpack(data.to_vec(), 4095).is_err());
    }
    #[test]
    fn calendar_dates_and_fallback() {
        assert_eq!(date_ticks("01.01.0001"), Some(0));
        assert_eq!(date_ticks("29.02.1900"), None);
        assert_eq!(date_ticks("29.02.2000"), date_ticks("2000-02-29"));
        assert_eq!(date_ticks("1.1.1970"), Some(621355968000000000));
        assert_eq!(date_ticks("2024-04-31"), None);
        assert_eq!(date_ticks("00.00.2025"), None);
        assert_eq!(release_year("20.08.2012  "), Some(2012));
        assert_eq!(release_year("12025"), None);
        let row = serde_json::json!({"id":"5","media_type":"tv","release_date":"1.1.1970",
            "torrent":[{"name":"Film","date":"31.02.2020"}]});
        assert_eq!(item(&row, None).unwrap().fresh_ticks, 621355968000000000);
    }
}
