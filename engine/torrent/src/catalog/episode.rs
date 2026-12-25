//! Shared parsing of release titles and paths inside a torrent. Folders narrow
//! the allowed seasons, but only the file itself can identify an episode.
use super::{words, Query, Release};
use regex::{Captures, Regex};
use std::sync::LazyLock;

macro_rules! pattern {
    ($expr:literal) => {{
        static RE: LazyLock<Regex> = LazyLock::new(|| Regex::new($expr).unwrap());
        &*RE
    }};
}

type Span = (i32, i32);

#[derive(Default)]
pub(super) struct Marks {
    pub season: Option<Span>,
    pub episode: Option<Span>,
    strong_episode: bool,
    pub conflict: bool,
}

impl Marks {
    fn season(&mut self, (first, last): Span) {
        let span = match self.season {
            Some((lo, hi)) => (first.max(lo), last.min(hi)),
            None => (first, last),
        };
        self.conflict |= span.0 > span.1;
        self.season = Some(span);
    }

    fn episode(&mut self, span: Span, strong: bool) {
        self.conflict |= span.0 > span.1 || self.episode.is_some_and(|other| other != span);
        self.episode = Some(span);
        self.strong_episode |= strong;
    }
}

fn resolution(n: i32) -> bool {
    matches!(n, 240 | 360 | 480 | 540 | 576 | 720 | 1080 | 1440 | 2160)
}

fn technical(n: i32, q: &Query) -> bool {
    // A long-running series can actually have an episode 1080.
    if q.episode > 0 && n == q.episode {
        return false;
    }
    resolution(n) || (1900..=2099).contains(&n) || (q.year > 0 && n == q.year)
}

fn technical_left(text: &str, dash: usize) -> bool {
    let token = text[..dash]
        .rsplit(|c: char| !c.is_alphanumeric())
        .next()
        .unwrap_or("");
    const TECHNICAL: &[&str] = &[
        "aac", "ac", "ac3", "eac", "eac3", "dts", "flac", "mp3", "opus", "vorbis", "hevc", "avc",
        "h264", "h265", "x264", "x265", "vp9", "av1", "web", "webdl", "webrip", "bd", "bdrip",
        "ddp", "dd", "truehd", "atmos", "10bit", "8bit",
    ];
    TECHNICAL.contains(&token) || pattern!(r"^[0-9]{3,4}[pi]$").is_match(token)
}

fn clean(raw: &str) -> String {
    let text: String = raw
        .to_lowercase()
        .chars()
        .map(|ch| match ch {
            '–' | '—' | '−' | '‑' | '‐' | '‒' | '―' | '-' => '-',
            '×' => 'x',
            c if c.is_alphanumeric() => c,
            _ => ' ',
        })
        .collect();
    text.split_whitespace().collect::<Vec<_>>().join(" ")
}

fn normalized(raw: &str) -> String {
    let mut text = clean(raw);
    // Canonicalize "2nd season", "2 сезон", "серия 3" and "2x03" to S/E.
    for (pattern, replacement) in [
        // In S01E03-1080p the dash separates quality, not an episode range.
        (pattern!(r"- *([0-9]{3,4}[pi])\b"), " $1"),
        (
            pattern!(
                r"(^|[ -])([0-9]{1,3})(?:st|nd|rd|th)?(?: *- *(?:й|ий|ый|ой))? +(?:seasons?|сезон\p{L}*)"
            ),
            "${1}s${2}",
        ),
        (
            pattern!(r"(^|[ -])(?:seasons?|сезон\p{L}*) *-? *([0-9]{1,3})"),
            "${1}s${2}",
        ),
        (
            pattern!(
                r"(^|[ -])(?:episodes?|ep|сери[яий]|эпизод\p{L}*|выпуск\p{L}*) *-? *([0-9]{1,5})"
            ),
            "${1}e${2}",
        ),
        (
            pattern!(r"(^| )([0-9]{1,5})(?:v[0-9]+)? +(?:сери[яи]|эпизод\p{L}*)"),
            "${1}e${2}",
        ),
        (
            pattern!(r"(^|[ -])([0-9]{1,2}) *[xх] *([0-9]{1,5})"),
            "${1}s${2}e$3",
        ),
    ] {
        if let std::borrow::Cow::Owned(new) = pattern.replace_all(&text, replacement) {
            text = new;
        }
    }
    text
}

// All numeric capture groups below are limited to five ASCII digits.
fn number(c: &Captures<'_>, i: usize) -> i32 {
    c[i].parse().unwrap()
}

fn span(c: &Captures<'_>, first: usize, last: usize) -> Span {
    let lo = number(c, first);
    (
        lo,
        if c.get(last).is_some() {
            number(c, last)
        } else {
            lo
        },
    )
}

fn consume(text: &mut String, re: &Regex, mut accept: impl FnMut(&str, &Captures<'_>) -> bool) {
    let mut rest = String::new();
    let mut at = 0;
    for c in re.captures_iter(text) {
        let m = c.get(0).unwrap();
        if text[m.end()..].starts_with(char::is_alphanumeric) || !accept(text, &c) {
            continue;
        }
        rest.push_str(&text[at..m.start()]);
        rest.push(' ');
        at = m.end();
    }
    if at > 0 {
        rest.push_str(&text[at..]);
        *text = rest;
    }
}

fn tail_episode(text: &str, q: &Query) -> Option<i32> {
    let value = words(text);
    let title = [words(&q.title), words(&q.original)]
        .into_iter()
        .filter(|title| {
            !title.is_empty()
                && (value == *title
                    || value
                        .strip_prefix(title)
                        .is_some_and(|tail| tail.starts_with(' ')))
        })
        .max_by_key(String::len)?;
    let token = value[title.len()..].split_whitespace().next()?;
    pattern!(r"^([0-9]{1,5})(?:v[0-9]+)?$")
        .captures(token)
        .map(|c| number(&c, 1))
}

impl Marks {
    fn collect(&mut self, raw: &str, q: &Query, file: bool) {
        // Remove the most specific marks first. In a release title S01-03
        // normally means three seasons, but in a filename it denotes S01E03.
        let mut text = normalized(raw);
        consume(
            &mut text,
            pattern!(
                r"(?:^|[ -])s *([0-9]{1,3}) *-? *ep? *([0-9]{1,5})(?:v[0-9]+)?(?: *- *e? *([0-9]{1,5})(?:v[0-9]+)?)?"
            ),
            |_, c| {
                let season = number(c, 1);
                self.season((season, season));
                self.episode(span(c, 2, 3), true);
                true
            },
        );
        consume(
            &mut text,
            pattern!(
                r"(?:^|[ -])s *([0-9]{1,3})( *- *)([0-9]{1,5})(v[0-9]+)?(?: *- *([0-9]{1,5})(?:v[0-9]+)?)?"
            ),
            |_, c| {
                if !file && c.get(4).is_none() && !c[2].contains(' ') {
                    return false;
                }
                let season = number(c, 1);
                self.season((season, season));
                self.episode(span(c, 3, 5), true);
                true
            },
        );
        consume(
            &mut text,
            pattern!(r"(?:^|[ -])s *([0-9]{1,3})(?: *- *s? *([0-9]{1,3}))?"),
            |_, c| {
                self.season(span(c, 1, 2));
                true
            },
        );
        consume(
            &mut text,
            pattern!(
                r"(?:^|[ -])e *([0-9]{1,5})(?:v[0-9]+)?(?: *- *e? *([0-9]{1,5})(?:v[0-9]+)?)?"
            ),
            |_, c| {
                self.episode(span(c, 1, 2), true);
                true
            },
        );
        if !file {
            return;
        }
        consume(
            &mut text,
            pattern!(r"- *([0-9]{1,5})(?:v[0-9]+)?(?: *- *([0-9]{1,5})(?:v[0-9]+)?)?"),
            |s, c| {
                if technical_left(s, c.get(0).unwrap().start()) {
                    return false;
                }
                self.episode(span(c, 1, 2), true);
                true
            },
        );
        if self.episode.is_none() {
            let trim = text.trim();
            let leading = pattern!(r"^([0-9]{1,5})(?:v[0-9]+)?(?: |$)")
                .captures(trim)
                .map(|c| number(&c, 1));
            if let Some(n) = leading
                .filter(|&n| !technical(n, q))
                .or_else(|| tail_episode(trim, q).filter(|&n| !technical(n, q)))
            {
                self.episode((n, n), false);
            }
        }
    }

    fn tag(&mut self, tag: &str, q: &Query) {
        if let Some(c) =
            pattern!(r"^([0-9]{1,5})(?: *v[0-9]+)?(?: *- *([0-9]{1,5})(?: *v[0-9]+)?)?$")
                .captures(&clean(tag))
        {
            let range = span(&c, 1, 2);
            if !technical(range.0, q) && !technical(range.1, q) {
                self.episode(range, true);
            }
        } else {
            self.collect(tag, q, false);
        }
    }

    fn parse(raw: &str, q: &Query, file: bool) -> Self {
        let mut marks = Self::default();
        let tags = pattern!(r"\[([^\]]*)\]|\(([^)]*)\)|\{([^}]*)\}");
        let main = tags.replace_all(raw, |caps: &Captures<'_>| {
            if let Some(tag) = caps.iter().skip(1).flatten().next() {
                marks.tag(tag.as_str(), q);
            }
            " "
        });
        marks.collect(&main, q, file);
        marks
    }

    fn path(name: &str, q: &Query) -> Self {
        let mut parts = name.rsplit('/');
        let file = parts.next().unwrap_or("");
        let base = file.rsplit_once('.').map_or(file, |(base, _)| base);
        let mut marks = Self::parse(base, q, true);
        for folder in parts {
            if let Some(c) = pattern!(r"^[\[(]? *([0-9]{1,3}) *[\])]?$").captures(folder.trim()) {
                let n = number(&c, 1);
                if !resolution(n) {
                    marks.season((n, n));
                }
            } else if let Some(season) = Self::parse(folder, q, false).season {
                marks.season(season);
            }
        }
        marks
    }
}

pub(super) fn title_marks(title: &str) -> Marks {
    Marks::parse(title, &Query::default(), false)
}

#[derive(PartialEq, Eq, Debug)]
pub(super) enum Decision {
    Reject,
    Unknown { marked: bool },
    Match,
}

pub(super) fn classify(name: &str, q: &Query, row: &Release) -> Decision {
    let marks = Marks::path(name, q);
    if marks.conflict {
        return Decision::Reject;
    }
    if q.season == 0 {
        return if marks.season.is_some() || marks.strong_episode {
            Decision::Reject
        } else {
            Decision::Match
        };
    }
    let [mut start, mut end, ..] = row.span;
    let mut ambiguous = false;
    if start > 0 || end > 0 {
        if start == 0 {
            start = end;
        }
        if end == 0 {
            end = start;
        }
        if start > end {
            std::mem::swap(&mut start, &mut end);
        }
        if !(start..=end).contains(&q.season) && marks.season != Some((q.season, q.season)) {
            return Decision::Reject;
        }
        ambiguous = start != end;
    }
    if let Some((lo, hi)) = marks.season {
        if !(lo..=hi).contains(&q.season) {
            return Decision::Reject;
        }
        ambiguous = lo != hi;
    }
    if let Some(range) = marks.episode {
        if range != (q.episode, q.episode) {
            return Decision::Reject;
        }
        if !ambiguous {
            return Decision::Match;
        }
    }
    Decision::Unknown {
        marked: marks.season.is_some() || marks.episode.is_some(),
    }
}
