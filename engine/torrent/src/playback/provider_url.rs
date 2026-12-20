//! Validate the original URL before any client normalizes its path or authority.
use percent_encoding::percent_decode_str;
use regex::Regex;
use std::sync::LazyLock;

pub static DUB_PATH: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"\A/s[0-9]{1,3}/[a-f0-9]{32}\z").unwrap());

pub fn allowed(name: &str, url: &str, master: &str) -> bool {
    static VOST: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r"\Ahttps://video\.animetop\.info/(?:720/)?[1-9][0-9]{0,11}\.mp4\z").unwrap()
    });
    static MIR: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r"\Ahttps://nero\.studiomir\.club/animes/vids/encoded/[1-9][0-9]{0,7}/[1-9][0-9]{0,7}/hls/(720|1080|4k)/[0-9a-f]{32}_(720|1080|4k)\.m3u8\z").unwrap()
    });
    static BAND: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r"\Ahttps://sameband\.studio/v/anime/(?:[A-Za-z0-9_.'!()/-]|%20)+\.m3u8\z")
            .unwrap()
    });
    static MEDIA: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r"\Ahttps://a[0-9]+\.aser\.pro/content/stream/[A-Za-z0-9_-]+/[0-9]+_[0-9]+/hls/[0-9]+/index\.m3u8\z").unwrap()
    });
    static DUB: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(
        r"\Ahttps://cdn[0-9]+\.anivids\.link/vod[0-9]+(/s[0-9]{1,3}/[a-f0-9]{32})/[a-z0-9]+\.mp4/chunk\.m3u8(?:\?[^\s#\\]*)?\z"
    ).unwrap()
    });
    if !master.is_empty() && name != "anidub" {
        return false;
    }
    if name == "aniliberty" {
        return valid_hls(url);
    }
    if url.len() > 8192
        || url
            .chars()
            .any(|c| c.is_control() || c.is_whitespace() || matches!(c, '#' | '\\'))
    {
        return false;
    }
    let Some((authority, tail)) = url.strip_prefix("https://").and_then(|u| u.split_once('/'))
    else {
        return false;
    };
    let host = authority.strip_suffix(":443").unwrap_or(authority);
    if !valid_host(host) {
        return false;
    }
    let raw = tail.split('?').next().unwrap_or_default();
    let Ok(path) = percent_decode_str(raw).decode_utf8() else {
        return false;
    };
    if path.contains("..") || path.contains('\\') || path.chars().any(char::is_control) {
        return false;
    }
    let subdomain = |base: &str| host.strip_suffix(base).is_some_and(|s| s.ends_with('.'));
    match name {
        "rutube" | "mosfilm" => {
            matches!(host, "rutube.ru" | "rtbcdn.ru")
                || subdomain("rutube.ru")
                || subdomain("rtbcdn.ru")
        }
        "ok" => subdomain("okcdn.ru"),
        "archive" => subdomain("archive.org"),
        "commons" => host == "upload.wikimedia.org",
        "published" => host == "vibio.tv" || subdomain("vibio.tv"),
        "animego" => {
            static PLAYER: LazyLock<Regex> = LazyLock::new(|| {
                Regex::new(
                r"\Ahttps://[a-z0-9-]{1,63}\.ya-(?:ligh123|low1)\.site/[a-z0-9]{2}/[A-Za-z0-9_-]{8,32}/master\.m3u8\z"
            ).unwrap()
            });
            PLAYER.is_match(url)
        }
        "animevost" => VOST.is_match(url),
        "tsm" => MIR.captures(url).is_some_and(|m| m[1] == m[2]),
        "sameband" => BAND.is_match(url),
        "animedia" => MEDIA.is_match(url),
        "anidub" => DUB_PATH.is_match(master) && DUB.captures(url).is_some_and(|m| &m[1] == master),
        _ => false,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn rejects_foreign_hosts_traversal_and_cross_release_variants() {
        for url in [
            "https://bad@cdn.okcdn.ru/1",
            "https://cdn.okcdn.ru.evil.org/1",
            "https://cdn.okcdn.ru/%2e%2e/music",
            "https://a.okcdn.ru:1234/x",
        ] {
            assert!(!allowed("ok", url, ""));
        }
        assert!(allowed("ok", "https://a.okcdn.ru/1?t=1", ""));
        let path = "/s1/0123456789abcdef0123456789abcdef";
        let chunk = format!("https://cdn1.anivids.link/vod2{path}/hd.mp4/chunk.m3u8");
        assert!(allowed("anidub", &chunk, path));
        assert!(!allowed("anidub", &chunk, &path.replace("s1", "s2")));
        assert!(!allowed("anidub", &chunk, ""));
        assert!(!allowed(
            "sameband",
            "https://sameband.studio/v/anime/../file.m3u8",
            ""
        ));
    }
}

fn valid_host(host: &str) -> bool {
    !host.split('.').any(|label| {
        label.is_empty()
            || label.len() > 63
            || label.starts_with('-')
            || label.ends_with('-')
            || !label
                .bytes()
                .all(|c| c.is_ascii_alphanumeric() || c == b'-')
    })
}

pub fn valid_hls(url: &str) -> bool {
    if url.len() > 4096
        || url
            .chars()
            .any(|c| c.is_control() || c.is_whitespace() || matches!(c, '#' | '\\'))
    {
        return false;
    }
    // Inspect the raw authority and path before URL normalization can discard
    // an explicit :443 or collapse encoded parent directory segments.
    let Some((host, tail)) = url.strip_prefix("https://").and_then(|s| s.split_once('/')) else {
        return false;
    };
    if !valid_host(host) {
        return false;
    }
    let host = host.to_ascii_lowercase();
    if !["libria.fun", "aniliberty.top", "anilibria.top"]
        .iter()
        .any(|base| host == *base || host.strip_suffix(base).is_some_and(|s| s.ends_with('.')))
    {
        return false;
    }
    let raw = tail.split('?').next().unwrap_or_default();
    let Ok(path) = percent_decode_str(raw).decode_utf8() else {
        return false;
    };
    path.ends_with(".m3u8")
        && !path.contains("..")
        && !path.contains('\\')
        && !path.chars().any(char::is_control)
}
