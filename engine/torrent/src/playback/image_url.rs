//! One network policy for catalog artwork. Disk caching on TV is intentionally
//! narrower: only stable, public identifiers can become filenames.
use crate::endpoints::LIB_IMAGES;
use regex::Regex;
use std::sync::LazyLock;

pub(crate) static PUBLIC: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(concat!(
    r"\Ahttps://(?:",
    r"img\.animego\.me/v/250x350/anime/[a-f0-9]{2}/[a-f0-9]{12,48}|",
    r"smotret-anime\.org/posters/[0-9]{1,10}\.[0-9]{1,20}\.(?:jpg|jpeg|png|webp)|",
    r"shikimori\.io/(?:system/animes/original/[0-9]{1,10}|uploads/poster/animes/[0-9]{1,9}/main(?:_alt)?-[a-f0-9]{32})\.(?:jpg|jpeg|png|webp)|",
    r"(?:aniliberty\.top|api\.anilibria\.app)/storage/releases/posters/[0-9]{1,10}/[A-Za-z0-9_-]{1,95}\.(?:jpg|webp|png)|",
    r"image\.tmdb\.org/t/p/(?:w92|w154|w185|w342|w500|w780|original)/[A-Za-z0-9_-]{1,90}\.(?:jpg|png|webp)|",
    r"img[1-4]\.zonapic\.com/images/film_[0-9]{2,4}/[0-9]{1,8}/[0-9]{1,12}\.jpg|",
    r"img-vibio\.imgzona\.video/[0-9]{1,8}/[0-9]{1,12}/frame[0-9]{1,8}\.jpg)\z"
)).unwrap()
});

pub fn public(url: &str) -> bool {
    url.len() <= 180 && PUBLIC.is_match(url)
}

pub fn gallery(url: &str) -> bool {
    static IMAGE: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(concat!(r"^https://(?:",
        r"shikimori\.io/system/screenshots/original/[a-fA-F0-9]{40}\.(?:jpg|jpeg|png)(?:\?[0-9]{1,12})?|",
        r"api\.anilibria\.app/storage/releases/episodes/previews/[0-9]{1,9}/[0-9]{1,4}/[0-9a-zA-Z_-]{1,95}\.(?:jpg|jpeg|png)|",
        r"img[0-9]{1,3}\.zonapic\.com/images/backdrop_(?:640|1280)/[0-9]{1,8}/[0-9]{1,10}\.jpg|",
        r"(?:[a-z0-9-]{1,40}\.imgzona\.video|img[1-4]\.zonapic\.com)/[0-9]{1,8}/[0-9]{1,10}/(?:frame[0-9]{1,6}|bigthumb0)\.jpg)$")).unwrap()
    });
    url.len() <= 400 && IMAGE.is_match(url)
}

pub fn resolve(url: &str) -> Option<String> {
    if url.len() > 400 || url.contains(['#', '\\']) || url.bytes().any(|b| b <= 32 || b == 127) {
        return None;
    }
    let (host, path) = url.strip_prefix("https://")?.split_once('/')?;
    if path.is_empty() || path.split('/').any(|part| matches!(part, "." | "..")) {
        return None;
    }
    // Only rebase validated release assets. Never forward query parameters or API paths.
    if matches!(host, "aniliberty.top" | "api.anilibria.app") {
        static RELEASE: LazyLock<Regex> = LazyLock::new(|| {
            Regex::new(
            r"\Astorage/releases/(?:(?:posters|background-covers)/[0-9]{1,10}|episodes/previews/[0-9]{1,10}/[0-9]{1,4})/[A-Za-z0-9_-]{1,95}\.(?:jpg|jpeg|webp|png)\z"
        ).unwrap()
        });
        return RELEASE
            .is_match(path)
            .then(|| format!("{LIB_IMAGES}/{path}"));
    }
    static ZONA: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(
        r"\Ahttps://img[0-9]{1,3}\.zonapic\.com/images/film_[0-9]{2,4}/[0-9]{1,8}/[0-9]{1,10}\.jpg\z"
    ).unwrap()
    });
    (public(url) || gallery(url) || ZONA.is_match(url) || host == "pic.rtbcdn.ru")
        .then(|| url.to_owned())
}

// Keep the original URL as the cache key. Only the transport may change hosts.
pub fn sources(url: &str) -> Vec<String> {
    let Some(target) = resolve(url) else {
        return vec![];
    };
    let mut urls = vec![target];
    let Some((host, path)) = url.strip_prefix("https://").and_then(|s| s.split_once('/')) else {
        return urls;
    };
    if !host.ends_with(".zonapic.com") && !host.ends_with(".imgzona.video") {
        return urls;
    }
    let mut add = |mirror: &str| {
        if mirror != host {
            let candidate = format!("https://{mirror}/{path}");
            if resolve(&candidate).is_some() {
                urls.push(candidate);
            }
        }
    };
    for mirror in [
        "img1.zonapic.com",
        "img2.zonapic.com",
        "img3.zonapic.com",
        "img4.zonapic.com",
    ] {
        add(mirror);
    }
    if !path.starts_with("images/") {
        add("img-vibio.imgzona.video");
    }
    urls
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn animego_posters_use_the_shared_allowlist() {
        let url = "https://img.animego.me/v/250x350/anime/ab/123456abcdef";
        assert_eq!(resolve(url).as_deref(), Some(url));
        assert!(resolve(&url.replace(".me/", ".me.invalid/")).is_none());
    }
    #[test]
    fn saved_artwork_uses_current_host_and_preserves_cache_identity() {
        for path in [
            "posters/7/test.jpg",
            "background-covers/7/bg.webp",
            "episodes/previews/7/2/xy_4.png",
        ] {
            let old = format!("https://aniliberty.top/storage/releases/{path}");
            let current = format!("{LIB_IMAGES}/storage/releases/{path}");
            assert_eq!(resolve(&old), Some(current.clone()));
            assert_eq!(resolve(&current), Some(current));
        }
        for invalid in [
            "https://aniliberty.top/storage/releases/posters/7/test.jpg?signature=no",
            "https://aniliberty.top/storage/releases/posters/7/../foo.jpg",
            "https://api.anilibria.app/storage/releases/posters/7/%2e%2e.jpg",
            "https://api.anilibria.app.example.org/storage/releases/posters/7/test.jpg",
            "https://user@pic.rtbcdn.ru/x.jpg",
            "http://pic.rtbcdn.ru/x.jpg",
            "https://pic.rtbcdn.ru:81/x.jpg",
            "https://pic.rtbcdn.ru/x#fragment",
            "https://img1.zonapic.com/images/film_240/1/10.png",
        ] {
            assert!(resolve(invalid).is_none(), "{invalid}");
        }
    }
}
