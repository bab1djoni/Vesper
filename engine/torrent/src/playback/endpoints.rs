//! Request construction shared by desktop workers and the TV JNI adapter.
use percent_encoding::{utf8_percent_encode, NON_ALPHANUMERIC};
use serde::Deserialize;
use serde_json::{json, Value};

pub const SHIKI: &str = "https://shikimori.io";
// The public site can serve an HTML 403 even for anonymous v1 requests.
// Use the official application endpoint for every client.
pub const LIB_IMAGES: &str = "https://api.anilibria.app";
pub const LIB: &str = "https://api.anilibria.app/api/v1";
pub const BACKUP: &str = "https://smotret-anime.org/api";
pub const PLAYER: &str = "https://w1.zona.im";
pub const ZONA: &str = "https://w140.zona.plus";

pub fn escape(s: &str) -> String {
    const SET: &percent_encoding::AsciiSet = &NON_ALPHANUMERIC
        .remove(b'-')
        .remove(b'.')
        .remove(b'_')
        .remove(b'~');
    utf8_percent_encode(s, SET).to_string()
}

pub fn feed(name: &str) -> String {
    format!("https://releases.yourok.ru/releases/{name}.json")
}
pub fn shiki(id: i64) -> String {
    format!("{SHIKI}/api/animes/{id}")
}
pub fn screenshots(id: i64) -> String {
    format!("{}/screenshots", shiki(id))
}
pub fn release_list(ids: &str, fields: &str) -> String {
    format!("{LIB}/anime/releases/list?ids={ids}&include=id,episodes.ordinal,episodes.release_id,{fields}")
}
pub fn previews(id: i64) -> String {
    release_list(&id.to_string(), "episodes.preview")
}
pub fn search(title: &str) -> String {
    format!("{LIB}/app/search/releases?query={}", escape(title))
}
pub fn series(id: i64) -> String {
    format!("series?myAnimeListId={id}&isHentai=0&limit=2")
}
pub fn voices(id: i64, tv: bool) -> String {
    format!(
        "translations?type=voiceRu&seriesId={id}&limit={}",
        if tv { 20 } else { 5 }
    )
}
pub fn zona(tv: bool, title: &str, rules: &str, page: i64) -> String {
    let mut url = if !title.is_empty() {
        format!("{ZONA}/search/{}", escape(title))
    } else {
        format!("{ZONA}/{}", if tv { "tvseries" } else { "movies" })
    };
    url.push_str(rules);
    if page > 1 {
        url.push_str(&format!("?page={page}"));
    }
    url
}

pub fn filters(
    genres: Vec<String>,
    countries: Vec<String>,
    start: i64,
    end: i64,
    rating: i64,
) -> String {
    let mut rules = genres;
    if start == end && (1900..=2100).contains(&start) {
        rules.push(format!("year-{start}"));
    }
    rules.extend(countries);
    if rating > 0 {
        rules.push(format!("rating-{}", rating.min(9)));
    }
    if rules.is_empty() {
        String::new()
    } else {
        format!("/filter/{}", rules.join("/"))
    }
}

#[derive(Deserialize)]
#[serde(tag = "kind", rename_all = "camelCase")]
enum Request {
    Player {
        path: String,
        season: i64,
        episode: i64,
    },
    Anime {
        tv: bool,
        mode: i32,
        index: u32,
        query: Option<String>,
        year: i32,
        current: i32,
    },
    Details {
        id: i64,
    },
    Voices {
        id: i64,
        tv: bool,
    },
    Feed {
        tv: bool,
        year: i32,
    },
    Zona {
        tv: bool,
        title: String,
        rules: String,
        page: i64,
    },
    Filters {
        genres: Vec<String>,
        countries: Vec<String>,
        start: i64,
        end: i64,
        rating: i64,
    },
}

fn anime(tv: bool, mode: i32, index: u32, query: Option<String>, year: i32, current: i32) -> Value {
    let kind = if tv { "tv" } else { "movie" };
    let page = u64::from(index) + 1;
    let latest = query.is_none() && tv && mode == 3;
    let ongoing = tv && mode == 1;
    let mut backup = format!("{BACKUP}/series?isHentai=0&isActive=1");
    let mut exact = year;
    let mut liberty = String::new();
    let primary = if let Some(title) = query.as_deref() {
        if title.encode_utf16().count() > 150 || title.is_empty() && year == 0 {
            return json!({});
        }
        if title.is_empty() {
            liberty=format!("{LIB}/anime/catalog/releases?limit=30&f%5Byears%5D%5Bfrom_year%5D={year}&f%5Byears%5D%5Bto_year%5D={year}");
            format!("{SHIKI}/api/animes?season={year}&order=popularity&limit=40&censored=true")
        } else {
            let q = escape(title);
            backup.push_str(&format!("&query={q}"));
            liberty = search(title);
            let mut url = format!("{SHIKI}/api/animes?search={q}&limit=40&censored=true");
            if year > 0 {
                url.push_str(&format!("&season={year}"));
            }
            url
        }
    } else {
        backup.push_str(&format!("&type={kind}"));
        if ongoing {
            backup.push_str("&isAiring=1");
        } else if mode != 0 {
            backup.push_str("&isAiring=0");
            exact = current;
        }
        if latest {
            format!("{LIB}/anime/releases/latest?limit=28&page={page}")
        } else {
            let options = if mode == 0 {
                format!("order=popularity&kind={kind}")
            } else {
                let status = if ongoing {
                    "ongoing&order=popularity"
                } else {
                    "released&order=aired_on"
                };
                format!("kind={kind}&status={status}")
            };
            let mut url =
                format!("{SHIKI}/api/animes?{options}&page={page}&limit=28&censored=true");
            if mode == 0 && year > 0 {
                url.push_str(&format!("&season={year}"));
            }
            url
        }
    };
    if exact > 0 {
        backup.push_str(&format!("&year={exact}"));
    }
    backup.push_str(if query.is_none() {
        "&limit=28"
    } else {
        "&limit=40"
    });
    if index > 0 {
        backup.push_str(&format!("&offset={}", u64::from(index) * 28));
    }
    json!({"primary":primary,"backup":backup,"latest":latest,"year":year,"exact":exact,
           "type":if query.is_none(){kind}else{""},"liberty":liberty})
}

fn player(path: &str, season: i64, episode: i64) -> String {
    fn slug(value: &str) -> bool {
        !value.is_empty()
            && value
                .bytes()
                .all(|c| c.is_ascii_alphanumeric() || matches!(c, b'-' | b'_'))
    }
    if path.len() > 512 {
        return String::new();
    }
    if season == 0 && episode == 0 && path.strip_prefix("/movies/").is_some_and(slug) {
        return format!("{PLAYER}{path}");
    }
    if (1..=999).contains(&season) && (1..=99999).contains(&episode) {
        if let Some(series) = path.strip_prefix("/tvseries/") {
            let name = if let Some((name, n)) = series.split_once("/season-") {
                if n.is_empty()
                    || n.starts_with('0')
                    || n.len() > 3
                    || !n.bytes().all(|c| c.is_ascii_digit())
                {
                    return String::new();
                }
                name
            } else {
                series
            };
            if slug(name) {
                return format!("{PLAYER}/tvseries/{name}/season-{season}/episode-{episode}");
            }
        }
    }
    String::new()
}

pub fn plan(value: Value) -> Option<Value> {
    use Request::*;
    Some(match serde_json::from_value(value).ok()? {
        Player {
            path,
            season,
            episode,
        } => json!({"url":player(&path,season,episode)}),
        Anime {
            tv,
            mode,
            index,
            query,
            year,
            current,
        } => anime(tv, mode, index, query, year, current),
        Details { id } => {
            json!({"shiki":shiki(id),"images":screenshots(id),"previews":previews(id),"series":series(id)})
        }
        Voices { id, tv } => json!({"path":voices(id,tv)}),
        Feed { tv, year } => {
            let name = if tv {
                "tv_id".into()
            } else if (1900..=2099).contains(&year) {
                format!("movies_id_{year}")
            } else {
                "movies_id".into()
            };
            let extra = [
                "legends_id",
                "4k_id",
                "cartoons_id",
                "cartoons_tv_id",
                "anime_id",
            ]
            .map(feed);
            json!({"url":feed(&name),"extra":extra})
        }
        Zona {
            tv,
            title,
            rules,
            page,
        } => json!({"url":zona(tv,&title,&rules,page)}),
        Filters {
            genres,
            countries,
            start,
            end,
            rating,
        } => json!({"rules":filters(genres,countries,start,end,rating)}),
    })
}

#[test]
fn player_page_uses_only_the_requested_episode() {
    assert_eq!(
        player("/tvseries/a/season-9", 1, 2),
        format!("{PLAYER}/tvseries/a/season-1/episode-2")
    );
    assert_eq!(player("/movies/a", 0, 0), format!("{PLAYER}/movies/a"));
    for path in [
        "/movies/a",
        "/tvseries/a?x",
        "/tvseries/../a",
        "/tvseries/a/season-01",
        "/tvseries/a/season-1/episode-2",
        "/tvseries/a%2fb",
    ] {
        assert!(player(path, 1, 1).is_empty());
    }
    assert!(player("/tvseries/a", 1000, 1).is_empty());
    assert!(player("/tvseries/a", 1, 0).is_empty());
}

// Page requests share one Shikimori cooldown. Latest episodes always come from
// AniLiberty. A backup page must never hide a recovered primary in the cache.
pub fn anime_route(input: &Value) -> Option<Value> {
    let now = input["now"].as_u64()?;
    let mut retry = input["retryAt"].as_u64()?;
    let latest = input["latest"] == true;
    if input["failed"] == true && !latest {
        retry = now.saturating_add(600_000);
    }
    let (source, url) = if latest {
        ("latest", &input["primary"])
    } else if now < retry {
        ("backup", &input["backup"])
    } else {
        ("primary", &input["primary"])
    };
    Some(json!({"source":source,"url":url.as_str()?,"retryAt":retry}))
}

#[cfg(test)]
mod route_tests {
    use super::*;
    #[test]
    fn backup_isolated_until_primary_retry_and_latest_unaffected() {
        let route = |now: u64, retry: u64, failed: bool, latest: bool| {
            anime_route(&json!({
            "primary":"main","backup":"alternate","now":now,"retryAt":retry,"failed":failed,"latest":latest
        })).unwrap()
        };
        assert_eq!(route(5, 0, false, false)["source"], "primary");
        assert_eq!(
            route(5, 0, true, false),
            json!({"source":"backup","url":"alternate","retryAt":600005})
        );
        assert_eq!(route(600004, 600005, false, false)["url"], "alternate");
        assert_eq!(route(600005, 600005, false, false)["url"], "main");
        assert_eq!(route(6, 600005, false, true)["source"], "latest");
    }
}
