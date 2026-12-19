use super::{
    audio::{russian, AUDIO_TERM, COMMENTARY, FOREIGN_LABEL, SUBTITLES},
    words, Raw,
};

pattern!(
    ANIME_TAIL,
    r"^(?:tv|тв|ova|она|ona|[0-9]{1,4} (?:из|серий|серии)|[0-9]{1,4} [0-9]{1,4} (?:из|серий|серии))(?: |$)"
);
pattern!(
    ANIME_RANGE,
    r"(?i)(?:^|[\s\[(,])(\d{1,4})\s*[-–—]\s*(\d{1,4})\s*(?:серии|серий|эпизод\p{L}*|из|of|episodes?)"
);
pattern!(
    ANIME_COUNT,
    r"(?i)(?:^|[\s\[(,])(\d{1,4})\s*(?:из\s*\d+|of\s*\d+|серий|episodes?)(?:\s|[)\],]|$)"
);
pattern!(
    TECHNICAL_LABEL,
    r"(?:^| )(?:aac|he aac|ac3|ac 3|eac3|dts|flac|mp3|opus|stereo|kbps|kbit|(?:ep|episode|серия) ?[0-9]+)(?: |$)|^(?:ru|rus|audio|track|дорожка)? ?[0-9 ]+$"
);
pattern!(VOICE_LABEL, r"^[\p{L}\d][\p{L}\d _()+.×-]{0,40}$");
pattern!(
    VOICE_EXTRA,
    r"(?i)\s*[,|/]\s*(?:aac|ac3|dts|flac|mp3|eac3).*$"
);

pub(super) fn anime_span(title: &str) -> (i32, i32) {
    if let Some(m) = ANIME_RANGE.captures(title) {
        let first = m[1].parse().unwrap_or_default();
        let last = m[2].parse().unwrap_or_default();
        if first > 0 && first <= last {
            return (first, last);
        }
    } else if let Some(m) = ANIME_COUNT.captures(title) {
        let last = m[1].parse().unwrap_or_default();
        if last > 0 {
            return (1, last);
        }
    }
    (0, 0)
}

fn add(studios: &mut Vec<String>, raw: &str) {
    if studios.len() >= 24 {
        return;
    }
    let name = VOICE_EXTRA
        .replace(raw, "")
        .replace(" / ", " ")
        .split_whitespace()
        .collect::<Vec<_>>()
        .join(" ");
    let key = words(&name);
    if TECHNICAL_LABEL.is_match(&key)
        || FOREIGN_LABEL.is_match(&key)
        || !VOICE_LABEL.is_match(&name)
        || russian(&key)
        || AUDIO_TERM.is_match(&key)
        || COMMENTARY.is_match(&key)
        || SUBTITLES.is_match(&key)
        || name.contains("..")
        || studios.iter().any(|s| words(s) == key)
    {
        return;
    }
    if matches!(
        key.as_str(),
        "original"
            | "rus dub"
            | "rus mvo"
            | "dub rus"
            | "лицензия"
            | "дубляжная"
            | "стерео"
            | "профессиональный многоголосый"
            | "русская озвучка"
            | "русский дубляж"
            | "оригинал"
            | "профессиональный"
            | "любительский"
    ) {
        return;
    }
    studios.push(name);
}

impl Raw {
    pub(super) fn studios(&self) -> Vec<String> {
        let mut studios = Vec::new();
        let mut only_russian = true;
        let mut confirmed = false;
        for track in self.ffprobe.iter().filter(|t| t.kind == "audio") {
            if russian(&track.tags.language) && !FOREIGN_LABEL.is_match(&words(&track.tags.title)) {
                confirmed = true;
                add(&mut studios, &track.tags.title);
            } else {
                only_russian = false;
            }
        }
        if !studios.is_empty() || !only_russian || self.languages.iter().any(|l| !russian(l)) {
            return studios;
        }
        if confirmed || !self.languages.is_empty() {
            for name in &self.info.voices {
                add(&mut studios, name);
            }
            if studios.len() > 1 {
                studios.clear();
            }
        }
        studios
    }
}

#[test]
fn studio_must_belong_to_russian_track() {
    let raw:Raw=serde_json::from_str(r#"{"ffprobe":[{"codec_type":"audio","tags":{"language":"rus","title":"AniDub, AAC"}},{"codec_type":"audio","tags":{"language":"jpn","title":"Original"}},{"codec_type":"audio","tags":{"language":"rus","title":"Комментарии"}}]}"#).unwrap();
    assert_eq!(raw.studios(), ["AniDub"]);
    assert_eq!(anime_span("Фрирен [12 из 28]"), (1, 12));
    assert_eq!(anime_span("Ван-Пис 400-500 серий"), (400, 500));
}
