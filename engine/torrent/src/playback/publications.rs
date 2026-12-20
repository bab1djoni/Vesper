//! Publication planning shared by the engine and the desktop playback ABI.
use regex::Regex;
use std::collections::HashSet;
use std::sync::LazyLock;

pub(crate) fn rank(minutes: i32, seconds: i32) -> u8 {
    if minutes <= 0 {
        return 0;
    }
    if seconds <= 0 {
        return 1;
    }
    let minutes = i64::from(minutes);
    if (i64::from(seconds) - minutes * 60).abs() > 900.max(minutes * 12) {
        2
    } else {
        0
    }
}

#[derive(serde::Deserialize)]
pub(crate) struct Candidate<'a> {
    pub provider: &'a str,
    pub key: &'a str,
    pub voice: &'a str,
    pub seconds: i32,
}

pub(crate) fn plan(rows: &[Candidate<'_>], minutes: i32, mobile: bool) -> Vec<Vec<usize>> {
    let mut seen = HashSet::new();
    let mut order: Vec<_> = (0..rows.len())
        .filter(|&i| seen.insert((rows[i].provider, rows[i].key)))
        .collect();
    // A mobile publication only discloses its voice after extraction.
    if mobile {
        return order.into_iter().take(6).map(|i| vec![i]).collect();
    }
    order.sort_by_key(|&i| rank(minutes, rows[i].seconds));
    static SEPARATOR: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"[^\p{L}\p{Nd}]+").unwrap());
    let mut groups: Vec<(String, Vec<usize>)> = Vec::new();
    for i in order {
        let voice = rows[i].voice.to_lowercase().replace('ё', "е");
        let voice = SEPARATOR.replace_all(&voice, " ");
        let voice = voice.trim();
        if let Some((_, group)) = groups.iter_mut().find(|(k, _)| k == voice) {
            if group.len() < 3 {
                group.push(i);
            }
        } else if groups.len() < 4 {
            groups.push((voice.into(), vec![i]));
        }
    }
    groups.into_iter().map(|(_, rows)| rows).collect()
}

#[derive(serde::Deserialize)]
pub(crate) struct Resolved<'a> {
    pub provider: &'a str,
    pub key: &'a str,
    pub seconds: i32,
    pub height: i32,
    pub link: usize,
}

pub(crate) fn order(rows: &[Resolved<'_>], minutes: i32, tv: bool) -> Vec<usize> {
    let mut order: Vec<_> = (0..rows.len()).collect();
    order.sort_by_key(|&i| {
        (
            rank(minutes, rows[i].seconds),
            std::cmp::Reverse(rows[i].height),
        )
    });
    let mut links = HashSet::new();
    let mut publications = HashSet::new();
    order.retain(|&i| {
        let row = &rows[i];
        if !links.insert(row.link) {
            return false;
        }
        // Mosfilm and the general index can sign different links for the same RUTUBE video.
        let owner = match row.provider {
            "rutube" | "mosfilm" | "RUTUBE" | "Мосфильм" => "rutube",
            "ok" | "ОК" => "ok",
            other if tv => other,
            _ => return true,
        };
        publications.insert((owner, row.key, row.height))
    });
    order
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn reissued_links_and_desktop_names_preserve_the_best_cut() {
        let row = |provider, seconds, height, link| Resolved {
            provider,
            key: "42",
            seconds,
            height,
            link,
        };
        let rows = [
            row("rutube", 12000, 1080, 0),
            row("Мосфильм", 6000, 1080, 1),
            row("ok", 6000, 720, 2),
            row("ОК", 6000, 1080, 3),
            row("archive", 6000, 720, 2),
        ];
        assert_eq!(order(&rows, 100, false), [1, 3, 2]);
    }

    #[test]
    fn mobile_keeps_independent_hints_and_voice_candidates_are_bounded() {
        let records = [
            ("a", "Ёж-1", 12000),
            ("b", "еж 1", 6000),
            ("c", "ЕЖ 1", 0),
            ("d", "еж 1", 6000),
            ("e", "2", 6000),
            ("f", "3", 6000),
            ("g", "4", 6000),
            ("h", "5", 6000),
            ("a", "6", 6000),
        ];
        let rows: Vec<_> = records
            .iter()
            .map(|&(key, voice, seconds)| Candidate {
                provider: "ok",
                key,
                voice,
                seconds,
            })
            .collect();
        assert_eq!(
            plan(&rows, 100, true),
            vec![vec![0], vec![1], vec![2], vec![3], vec![4], vec![5]]
        );
        assert_eq!(
            plan(&rows, 100, false),
            vec![vec![1, 3, 2], vec![4], vec![5], vec![6]]
        );
        assert_eq!(rank(100, 7200), 0);
        assert_eq!(rank(100, 7201), 2);
        assert_eq!(rank(0, 0), 0);
    }
}
