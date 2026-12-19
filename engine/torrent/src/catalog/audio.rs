use super::{words, Raw};

pattern!(
    FOREIGN_LABEL,
    r"(?:^| )(?:ukr?|ua|ukrainian|украинск\p{L}*|українськ\p{L}*|eng?|english|английск\p{L}*|jpn|ja|japanese|японск\p{L}*|bel|belarusian|белорусск\p{L}*|deu|german|немецк\p{L}*|fra|french|французск\p{L}*|spa|spanish|испанск\p{L}*)(?: |$)"
);
pattern!(
    NO_SOUND,
    r"(?:^| )(?:нет|без|не|отсутствует|отсутствуют|no|without)(?: |$)"
);
pattern!(
    SUBTITLES,
    r"(?:^| )(?:субтитр\p{L}*|сабы|суб|subs?|subtitles?)(?: |$)"
);
pattern!(
    COMMENTARY,
    r"(?:^| )(?:комментар\p{L}*|тифлокомментар\p{L}*|commentary)(?: |$)"
);
pattern!(
    AUDIO_TERM,
    r"^(?:audio|dub|dubbed|mvo|dvo|avo|дубляж|дублированный|дублирование|озвучка|многоголосый|двухголосый|одноголосый|аудио|звук|перевод|дорожк[аи]|ac3|dts|aac)$"
);
pattern!(TRACK_COUNT, r"\d+[xх](rus|рус|dub|mvo|dvo|avo)");
pattern!(AUDIO_NUMBER, r"(?:audio|аудио|дорожка)\s*#?\d+\s*:");
pattern!(SUBTITLE_LABEL, r"(?:субтитры|subtitles?|subs?)\s*:");

pub(super) fn russian(token: &str) -> bool {
    matches!(
        token.trim().to_lowercase().as_str(),
        "ru" | "rus"
            | "russian"
            | "рус"
            | "русский"
            | "русская"
            | "русское"
            | "русском"
            | "русского"
            | "русскую"
    )
}

fn label(text: &str) -> &'static str {
    for token in words(text).split_whitespace() {
        match token {
            "dub" | "dubbed" | "дубляж" | "дублированный" | "дублирование" => {
                return "Русский дубляж"
            }
            "mvo" | "многоголосый" => return "Русский многоголосый",
            "dvo" | "двухголосый" => return "Русский двухголосый",
            "avo" | "одноголосый" => return "Русский одноголосый",
            _ => {}
        }
    }
    "Русская озвучка"
}

fn declared(details: &str) -> Option<&'static str> {
    let details = details.to_lowercase();
    let details = AUDIO_NUMBER.replace_all(&details, "audio:");
    let details = TRACK_COUNT.replace_all(&details, " $1");
    let details = SUBTITLE_LABEL.replace_all(&details, "|$0");
    for section in details.split(['|', ';', '\n']) {
        let text = words(section);
        if NO_SOUND.is_match(&text) || SUBTITLES.is_match(&text) || COMMENTARY.is_match(&text) {
            continue;
        }
        let mut previous = "";
        for token in text.split_whitespace() {
            if matches!(
                token,
                "официальный" | "полный" | "лицензионный" | "закадровый" | "профессиональный"
            ) {
                continue;
            }
            if russian(token) && AUDIO_TERM.is_match(previous)
                || russian(previous) && AUDIO_TERM.is_match(token)
            {
                return Some(label(&text));
            }
            previous = token;
        }
    }
    None
}

impl Raw {
    // When ffprobe lists audio streams, they outweigh release text and subtitle languages.
    pub(super) fn russian_audio(&self) -> Option<String> {
        let details = format!("{}|{}", self.title, self.description);
        let evidence = declared(&details);
        let mut audio = false;
        let mut russian_subtitle = false;
        for track in &self.ffprobe {
            let language = &track.tags.language;
            if track.kind == "subtitle" && russian(language) {
                russian_subtitle = true
            }
            if track.kind != "audio" {
                continue;
            }
            audio = true;
            let name = words(&track.tags.title);
            if COMMENTARY.is_match(&name) || FOREIGN_LABEL.is_match(&name) {
                continue;
            }
            if russian(language)
                || matches!(language.as_str(), "" | "und")
                    && (russian(&name) || declared(&name).is_some())
            {
                let tag = label(&name);
                return Some(
                    if tag != "Русская озвучка" {
                        tag
                    } else {
                        evidence.unwrap_or_else(|| label(&self.info.voices.join(" ")))
                    }
                    .into(),
                );
            }
        }
        let has_russian = self.languages.iter().any(|l| russian(l));
        if audio
            || (!has_russian
                && self
                    .languages
                    .iter()
                    .any(|l| !matches!(l.as_str(), "" | "und")))
        {
            return None;
        }
        if let Some(tag) = evidence {
            return Some(tag.into());
        }
        let text = words(&details);
        if russian_subtitle || SUBTITLES.is_match(&text) || NO_SOUND.is_match(&text) {
            return None;
        }
        has_russian.then(|| label(&self.info.voices.join(" ")).into())
    }
}

#[test]
fn language_evidence() {
    for s in [
        "RUS DUB",
        "Рус. официальный дубляж",
        "2xRus (DUB, MVO) + ENG | Sub Rus",
        "Звуковые дорожки: русский, английский | Субтитры: English",
        "Язык аудио #1: русский | Субтитры русские",
        "Audio 1: Russian (Dubbed) | Subs: Eng + Rus",
        "Многоголосый закадровый (RUS)",
        "RUS MVO | ENG SUB",
    ] {
        assert!(declared(s).is_some(), "{s}");
    }
    for s in [
        "D, P, A, L1",
        "MVO | RUS SUB",
        "DUB RUS SUB",
        "Audio: ENG, RUS SUB",
        "Audio: English, Russian subtitles",
        "RUS + ENG",
        "DUB | RUS",
        "без русского дубляжа",
        "нет русской озвучки",
        "русская озвучка отсутствует",
        "русские субтитры",
        "RUS (не озвучка)",
        "русский постер H264 AC3 ENG",
    ] {
        assert!(declared(s).is_none(), "{s}");
    }
    for data in [
        r#"{"title":"RUS DUB","languages":["eng"]}"#,
        r#"{"title":"Без аудио: RUS"}"#,
        r#"{"title":"RUS DUB","languages":["rus"],"ffprobe":[{"codec_type":"audio","tags":{"language":"eng"}},{"codec_type":"subtitle","tags":{"language":"rus"}}]}"#,
        r#"{"languages":["rus"],"ffprobe":[{"codec_type":"subtitle","tags":{"language":"rus"}}]}"#,
        r#"{"ffprobe":[{"codec_type":"audio","tags":{"language":"rus","title":"комментарий режиссера"}}]}"#,
    ] {
        assert!(
            serde_json::from_str::<Raw>(data)
                .unwrap()
                .russian_audio()
                .is_none(),
            "{data}"
        );
    }
}
