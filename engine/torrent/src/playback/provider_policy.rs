//! Selection rules shared by the process engine, JNI and desktop clients.
use serde_json::{json, Value};

pub const DIRECT: &[(&str, u64)] = &[
    ("rutube", 18),
    ("ok", 10),
    ("mosfilm", 15),
    ("archive", 12),
    ("commons", 10),
    ("mobile", 5),
];
pub const ANIME: &[&str] = &[
    "aniliberty",
    "animego",
    "animevost",
    "tsm",
    "animedia",
    "sameband",
    "anidub",
];
pub const REQUEST_SECONDS: u64 = 30;
pub const LIBERTY_SECONDS: u64 = 14;

#[derive(Clone, Copy)]
pub enum CatalogKind {
    Listing,
    Detail,
    Api,
    Feed,
}
impl CatalogKind {
    pub fn limits(self) -> (u64, u64, usize) {
        use CatalogKind::*;
        match self {
            Listing => (1800, 5, 2 << 20),
            Detail => (43200, 4, 1 << 20),
            Api => (600, 5, 4 << 20),
            Feed => (1800, 6, 4 << 20),
        }
    }
}

pub const PAGE_TTL: u64 = 600;
pub const SEARCH_TTL: u64 = 300;
pub const STALE_PAGE: u64 = 30 * 86400;
pub const STALE_RAW: u64 = 7 * 86400;
pub const SHIKI_DELAY_MS: u64 = 160;
pub const CONNECT_SECONDS: u64 = 4;
pub const IMAGE_SECONDS: u64 = 4;

pub fn catalog() -> Value {
    use CatalogKind::*;
    let limits = |kind: CatalogKind| {
        let (ttl, seconds, bytes) = kind.limits();
        json!({"ttl":ttl,"seconds":seconds,"bytes":bytes})
    };
    json!({
        "origin":crate::endpoints::ZONA,"player":crate::endpoints::PLAYER,
        "tv":{"pageMs":480000,"spacingMs":700,
              "creditConnectMs":2200,"creditReadMs":3000,"positiveSeconds":2400,
              "negativeSeconds":480,"deadlineSeconds":12,"maxErrors":3,"previewRows":8,
              "pageLimit":12,"detailsLimit":32,"creditsLimit":512},
        "aheadScreens":5,"page":PAGE_TTL,"search":SEARCH_TTL,"stalePage":STALE_PAGE,"staleRaw":STALE_RAW,
        "shikiDelayMs":SHIKI_DELAY_MS,"connect":CONNECT_SECONDS,"image":IMAGE_SECONDS,
        "Listing":limits(Listing),"Detail":limits(Detail),"Api":limits(Api),"Feed":limits(Feed)
    })
}

pub fn supports(name: &str, title: &str, year: i32, series: bool, tv: bool) -> bool {
    if title.trim().is_empty() || title.encode_utf16().count() > 250 {
        return false;
    }
    match name {
        "rutube" | "ok" => !tv || series || year > 0,
        "mosfilm" => {
            !series && year >= 1924 && title.chars().any(|c| matches!(c, 'А'..='я' | 'ё' | 'Ё'))
        }
        "archive" | "commons" => !series && year > 0,
        "mobile" => year > 0,
        _ => false,
    }
}
pub fn anime(name: &str, series: bool, season: i32, declared: Option<i32>) -> bool {
    match name {
        "animego" | "animevost" => !declared.is_some_and(|s| s > 0 && season > 0 && s != season),
        "tsm" => {
            series && declared.is_none_or(|s| (0..=99).contains(&s) && (s <= 1 || s == season))
        }
        "sameband" | "animedia" => series,
        "aniliberty" | "anidub" => true,
        _ => false,
    }
}
pub fn stream_ttl(name: &str) -> u64 {
    match name {
        "animedia" | "anidub" => 45,
        _ if ANIME.contains(&name) => 120,
        _ => 300,
    }
}

pub fn policy(v: &Value) -> Value {
    let name = v["provider"].as_str().unwrap_or("");
    let series = v["series"] == true;
    let tv = v["tv"] == true;
    let seconds =
        DIRECT
            .iter()
            .find(|p| p.0 == name)
            .map(|p| p.1)
            .unwrap_or(if name == "aniliberty" {
                LIBERTY_SECONDS
            } else {
                REQUEST_SECONDS
            });
    let ttl = stream_ttl(name);
    let allowed = if ANIME.contains(&name) {
        anime(
            name,
            series,
            v["season"].as_i64().unwrap_or_default() as i32,
            v["declared"].as_i64().map(|s| s as i32),
        )
    } else {
        supports(
            name,
            v["title"].as_str().unwrap_or(""),
            v["year"].as_i64().unwrap_or_default() as i32,
            series,
            tv,
        )
    };
    json!({"anime":ANIME.contains(&name),"allowed":allowed,"seconds":seconds,"ttl":ttl,"exchange":REQUEST_SECONDS+2,
           "fallback":name=="animevost" && matches!(v["status"].as_i64(),Some(404|410))})
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn platforms() {
        assert!(!supports("rutube", "Film", 0, false, true));
        assert!(supports("rutube", "Film", 0, false, false));
        assert!(supports("ok", "Film", 0, true, true));
        assert!(supports("mosfilm", "Ёж", 1924, false, true));
        assert!(!supports("mosfilm", "Ёж", 1924, true, false));
        assert!(!anime("tsm", true, 1, Some(2)));
        assert!(!anime("animedia", false, 0, None));
        assert!(anime("anidub", false, 0, None));
    }
}
