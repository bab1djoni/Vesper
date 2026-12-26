use super::index;
use regex::Regex;
use serde::Serialize;
use serde_json::{json, Value};
use std::collections::{HashMap, HashSet};
use std::sync::LazyLock;

static CODEC: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"(?i)\s*[,|/]\s*(?:aac|ac3|dts|flac|mp3|eac3).*$").unwrap());
static PREFIX: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"(?i)^(?:Russian|Rus|Русский|DUB|MVO|DVO|AVO)\s+").unwrap());
static PUNCT: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"[^\p{L}\p{Nd}]+").unwrap());
static GENERIC: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"^(?:audio|track|ru|rus|дорожка|аудио|звук|стерео|stereo|ac3|aac|dts|flac)[0-9]*$")
        .unwrap()
});

fn normalized(text: &str) -> String {
    PUNCT
        .replace_all(&text.to_lowercase().replace('ё', "е"), " ")
        .trim()
        .to_owned()
}

// Only explicit aliases. In particular «Мир» is not «Студия МИР» and
// SENU 2 is a different studio from SENU.
const STUDIOS: &[(&str, &[&str])] = &[
    (
        "Mega-Anime",
        &[
            "мегааниме",
            "megaanime",
            "megaanime2x2",
            "2x2megaanime",
            "2х2мегааниме",
            "мегааниме2х2",
            "мегааниме2x2",
        ],
    ),
    ("СВ-Дубль", &["свдубль", "svdubl"]),
    ("AniLibria", &["anilibria", "anilibriatv", "анилибрия"]),
    ("Юрий Сербин", &["сербин", "юсербин", "юрийсербин"]),
    (
        "Студийная Банда",
        &["bandstudio", "studioband", "студийнаябанда"],
    ),
    ("Kansai", &["kansaistudio", "kansai"]),
    ("DEEP DUB", &["deepdub", "dubdeep"]),
    ("DEEP VO", &["deepvo"]),
    ("AniDub", &["anidub", "анидуб"]),
    ("AniFilm", &["anifilm", "анифильм"]),
    (
        "Студия МИР",
        &[
            "tsm",
            "тсм",
            "студиямир",
            "творческаястудиямир",
            "studiomir",
            "tsmстудиямир",
            "студиямирtsm",
            "тсмстудиямир",
            "студиямиртсм",
            "tsmstudiomir",
            "studiomirtsm",
            "творческаястудиямирtsm",
        ],
    ),
    (
        "SENU",
        &[
            "senu",
            "сену",
            "onibaku",
            "onibakugroup",
            "онибаку",
            "senuonibaku",
            "onibakusenu",
            "senuонибаку",
            "онибакуsenu",
            "сенуонибаку",
            "онибакусену",
            "senuonibakugroup",
            "onibakugroupsenu",
        ],
    ),
    (
        "",
        &[
            "",
            "dub",
            "rus",
            "русский",
            "russian",
            "озвучка",
            "многоголосый",
            "дубляж",
            "профессиональный",
            "original",
        ],
    ),
];

fn display(label: &str) -> String {
    let name = CODEC.replace(label, "");
    let name = PREFIX.replace(&name, "");
    let text = name.trim();
    let text = text
        .strip_prefix('(')
        .and_then(|n| n.strip_suffix(')'))
        .unwrap_or(text)
        .trim();
    let compact = normalized(text).replace(' ', "");
    if GENERIC.is_match(&compact) {
        return String::new();
    }
    STUDIOS
        .iter()
        .find(|(_, aliases)| aliases.contains(&compact.as_str()))
        .map_or(text, |(name, _)| *name)
        .to_owned()
}

fn key(label: &str) -> String {
    normalized(&display(label))
}

#[derive(Serialize)]
struct Group {
    name: String,
    rows: Vec<usize>,
}

fn groups(rows: &[Value]) -> Option<Vec<Group>> {
    let mut groups = Vec::new();
    let mut by_key = HashMap::new();
    for (i, names) in rows.iter().enumerate() {
        let mut seen = HashSet::new();
        for name in names.as_array()? {
            let name = display(name.as_str()?);
            let id = normalized(&name);
            if id.is_empty() || !seen.insert(id.clone()) {
                continue;
            }
            let group = *by_key.entry(id).or_insert_with(|| {
                groups.push(Group { name, rows: vec![] });
                groups.len() - 1
            });
            groups[group].rows.push(i);
        }
    }
    groups.sort_by_key(|g| std::cmp::Reverse(g.rows.len()));
    Some(groups)
}

fn same_studio(choice: &str, label: &str) -> bool {
    if choice.is_empty() || label.is_empty() {
        return false;
    }
    let wanted = key(choice);
    choice.to_lowercase() == label.to_lowercase() || !wanted.is_empty() && wanted == key(label)
}

fn studio_in_label(studio: &str, label: &str) -> bool {
    let name = display(studio);
    let wanted = normalized(&name).replace(' ', "");
    if wanted.chars().count() < 2 || matches!(wanted.as_str(), "мир" | "mir") {
        return false;
    }
    let candidate = normalized(label).replace(' ', "");
    if let Some((_, aliases)) = STUDIOS.iter().find(|(canonical, _)| *canonical == name) {
        // Desktop players often include track numbers and languages.
        return aliases.iter().any(|a| candidate.contains(a));
    }
    candidate.contains(&wanted) || candidate.chars().count() >= 4 && wanted.contains(&candidate)
}

static RU_TAG: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"^(?:rus|ru(?:-[a-z0-9]{1,8})*)$").unwrap());
static OTHER: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(concat!(
    r"(?:^| )(?:ukr?|ua|ukrainian|украинск\p{L}*|українськ\p{L}*|eng?|english|английск\p{L}*|jpn|ja|japanese|японск\p{L}*|",
    r"bel|belarusian|белорусск\p{L}*|deu|german|немецк\p{L}*|fra|french|французск\p{L}*|spa|spanish|испанск\p{L}*|",
    r"commentary|комментар\p{L}*|subtitles?|субтитр\p{L}*)(?: |$)"
)).unwrap()
});

// TV torrent playback requires positive language evidence, even for
// previously selected tracks. Desktop clients use language as a preference.
fn allowed(language: &str, label: &str) -> bool {
    if OTHER.is_match(&normalized(label)) {
        return false;
    }
    let tag = language.trim().to_lowercase();
    if !tag.is_empty() && tag != "und" {
        return RU_TAG.is_match(&tag);
    }
    matches!(
        label.trim().to_lowercase().as_str(),
        "русский"
            | "русский язык"
            | "русская"
            | "русская озвучка"
            | "russian"
            | "ru"
            | "rus"
    )
}

fn russian(language: &str, label: &str) -> bool {
    let language = language.trim().to_lowercase();
    let primary = language.split(['-', '_']).next().unwrap_or_default();
    matches!(primary, "ru" | "rus" | "russian")
        || primary.starts_with("рус")
        || normalized(label).split_whitespace().any(|s| {
            matches!(s, "ru" | "rus" | "russ" | "russkiy" | "russkii" | "рус")
                || s.starts_with("русск")
                || s.starts_with("russian")
        })
}

fn text(v: &Value) -> &str {
    v.as_str().unwrap_or_default()
}

fn strict_audio(studio: &str, track: u64, rows: &[Value]) -> Option<usize> {
    let mut first = None;
    let mut matched = None;
    let mut numbered = None;
    let mut count = 0;
    for (i, row) in rows.iter().enumerate() {
        let label = text(&row["label"]);
        if !allowed(text(&row["language"]), label) {
            continue;
        }
        if row["previous"] == true {
            return Some(i);
        }
        first.get_or_insert(i);
        count += 1;
        let same = same_studio(studio, label);
        if same {
            matched = Some(i);
        }
        // Numbered as in the TV menu: only available Russian tracks count.
        if count == track && (same || studio.is_empty() && label.is_empty()) {
            numbered = Some(i);
        }
    }
    if numbered.is_some() {
        return numbered;
    }
    let first = first?;
    // A single nameless Russian track may have release-level credits.
    if studio.is_empty() || count == 1 && key(text(&rows[first]["label"])).is_empty() {
        Some(first)
    } else {
        matched
    }
}

fn audio(input: &Value) -> Option<usize> {
    let rows = input["rows"].as_array()?;
    let studio = text(&input["studio"]);
    if input["strict"] == true {
        return strict_audio(studio, input["track"].as_u64().unwrap_or_default(), rows);
    }
    // VLC may reassign track IDs after reopening a file. Prefer a matching
    // display label and use its ID only to distinguish duplicate names.
    let saved = &input["saved"];
    if input["subtitle"] != true && !text(&saved["label"]).is_empty() {
        let exact = rows
            .iter()
            .enumerate()
            .filter(|(_, row)| row["name"] == saved["label"])
            .min_by_key(|(_, row)| row["id"] != saved["id"]);
        if let Some((i, _)) = exact {
            return Some(i);
        }
    }
    let mut best = None;
    let mut best_score = 0;
    for (i, row) in rows.iter().enumerate() {
        let label = text(&row["label"]);
        let ru = russian(text(&row["language"]), label);
        if input["subtitle"] == true && !ru {
            continue;
        }
        let exact = input["subtitle"] != true
            && !display(studio).is_empty()
            && (same_studio(studio, text(&row["title"]))
                || same_studio(studio, label)
                || same_studio(studio, text(&row["name"])));
        let score = if exact {
            4
        } else {
            2 * u8::from(studio_in_label(studio, label))
        } + u8::from(ru);
        if score > best_score {
            best = Some(i);
            best_score = score;
        }
    }
    best
}

pub(super) fn handle(input: &Value) -> Option<Value> {
    Some(match input["op"].as_str()? {
        "selection.studio" => {
            let name = display(text(&input["label"]));
            json!({"display":name, "key":normalized(&name)})
        }
        "selection.groups" => json!({"groups": groups(input["rows"].as_array()?)?}),
        "selection.sameStudio" => {
            json!({"match": same_studio(text(&input["studio"]), text(&input["label"]))})
        }
        "selection.track" => {
            let wanted = key(text(&input["studio"]));
            // SENU credits can come from the site while the actual (Russian)
            // audio track lists actors. Do not require a synthetic label.
            let name = if wanted.is_empty() || input["provider"] == "SENU" && wanted == "senu" {
                ""
            } else {
                input["names"]
                    .as_array()?
                    .iter()
                    .filter_map(Value::as_str)
                    .find(|s| key(s) == wanted)
                    .unwrap_or_default()
            };
            json!({"studio":name})
        }
        "selection.allowed" => {
            json!({"allowed":allowed(text(&input["language"]), text(&input["label"]))})
        }
        "selection.audio" => index(audio(input)),
        _ => return None,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn studio_aliases_are_exact_and_groups_are_stable() {
        assert!(same_studio("Mega-Anime", "МегаАниме, AAC 150"));
        assert!(!same_studio("SENU", "Onibaku Group 2"));
        assert!(!same_studio("Студия МИР", "Мир"));
        assert_eq!(key("Russian audio 2.0"), "");
        let input = json!({"op":"selection.groups","rows":[["Onibaku","SENU","TSM"],
            ["Студия МИР","SENU"],["Творческая студия МИР"],["audio"]]});
        assert_eq!(
            handle(&input),
            Some(json!({"groups":[
            {"name":"Студия МИР","rows":[0,1,2]}, {"name":"SENU","rows":[0,1]}]}))
        );
    }

    #[test]
    fn strict_language_cannot_be_bypassed_by_previous_selection() {
        assert!(allowed("ru-RU", "Absurd & Amutyan"));
        assert!(allowed("und", " Русский "));
        assert!(!allowed("ru", "Комментарий режиссёра"));
        assert!(!allowed("rus", "Japanese"));
        assert!(!allowed("russian", ""));
        assert!(!allowed("", "Russian / English"));
        let mut input = json!({"strict":true, "studio":"Студия МИР",
           "rows":[{"language":"en","label":"TSM","previous":true},{"language":"ru","label":"SENU"}]});
        assert_eq!(audio(&input), None);
        input["rows"][1]["label"] = json!("Русский");
        assert_eq!(audio(&input), Some(1));
    }

    #[test]
    fn explicit_vlc_choice_follows_the_label_then_id_among_duplicates() {
        let mut input = json!({"saved":{"label":"Original","id":3},
            "rows":[{"id":1,"name":"Original"},{"id":2,"name":"Original"},
                    {"id":3,"name":"Русский","language":"ru"}]});
        assert_eq!(audio(&input), Some(0));
        input["saved"]["id"] = json!(2);
        assert_eq!(audio(&input), Some(1));
        input["saved"]["label"] = json!("Missing");
        assert_eq!(audio(&input), Some(2));
    }

    #[test]
    fn exact_studio_beats_a_longer_name_with_the_same_prefix() {
        let input = json!({"studio":"SENU",
            "rows":[{"label":"SENU 2","language":"ru"},{"label":"SENU","language":"ru"}]});
        assert_eq!(audio(&input), Some(1));
    }

    #[test]
    fn vlc_track_title_matches_before_number_and_language_are_added() {
        let mut input = json!({"studio":"SENU", "rows":[
            {"id":1,"title":"SENU 2","label":"Track 1 - [Russian] SENU 2",
             "name":"SENU 2 · Русский","language":"rus"},
            {"id":2,"title":"SENU","label":"Track 2 - [Russian] SENU",
             "name":"SENU · Русский","language":"rus"}
        ]});
        assert_eq!(audio(&input), Some(1));
        input["saved"] = json!({"id":1,"label":"SENU 2 · Русский"});
        assert_eq!(audio(&input), Some(0));
    }

    #[test]
    fn desktop_prefers_studio_and_requires_russian_for_captions() {
        let mut input = json!({"studio":"Студия МИР",
            "rows":[{"label":"Дорожка 1 [Русский]"},{"label":"Track 2 - TSM"}]});
        assert_eq!(audio(&input), Some(1));
        input["subtitle"] = json!(true);
        assert_eq!(audio(&input), Some(0));
    }

    #[test]
    fn tv_saved_number_disambiguates_equal_or_missing_names_after_language_checks() {
        let mut input = json!({"strict":true, "track":2, "studio":"Студия",
            "rows":[{"language":"ru","label":"Студия"},{"language":"en","label":"Студия"},
                {"language":"ru","label":"Студия"},{"language":"ru","label":"Студия"}]});
        assert_eq!(audio(&input), Some(2));
        input["rows"][2]["label"] = json!("Другая");
        assert_ne!(audio(&input), Some(2));
        input["studio"] = json!("");
        input["rows"][2]["label"] = json!("");
        assert_eq!(audio(&input), Some(2));
        input["rows"][2]["language"] = json!("ja");
        assert_eq!(audio(&input), Some(0));
    }
}
