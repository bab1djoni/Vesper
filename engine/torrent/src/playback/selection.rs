//! Selection works on stable metadata. A URL (signed or local to a player
//! session) never needs to cross this boundary. Indexes refer to input order.
use serde::Deserialize;
use serde_json::{json, Value};

mod voices;

#[derive(Default, Deserialize)]
#[serde(default)]
struct Stream<'a> {
    provider: Option<&'a str>,
    voice: Option<&'a str>,
    height: i32,
    identity: Option<&'a str>,
    key: Option<&'a str>,
    preference: Option<&'a str>,
    rank: i32,
    torrent: bool,
}

fn index(i: Option<usize>) -> Value {
    json!({ "index": i.map_or(-1, |n| n as i64) })
}

fn tier(height: i64) -> i32 {
    match height {
        1800.. => 2160,
        1260.. => 1440,
        900.. => 1080,
        600.. => 720,
        420.. => 480,
        300.. => 360,
        200.. => 240,
        1.. => 144,
        _ => 0,
    }
}

// Older TV records encode the voice inline. It can contain further pipes.
fn direct_pick(preference: &str) -> Option<Stream<'_>> {
    let mut parts = preference.splitn(3, '|');
    Some(Stream {
        provider: Some(parts.next()?),
        height: parts.next()?.parse().ok()?,
        voice: Some(parts.next()?),
        ..Default::default()
    })
}

fn tv_publication(identity: &str) -> Option<&str> {
    let (publication, height) = identity.rsplit_once(':')?;
    height.parse::<i32>().ok()?;
    let (_, key) = publication.split_once(':')?;
    (!key.is_empty()).then_some(publication)
}

fn resume(input: &Value, rows: &[Stream<'_>]) -> Option<usize> {
    let complete = input["complete"].as_bool()?;
    let publication = input["identity"].as_str();
    let saved = if let Some(preference) = input["saved"].as_str() {
        direct_pick(preference)?
    } else {
        Stream::deserialize(&input["saved"]).ok()?
    };
    let saved_publication = publication.and_then(tv_publication);
    let mut nearest = None;
    let mut distance = (true, u32::MAX);
    for (i, row) in rows.iter().enumerate() {
        let same_publication = saved_publication.is_some()
            && saved_publication == row.identity.and_then(tv_publication);
        if row.provider != saved.provider && !same_publication {
            continue;
        }
        // Older desktop records lack a publication key. Preserve the old
        // provider + voice + height matching rule for those records.
        let changed = if saved_publication.is_some() {
            !same_publication
        } else {
            saved.key.is_some() && saved.key != row.key
        };
        if let Some(id) = publication {
            // TV stores a publication ID as well as a quality. A recut with
            // the same height is not an exact match, even with the same voice.
            if row.voice.map(str::to_lowercase) != saved.voice.map(str::to_lowercase) {
                continue;
            }
            if !id.is_empty() && row.identity == Some(id) {
                return Some(i);
            }
            if row.rank == 2 {
                continue;
            }
        } else if row.voice != saved.voice {
            continue;
        } else if !changed && row.height == saved.height {
            return Some(i);
        }
        let delta = (changed, row.height.abs_diff(saved.height));
        if complete && (nearest.is_none() || delta < distance) {
            nearest = Some(i);
            distance = delta;
        }
    }
    nearest
}

fn ordered(input: &Value, rows: &[Stream<'_>]) -> Vec<usize> {
    let filter = input["filter"].as_str();
    let limit = input["limit"].as_i64();
    let saved = input["saved"].as_str();
    let mut order: Vec<_> = (0..rows.len())
        .filter(|&i| filter.is_none() || rows[i].provider == filter)
        .collect();
    order.sort_by_key(|&i| {
        let row = &rows[i];
        // Without a quality limit preserve the provider's original order
        // inside each duration / last working choice group.
        let over = limit.is_some_and(|max| i64::from(row.height) > max);
        let previous = saved.is_some() && row.preference == saved;
        let height = i64::from(row.height);
        let resolution = match limit {
            None => 0,
            Some(_) if over => height,
            Some(_) => -height,
        };
        (row.rank, over, !previous, resolution)
    });
    order
}

fn best(rows: &[Stream<'_>], quality: i64) -> Option<usize> {
    // TV service links and anime quality switches also allow unknown
    // resolution and torrent links, at lower priority than direct playback.
    rows.iter()
        .enumerate()
        .min_by_key(|(_, row)| {
            let height = i64::from(row.height);
            let penalty = match height {
                0 => 10_000,
                h if h > quality => 5_000 + h - quality,
                h => quality - h,
            };
            penalty + if row.torrent { 100_000 } else { 0 }
        })
        .map(|(i, _)| i)
}

fn release(input: &Value) -> Option<usize> {
    let id = input["id"].as_str().filter(|s| !s.is_empty())?;
    // Multiple studio rows can represent one release on Windows.
    input["rows"]
        .as_array()?
        .iter()
        .enumerate()
        .filter(|(_, row)| row["id"].as_str() == Some(id))
        .min_by_key(|(_, row)| row["voice"] != input["voice"])
        .map(|(i, _)| i)
}

pub(super) fn handle(input: &Value) -> Option<Value> {
    let op = input["op"].as_str()?;
    Some(match op {
        "selection.route" => {
            let (tab, position) = match input["route"].as_str() {
                Some("site") if input["anime"] != true => ("site", 1),
                Some("torrent" | "torrents") => ("torrents", 2),
                _ => ("online", 0),
            };
            json!({"tab":tab,"index":position})
        }
        "selection.tier" => json!({"height":tier(input["height"].as_i64()?)}),
        "selection.release" => index(release(input)),
        "selection.resume" | "selection.order" | "selection.best" => {
            let rows = Vec::<Stream>::deserialize(&input["rows"]).ok()?;
            match op {
                "selection.resume" => index(resume(input, &rows)),
                "selection.order" => json!({"order":ordered(input, &rows)}),
                _ => index(best(
                    &rows,
                    i64::from(i32::try_from(input["limit"].as_i64()?).ok()?),
                )),
            }
        }
        _ => return voices::handle(input),
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn exact_first_wait_for_complete_and_never_switch_voices() {
        let mut request = json!({"op":"selection.resume","complete":false,
            "saved":{"provider":"tsm","voice":"TSM","height":1080},
            "rows":[{"provider":"other","voice":"TSM","height":1080},
                    {"provider":"tsm","voice":"other","height":1080},
                    {"provider":"tsm","voice":"TSM","height":720}]});
        assert_eq!(handle(&request), Some(index(None)));
        request["complete"] = json!(true);
        assert_eq!(handle(&request), Some(index(Some(2))));
        request["complete"] = json!(false);
        let saved = request["saved"].clone();
        request["rows"].as_array_mut().unwrap().push(saved);
        assert_eq!(handle(&request), Some(index(Some(3))));
    }

    #[test]
    fn prefer_the_same_publication_even_if_another_cut_has_the_original_quality() {
        let mut request = json!({"op":"selection.resume","complete":false,
            "saved":{"provider":"ОК","voice":"Дубляж","height":1080,"key":"123"},
            "rows":[{"provider":"ОК","voice":"Дубляж","height":1080,"key":"321"},
                    {"provider":"ОК","voice":"Дубляж","height":720,"key":"123"}]});
        assert_eq!(handle(&request), Some(index(None)));
        request["complete"] = json!(true);
        assert_eq!(handle(&request), Some(index(Some(1))));
        request["saved"]["key"] = Value::Null;
        assert_eq!(handle(&request), Some(index(Some(0))));
    }

    #[test]
    fn tv_prefers_exact_cut_and_does_not_resume_a_pack() {
        let mut request = json!({"op":"selection.resume","saved":"OK|720|голос|1",
            "identity":"OK:one:720","complete":false,
            "rows":[{"provider":"OK","voice":"Голос|1","height":720,"rank":2},
                    {"provider":"OK","voice":"Голос|1","height":480}]});
        assert_eq!(handle(&request), Some(index(None)));
        request["complete"] = json!(true);
        assert_eq!(handle(&request), Some(index(Some(1))));
        request["rows"][0]["identity"] = request["identity"].clone();
        assert_eq!(handle(&request), Some(index(Some(0))));
        request["saved"] = json!("OK|?|Голос");
        assert_eq!(handle(&request), Some(index(None)));
    }

    #[test]
    fn tv_keeps_the_publication_when_its_saved_height_disappears() {
        let mut request = json!({"op":"selection.resume","saved":"OK|720|Дубляж",
            "identity":"OK:part:one:720","complete":false,
            "rows":[{"provider":"OK","voice":"Дубляж","height":720,"identity":"OK:part:two:720"},
                    {"provider":"OK","voice":"Дубляж","height":480,"identity":"OK:part:one:480"}]});
        assert_eq!(handle(&request), Some(index(None)));
        request["complete"] = json!(true);
        assert_eq!(handle(&request), Some(index(Some(1))));
        request["rows"][1]["rank"] = json!(2);
        assert_eq!(handle(&request), Some(index(Some(0))));
    }

    #[test]
    fn runtime_then_limit_then_last_choice_and_quality() {
        let request = json!({"op":"selection.order","limit":1080,"saved":"x",
            "rows":[{"height":720,"preference":"x"},{"height":1080},
                    {"height":1080,"rank":2},{"height":2160},{"height":480}]});
        assert_eq!(handle(&request), Some(json!({"order":[0,1,4,3,2]})));
        assert_eq!(tier(1072), 1080);
        assert_eq!(tier(0), 0);
        assert_eq!(
            handle(&json!({"op":"selection.best","limit":720,
            "rows":[{"height":720,"torrent":true},{"height":1080},{"height":480}]})),
            Some(index(Some(2)))
        );
    }

    #[test]
    fn torrent_resume_never_substitutes_a_different_release() {
        let mut request = json!({"op":"selection.release","id":"a","voice":"SENU",
            "rows":[{"id":"b","voice":"SENU"},{"id":"a","voice":"TSM"},{"id":"a","voice":"SENU"}]});
        assert_eq!(handle(&request), Some(index(Some(2))));
        request["id"] = json!("missing");
        assert_eq!(handle(&request), Some(index(None)));
    }
}
