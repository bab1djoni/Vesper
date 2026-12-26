//! Match the release before opening a peer session, then independently check
//! the paths in its metadata. File order and size never break a tie.
use super::anime::{anime_span, ANIME_TAIL};
use super::episode::{classify, title_marks, Decision};
use super::{Query, Raw, Release};

pub fn words(text: &str) -> String {
    let mut result = String::with_capacity(text.len());
    let mut space = false;
    for c in text.chars().flat_map(char::to_lowercase) {
        if c.is_alphanumeric() {
            if space {
                result.push(' ');
            }
            result.push(if c == 'ё' { 'е' } else { c });
            space = false;
        } else {
            space = !result.is_empty();
        }
    }
    result
}

pattern!(
    TITLE_TAIL,
    r"^(?:s[0-9]+(?:e[0-9]+)?|e[0-9]+|ep *[0-9]+(?:v[0-9]+)?|episode *[0-9]+|(?:18|19|20)[0-9]{2}|сезон[ыа]?|seasons?|[0-9]{1,2}[xх][0-9]+|[0-9]{1,3} сезон)(?:$| )"
);
pattern!(
    SERIAL_LABEL,
    r"(?:^| )(?:сезон[ыа]?|сериал|серии|серия|e[0-9]+|ep *[0-9]+|episode *[0-9]+|season)(?:$| )"
);

pattern!(YEAR, r"(?:18|19|20)[0-9]{2}");

pattern!(
    EPISODE,
    r"(?:^|[ ,])(?:e|сери[ияй]|эпизод[ыа]?|episodes?) *([0-9]+)(?: *- *e?([0-9]+))?(?:$|[ ,])"
);

impl Raw {
    fn title_matches(&self, q: &Query) -> bool {
        let expected = [words(&q.title), words(&q.original)];
        for part in self.title.split(['/', '|']) {
            let value = words(part);
            for target in expected.iter().filter(|s| !s.is_empty()) {
                if value == *target {
                    return true;
                }
                if let Some(tail) = value.strip_prefix(target).and_then(|s| s.strip_prefix(' ')) {
                    if TITLE_TAIL.is_match(tail) || (q.anime && ANIME_TAIL.is_match(tail)) {
                        return true;
                    }
                }
            }
        }
        [words(&self.info.name), words(&self.info.original_name)]
            .into_iter()
            .any(|s| !s.is_empty() && expected.contains(&s))
    }

    fn year_matches(&self, q: &Query) -> bool {
        if q.year == 0 {
            return true;
        }
        let mut year = self.info.year;
        let raw = self.title.to_lowercase();
        for m in YEAR.find_iter(&raw) {
            let value = m.as_str();
            let tail = &raw[m.end()..];
            if raw[..m.start()].ends_with(|c: char| c.is_ascii_digit())
                || tail.starts_with(|c: char| c.is_ascii_digit())
                || (value == "1920" && tail.trim_start().starts_with(['x', 'х', '×']))
                || q.title.contains(value)
                || q.original.contains(value)
            {
                continue;
            }
            year = value.parse().unwrap();
            break;
        }
        // Later seasons sometimes carry their own air date.
        year == q.year || (q.season > 1 && self.info.year == q.year && year > q.year)
    }

    pub(super) fn matches_title(&self, q: &Query) -> Option<[i32; 4]> {
        if !self.title_matches(q) || !self.year_matches(q) {
            return None;
        }
        let marks = title_marks(&self.title);
        if marks.conflict {
            return None;
        }
        let (mut first, mut last) = marks.season.unwrap_or_default();
        let (mut start, mut end) = marks.episode.unwrap_or_default();
        let seasons = &self.info.seasons;
        if q.season == 0 {
            return (first == 0
                && seasons.is_empty()
                && !SERIAL_LABEL.is_match(&words(&self.title)))
            .then_some([first, last, start, end]);
        }
        if !seasons.is_empty() {
            if !seasons.contains(&q.season) {
                return None;
            }
            if first == 0 {
                first = *seasons.iter().min()?;
                last = *seasons.iter().max()?;
                if start == 0 {
                    (start, end) = metadata_episode(&self.title).unwrap_or_default();
                }
            }
        }
        if q.anime {
            if first == 0 && q.season == 1 {
                first = 1;
                last = 1;
            }
            if start == 0 {
                (start, end) = anime_span(&self.title);
            }
            if start == 0 && seasons.is_empty() && marks.season.is_none() {
                return None;
            }
        }
        (first > 0
            && (first..=last).contains(&q.season)
            && (start == 0 || (start..=end).contains(&q.episode)))
        .then_some([first, last, start, end])
    }
}

// A catalog-provided season must not hide an episode specified in the title.
fn metadata_episode(raw: &str) -> Option<(i32, i32)> {
    let title = raw
        .to_lowercase()
        .replace(['_', ':', '.', '(', ')', '[', ']', '/', '\\'], " ")
        .replace(['–', '—'], "-");
    let matches = EPISODE.captures(&title)?;
    let start = matches[1].parse().ok()?;
    let end = matches
        .get(2)
        .map_or(Some(start), |m| m.as_str().parse().ok())?;
    Some((start, end))
}

pub fn video_extension(name: &str) -> Option<&'static str> {
    let tail = &name[name.rfind('.')?..];
    [
        ".mkv", ".mp4", ".avi", ".m4v", ".webm", ".mov", ".ts", ".m2ts", ".mpg", ".mpeg",
    ]
    .into_iter()
    .find(|ext| tail.eq_ignore_ascii_case(ext))
}

fn bonus(token: &str, anime: bool) -> bool {
    const EXTRAS: &[&str] = &[
        "sample",
        "samples",
        "trailer",
        "trailers",
        "teaser",
        "teasers",
        "bonus",
        "bonuses",
        "extra",
        "extras",
        "featurette",
        "featurettes",
        "preview",
        "previews",
        "pv",
        "recap",
        "recaps",
        "promo",
        "promos",
        "menu",
        "menus",
        "interview",
        "interviews",
        "making",
        "трейлер",
        "трейлеры",
        "сэмпл",
        "сэмплы",
        "семпл",
        "семплы",
        "бонус",
        "бонусы",
        "образец",
        "образцы",
        "доп",
        "допы",
        "рекап",
    ];
    const ANIME_EXTRAS: &[&str] = &[
        "op",
        "ops",
        "opening",
        "openings",
        "ed",
        "eds",
        "ending",
        "endings",
        "ncop",
        "nced",
        "ova",
        "ovas",
        "oad",
        "oads",
        "special",
        "specials",
        "sp",
        "creditless",
        "textless",
        "спешл",
        "спешлы",
        "опенинг",
        "опенинги",
        "эндинг",
        "эндинги",
        "заставка",
        "заставки",
    ];
    EXTRAS.contains(&token) || (anime && ANIME_EXTRAS.contains(&token))
}

fn bonus_path(path: &str, titles: &[Vec<String>], anime: bool) -> bool {
    path.split('/').any(|component| {
        let text = words(component);
        let tokens: Vec<_> = text.split_whitespace().collect();
        let mut covered = vec![false; tokens.len()];
        // "The Menu" is a title, "Menu" by itself is not a feature.
        for title in titles.iter().filter(|title| !title.is_empty()) {
            for (i, slice) in tokens.windows(title.len()).enumerate() {
                if slice == title {
                    covered[i..i + slice.len()].fill(true);
                }
            }
        }
        tokens.iter().zip(covered).any(|(token, covered)| {
            !covered && bonus(token.trim_end_matches(char::is_numeric), anime)
        })
    })
}

fn decisions<'a>(
    paths: &'a [String],
    sizes: &'a [i64],
    q: &'a Query,
    row: &'a Release,
) -> impl Iterator<Item = (usize, Decision)> + 'a {
    let titles =
        [&q.title, &q.original].map(|s| words(s).split_whitespace().map(str::to_owned).collect());
    paths
        .iter()
        .zip(sizes)
        .enumerate()
        .filter_map(move |(index, (path, &size))| {
            if size <= 0
                || path.len() > 4096
                || path.chars().any(char::is_control)
                || path.as_bytes().get(1) == Some(&b':')
                || video_extension(path).is_none()
            {
                return None;
            }
            let name = path.replace('\\', "/");
            if name.split('/').any(|part| part.is_empty() || part == "..") {
                return None;
            }
            if bonus_path(&name, &titles, q.anime) {
                return None;
            }
            Some((index, classify(&name, q, row)))
        })
}

pub fn select(
    paths: &[String],
    sizes: &[i64],
    q: &Query,
    row: &Release,
) -> Result<usize, &'static str> {
    if paths.len() != sizes.len() || !q.valid() {
        return Err("episode");
    }
    let files = decisions(paths, sizes, q, row);
    let mut chosen = None;
    let mut lone = None;
    for (count, (i, decision)) in files.enumerate() {
        lone = (count == 0 && decision == Decision::Unknown { marked: false }).then_some(i);
        if decision == Decision::Match && chosen.replace(i).is_some() {
            return Err("episode");
        }
    }
    if row.span == [q.season, q.season, q.episode, q.episode] {
        chosen = chosen.or(lone);
    }
    chosen.ok_or("episode")
}

/// Keep unknown and duplicate matches for manual selection, excluding any
/// explicit mismatch, unsafe path, zero-byte file or bonus.
pub fn video_candidates(paths: &[String], sizes: &[i64], q: &Query, row: &Release) -> Vec<usize> {
    if paths.len() != sizes.len() || !q.valid() {
        return Vec::new();
    }
    decisions(paths, sizes, q, row)
        .filter_map(|(i, d)| (d != Decision::Reject).then_some(i))
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn query(
        title: &str,
        original: &str,
        year: i32,
        season: i32,
        episode: i32,
        anime: bool,
    ) -> Query {
        Query {
            title: title.into(),
            original: original.into(),
            year,
            season,
            episode,
            anime,
            ..Default::default()
        }
    }

    fn anime(season: i32, episode: i32) -> Query {
        query("Фрирен", "Frieren", 2023, season, episode, true)
    }

    fn row(span: [i32; 4]) -> Release {
        Release {
            span,
            ..Default::default()
        }
    }

    fn title(raw: &str) -> Raw {
        Raw {
            title: raw.into(),
            ..Default::default()
        }
    }

    fn check(
        q: &Query,
        release: &Release,
        files: &[&str],
        chosen: Option<usize>,
        candidates: &[usize],
    ) {
        let paths = files
            .iter()
            .map(|name| name.to_string())
            .collect::<Vec<_>>();
        let sizes = (1..=paths.len())
            .map(|i| (i as i64) << 32)
            .collect::<Vec<_>>();
        assert_eq!(select(&paths, &sizes, q, release).ok(), chosen, "{files:?}");
        assert_eq!(
            video_candidates(&paths, &sizes, q, release),
            candidates,
            "{files:?}"
        );
    }

    #[test]
    fn exact_title_year_and_episode() {
        let film = query("Круг", "Circle", 2022, 0, 0, false);
        for name in [
            "Круг 2 (2022)",
            "Круглый (2022)",
            "Круг (2021)",
            "Круг",
            "Круг S01E03 (2022)",
            "Круг (Сезон 1) (2022)",
            "Круг (2021) [релиз 2022]",
        ] {
            assert!(title(name).matches_title(&film).is_none(), "{name}");
        }
        let q = query("Круг", "Circle", 2022, 1, 3, false);
        for part in [
            "Круг S01E03",
            "Круг 1x03",
            "Круг [Сезон 1, серии 1-10]",
            "Круг (1 сезон, 3 серия)",
            "Circle [S1E1-10]",
            "Круг [S01]",
        ] {
            assert!(
                title(&format!("{part} (2022)")).matches_title(&q).is_some(),
                "{part}"
            );
        }
        for part in [
            "Круг S01E30",
            "Круг S02E03",
            "Круг",
            "Круг (1 сезон, 5 серия)",
            "Круг Сезон 1, серии 4-10",
            "Круг S1E1-2",
        ] {
            assert!(
                title(&format!("{part} (2022)")).matches_title(&q).is_none(),
                "{part}"
            );
        }
        let mut r = title("Круг E04 (2022)");
        r.info.seasons = vec![1];
        assert!(r.matches_title(&q).is_none());
        assert_eq!(
            title("Круг (2022) сезон 1 серия 3").matches_title(&q),
            Some([1, 1, 3, 3])
        );
        assert_eq!(
            title("Круг / Circle [1920x1080] (2022)").matches_title(&film),
            Some([0; 4])
        );
    }

    #[test]
    fn catalog_season_does_not_override_an_explicit_episode() {
        let q = query("Круг", "Circle", 2022, 2, 3, false);
        let mut r = title("Circle E03 (2024)");
        assert_eq!(r.matches_title(&q), None);
        r.info.year = 2022;
        r.info.seasons = vec![2];
        assert_eq!(r.matches_title(&q), Some([2, 2, 3, 3]));
        r.title = "Circle E04 (2024)".into();
        assert_eq!(r.matches_title(&q), None);
        r.title = "Circle S02E03 S02E04 (2024)".into();
        assert_eq!(r.matches_title(&q), None);
        r.title = "Circle S02E03 (2024)".into();
        r.info.seasons = vec![1, 3];
        assert_eq!(r.matches_title(&q), None);
    }

    #[test]
    fn safe_extensions_and_technical_tags() {
        assert_eq!(video_extension(r"film.mkv\clip.M2TS"), Some(".m2ts"));
        assert_eq!(video_extension("film.MKV.exe"), None);
        assert_eq!(video_extension("film.MKV/clip"), None);
        let q = anime(1, 3);
        let release = row([1, 1, 1, 28]);
        check(
            &q,
            &release,
            &[
                "Frieren - 03 AC-3 WEB-DL 1080p-10bit.mkv",
                "Frieren//03.mp4",
                "Frieren/03\n.mp4",
                "Frieren/../03.mp4",
                "Frieren - 03.avi.scr",
            ],
            Some(0),
            &[0],
        );
        assert_eq!(
            select(&["03.mp4".into()], &[], &q, &release),
            Err("episode")
        );
        assert_eq!(
            select(&["03.mp4".into()], &[8], &Query::default(), &release),
            Err("episode")
        );
    }

    #[test]
    fn anime_title_variants_and_partial_runs() {
        for name in [
            "Frieren S02 - 03v2 [1080p] (2023)",
            "Frieren S02 - 03 [1080p] (2023)",
            "Frieren S02 Ep03 (2023)",
        ] {
            assert_eq!(
                title(name).matches_title(&anime(2, 3)),
                Some([2, 2, 3, 3]),
                "{name}"
            );
        }
        for name in ["Frieren Ep03 (2023)", "Frieren Episode 03 (2023)"] {
            assert_eq!(
                title(name).matches_title(&anime(1, 3)),
                Some([1, 1, 3, 3]),
                "{name}"
            );
        }

        let q = query("Тетрадь смерти", "Death Note", 2006, 1, 37, true);
        let ordinary = Query {
            anime: false,
            ..q.clone()
        };
        for name in [
            "Тетрадь Смерти / Death Note [TV] [37 из 37] [2006]",
            "Тетрадь смерти (1-37 серии из 37) / Death Note / 2006-2007",
            "Death Note | Тетрадь Смерти [2006, TV, 37 из 37]",
            "Death Note (2006) (37 серий)",
        ] {
            assert_eq!(title(name).matches_title(&q), Some([1, 1, 1, 37]), "{name}");
            assert!(title(name).matches_title(&ordinary).is_none(), "{name}");
        }
        for name in [
            "Death Note (2006) [12 из 37]",
            "Death Note (2017) [37 из 37]",
            "Death Note (2006)",
            "Death Note (2006) S02E37",
            "Death Note: Rewrite (2006) [37 из 37]",
        ] {
            assert!(title(name).matches_title(&q).is_none(), "{name}");
        }
    }

    #[test]
    fn ordinary_movies_and_series() {
        let film = query("Круг", "Circle", 2022, 0, 0, false);
        let q = query("Круг", "Circle", 2022, 1, 3, false);
        let pack = row([1, 1, 0, 0]);
        check(
            &film,
            &pack,
            &["sample.mp4", "film.mkv", "trailer.avi"],
            Some(1),
            &[1],
        );
        check(&film, &pack, &["a.mp4", "b.mp4"], None, &[0, 1]);
        check(&film, &pack, &["S01E03.mp4"], None, &[]);
        check(
            &film,
            &pack,
            &[
                "Film.mkv",
                "Film S01E01.mkv",
                "Film - Trailer.mkv",
                "Film Sample.mp4",
                "Film Bonus.avi",
                "Film Extras.mkv",
            ],
            Some(0),
            &[0],
        );
        check(&q, &pack, &["S02/S01E03.mp4"], None, &[]);
        check(
            &q,
            &pack,
            &["video.S01E04.mkv", "video.S01E03.mp4", "video.S03E03.mp4"],
            Some(1),
            &[1],
        );
        check(&q, &pack, &["03.mp4", "01.mp4"], Some(0), &[0]);
        check(&q, &pack, &["S02/03.mp4", "S01/03.mkv"], Some(1), &[1]);
        check(&q, &pack, &["03.mp4", "S01E03.mkv"], None, &[0, 1]);
        check(&q, &pack, &["04.mp4", "S01E03-04.mp4"], None, &[]);
    }

    #[test]
    fn group_tags_versions_and_folder_seasons() {
        let first = row([1, 1, 1, 28]);
        for path in [
            "[SubsPlease] Frieren - 03 [1080p] [ABCD1234].mkv",
            "[SubsPlease] Frieren 03 [1080p].mkv",
            "[Group] Frieren [03] [1080p].mkv",
            "Frieren Ep03 [1080p].mkv",
            "Frieren Ep.03.mkv",
            "Frieren [03v2].mkv",
            "Frieren (03) [1080p].mkv",
            "Frieren S01E03.mkv",
            "Frieren S01.E03.mkv",
            "Frieren 1x03.mkv",
            "Frieren - 03v2.mkv",
            "Frieren — 03 [AC-3].MKV",
            "Frieren 1×03.mkv",
            "Frieren 1х03.mkv",
        ] {
            check(&anime(1, 3), &first, &[path], Some(0), &[0]);
        }
        let second = row([2, 2, 1, 12]);
        for path in [
            "Frieren S02 - 03v2 [1080p].mkv",
            "Frieren S02 - 03 [1080p].mkv",
            "Frieren S02 Ep03 [1080p].mkv",
            "[Group] Frieren S02-03v2 [1080p].mkv",
            "Frieren/02/Frieren [03][1080p].mkv",
            "Frieren/Season 2/Frieren - 03.mkv",
            "Frieren/S02/Frieren S02 - 03v2.mkv",
            "Frieren/Сезон 2/Frieren Ep03.mkv",
            "Frieren/2 сезон/Frieren [03].mkv",
            "Frieren/2nd Season/Frieren - 03.mkv",
            r"Frieren\Season 2\Frieren - 03.mkv",
        ] {
            check(&anime(2, 3), &second, &[path], Some(0), &[0]);
        }
        let both = row([1, 2, 1, 28]);
        check(
            &anime(2, 3),
            &both,
            &["Frieren/2/Frieren - 03.mkv"],
            Some(0),
            &[0],
        );
        check(&anime(2, 3), &both, &["Frieren - 03.mkv"], None, &[0]);
    }

    #[test]
    fn resolution_after_a_dash_does_not_hide_the_episode() {
        let q = anime(1, 3);
        let pack = row([1, 1, 1, 28]);
        check(
            &q,
            &pack,
            &["Frieren.S01E03-1080p.mkv", "Frieren.S01E04-1080p.mkv"],
            Some(0),
            &[0],
        );
        check(&q, &pack, &["Frieren S01E03 - 720P.mkv"], Some(0), &[0]);
        check(&q, &pack, &["Frieren.S01E03-04-1080p.mkv"], None, &[]);
        let exact = row([1, 1, 3, 3]);
        check(&q, &exact, &["Frieren.S01E04-1080p.mkv"], None, &[]);
        check(&q, &exact, &["Frieren.S01E04-1080i.mkv"], None, &[]);
    }

    #[test]
    fn long_series_and_resolution_numbers() {
        let series = row([1, 1, 1, 1100]);
        let mut q = query("Ван-Пис", "One Piece", 1999, 1, 1071, true);
        for path in [
            "1071.mkv",
            "One Piece - 1071 [1080p].mkv",
            "[Group] One Piece Ep1071 [1080p].mkv",
            "[Group] One Piece [1071][1080p].mkv",
            "One Piece S01E1071.mkv",
        ] {
            check(&q, &series, &[path], Some(0), &[0]);
        }
        q.episode = 1080;
        for path in ["One Piece - 1080.mkv", "One Piece [1080].mkv"] {
            check(&q, &series, &[path], Some(0), &[0]);
        }
        check(&q, &series, &["One Piece [1080p].mkv"], None, &[0]);
    }

    #[test]
    fn episode_in_anime_release() {
        let q = query("Тетрадь смерти", "Death Note", 2006, 1, 2, true);
        let pack = row([1, 1, 1, 37]);
        for name in [
            "[Group] Death Note - 02 [1080p].mkv",
            "Death.Note.02.mkv",
            "DN - 02v2.mkv",
            "02. Title.mp4",
            "S01E02.mkv",
        ] {
            check(
                &q,
                &pack,
                &[
                    "[Group] Death Note - 01.mkv",
                    name,
                    "Opening - 02.mp4",
                    "Death Note - 03.mkv",
                ],
                Some(1),
                &[1],
            );
        }
        check(&q, &pack, &["Death Note - 02.mkv", "02.mkv"], None, &[0, 1]);
        let q = query("Фрирен", "Sousou no Frieren", 2023, 1, 1, true);
        for name in [
            "Sousou no Frieren - 01.mkv",
            "[AniLiberty] Sousou no Frieren [01][1080p].mkv",
            "[01].mp4",
        ] {
            check(&q, &pack, &["[02].mkv", name], Some(1), &[1]);
        }
        check(
            &q,
            &pack,
            &["[01].mp4", "Sousou no Frieren - 01.mkv"],
            None,
            &[0, 1],
        );
        check(&q, &pack, &["[01][02].mp4"], None, &[]);
    }

    #[test]
    fn reject_anime_extras_and_conflicts_but_offer_ambiguous_matches() {
        let q = anime(1, 3);
        let pack = row([1, 1, 1, 28]);
        check(
            &q,
            &pack,
            &[
                "Frieren - 01.mkv",
                "Frieren - 04.mkv",
                "Frieren - OP.mkv",
                "Frieren - ED1.mkv",
                "Frieren - NCOP.mkv",
                "Frieren - NCED2.mkv",
                "Frieren - Opening - 03.mkv",
                "Frieren - Ending - 03.mkv",
                "Frieren - OVA - 03.mkv",
                "Frieren - Special - 03.mkv",
                "Frieren - Sample - 03.mkv",
                "Frieren - Bonus 03.mkv",
                "Bonus/Frieren - 03.mkv",
                "Specials/Frieren - 03.mkv",
                "Extras/Frieren - 03.mkv",
                "Frieren - 03 [1080p].mkv",
                "Frieren S02E03.mkv",
                "Frieren S01E04.mkv",
            ],
            Some(15),
            &[15],
        );
        for path in [
            "Frieren S01E03 S01E04.mkv",
            "Frieren S01E03 S02E03.mkv",
            "[01][02].mp4",
            "2/Frieren S01E03.mkv",
            "Season 2/Frieren S01E03.mkv",
            "Frieren S02E03.mkv",
            "Frieren - 04.mkv",
            "Frieren S01E03-04.mkv",
        ] {
            check(&q, &pack, &[path], None, &[]);
        }
        check(
            &q,
            &pack,
            &[
                "Frieren - 03 [1080p].mkv",
                "Frieren - 03v2 [720p].mkv",
                "Mystery.mkv",
                "Frieren - 04.mkv",
                "Frieren - OP.mkv",
            ],
            None,
            &[0, 1, 2],
        );
    }

    #[test]
    fn exact_single_file_fallback_and_safe_paths() {
        let q = anime(1, 3);
        let exact = row([1, 1, 3, 3]);
        check(
            &q,
            &exact,
            &[
                "Frieren.mkv",
                "Frieren - OP.mkv",
                "Frieren - Sample 03.mkv",
                "../Frieren - 03.mkv",
            ],
            Some(0),
            &[0],
        );
        check(&q, &row([1, 1, 1, 28]), &["Frieren.mkv"], None, &[0]);
        check(&q, &exact, &["Frieren.mkv", "Frieren - 04.mkv"], None, &[0]);
        let paths = [
            "Frieren - 03 [1080p].mkv",
            "unrecognized.mkv",
            "Frieren - 04.mkv",
            "Frieren - 03.mkv",
            "Frieren - 03.mkv",
            "Frieren - 03.txt",
            "../Frieren - 03.mkv",
            "/abs/Frieren - 03.mkv",
            r"C:\abs\Frieren - 03.mkv",
            r"Season 2\Frieren - 03.mkv",
            "Frieren - OP.mkv",
            "Frieren - Sample - 03.mkv",
            "[Group] Frieren [03][1080p].mkv",
            "Frieren S02E03.mkv",
            "Frieren - 03.mkv",
            "Frieren - 03v2.mkv",
            r"Season 1\Frieren - 03.mkv",
        ]
        .map(String::from);
        let sizes = [
            100, 200, 300, 0, -5, 100, 100, 100, 100, 100, 100, 100, 100, 100, 1, 1, 100,
        ];
        assert_eq!(
            video_candidates(&paths, &sizes, &q, &exact),
            [0, 1, 12, 14, 15, 16]
        );
        assert!(video_candidates(&paths[..2], &sizes[..1], &q, &exact).is_empty());
        assert!(video_candidates(&paths, &sizes, &Query::default(), &exact).is_empty());
        assert!(video_candidates(&[], &[], &q, &exact).is_empty());
    }

    #[test]
    fn bonus_words_must_be_inside_a_whole_title() {
        let movie = query("Меню", "The Menu", 2022, 0, 0, false);
        let series = query(
            "Интервью с вампиром",
            "Interview with the Vampire",
            2022,
            1,
            2,
            false,
        );
        let special = query("Special A", "Special A", 2008, 1, 3, true);
        let pack = row([1, 1, 1, 10]);
        check(
            &movie,
            &pack,
            &[
                "The.Menu.2022.mkv",
                "The.Menu.2022.Trailer.mkv",
                "Extras/The.Menu.2022.mkv",
                "Menu.mkv",
                "The.Menus.2022.mkv",
            ],
            Some(0),
            &[0],
        );
        check(
            &series,
            &pack,
            &[
                "Interview with the Vampire/Interview.with.the.Vampire.S01E02.mkv",
                "Interview.with.the.Vampire.S01E02.Bonus.mkv",
                "Interview with the Vampire/Extras/Interview.with.the.Vampire.S01E02.mkv",
            ],
            Some(0),
            &[0],
        );
        check(
            &special,
            &pack,
            &[
                "Special A/Special A - 03.mkv",
                "Special A/Special A - 03 - NCOP.mkv",
                "Special A/Special A - Special - 03.mkv",
                "Special A/Extras/Special A - 03.mkv",
                "Special A/Special A - OP.mkv",
                "Special - 03.mkv",
                "Specials A - 03.mkv",
            ],
            Some(0),
            &[0],
        );
        assert!(bonus_path("Extras/Film.mkv", &[], false));
        assert!(bonus_path("The.Menu.mkv", &[vec![], vec![]], false));
        assert!(!bonus_path("Film.mkv", &[], false));
    }
}
