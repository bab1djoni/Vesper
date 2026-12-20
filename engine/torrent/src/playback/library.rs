//! Library decisions only. Clients retain their original file formats and opaque
//! film/source objects. A returned index always refers to the same input snapshot.
use serde_json::{json, Value};
use std::cmp::Reverse;
use std::collections::{HashMap, HashSet};

const HISTORY_LIMIT: usize = 500;
const WINDOWS_MIN_MS: f64 = 5_000.0;
const ANDROID_MIN_MS: f64 = 1_200.0;

pub(super) fn handle(input: &Value) -> Option<Value> {
    match input["op"].as_str()? {
        "library.limits" => {
            Some(json!({"history": HISTORY_LIMIT, "windowsMinMs": WINDOWS_MIN_MS as u64}))
        }
        "library.tv" => super::tv_history::change(input),
        "library.progress" => progress(input),
        "library.edit" => edit(input),
        "library.history" => history(input),
        "library.completed" => completed(input),
        "library.bookmark" => bookmark(input),
        "library.reset" => reset(input),
        "library.torrentPosition" => torrent_position(input),
        "library.torrentCheckpoint" => torrent_checkpoint(input),
        _ => None,
    }
}

fn finished(position: f64, duration: f64) -> bool {
    duration > 0.0 && position >= duration * 0.97
}

fn progress(input: &Value) -> Option<Value> {
    let pos = input["position"].as_f64()?;
    let duration = input["duration"].as_f64()?;
    let kind = input["kind"].as_str()?;
    let (save, done) = match kind {
        // The Mac stores seconds and can resume a stream of unknown length.
        "macos" => (pos > 0.0 && duration >= 0.0, finished(pos, duration)),
        "windows" => {
            let done = finished(pos, duration);
            (duration > 0.0 && (done || pos >= WINDOWS_MIN_MS), done)
        }
        // Android receives an explicit end event. A negative site time means
        // "started, clock unavailable": update the route but keep its position.
        "direct" if input["ready"] != true || input["failed"] == true => {
            return Some(json!({"save":false}));
        }
        kind @ ("android" | "site" | "direct") => {
            let ended = input["ended"].as_bool()?;
            (
                ended || pos >= ANDROID_MIN_MS || (kind == "site" && pos < 0.0),
                ended,
            )
        }
        _ => return None,
    };
    let resume = if !save || done {
        json!(0)
    } else if kind == "windows" {
        // Leave the final second to the player. Legacy positions may be fractional.
        json!(pos.min((duration - 1000.0).max(0.0)).round_ties_even() as i64)
    } else {
        input["position"].clone()
    };
    Some(json!({"save":save, "finished":done, "resume":resume}))
}

// Toggle a favorite, forget a track, or move an updated track to the front.
// Keep all other records verbatim, including unknown/legacy source details.
fn edit(input: &Value) -> Option<Value> {
    let keys = input["keys"].as_array()?;
    let key = input["key"].as_str()?;
    let (insert, limit) = match input["action"].as_str()? {
        "favorite" => (!keys.iter().any(|k| k == key), usize::MAX),
        "forget" => (false, usize::MAX),
        "record" => (true, HISTORY_LIMIT - 1),
        _ => return None,
    };
    let keep: Vec<_> = keys
        .iter()
        .enumerate()
        .filter_map(|(i, k)| (k != key).then_some(i))
        .take(limit)
        .collect();
    Some(json!({"insert":insert, "keep":keep}))
}

fn row_finished(row: &Value) -> bool {
    row["finished"].as_bool().unwrap_or_else(|| {
        finished(
            row["position"].as_f64().unwrap_or(0.0),
            row["duration"].as_f64().unwrap_or(0.0),
        )
    })
}

fn history(input: &Value) -> Option<Value> {
    let rows = input["rows"].as_array()?;
    let watching = input["watching"].as_bool()?;
    let limit = if input["android"] == true {
        usize::MAX
    } else {
        HISTORY_LIMIT
    };
    let mut order: Vec<_> = (0..rows.len()).collect();
    // Equal timestamps preserve input order. Mac history is already newest first.
    order.sort_by_key(|&i| Reverse(rows[i]["stamp"].as_i64().unwrap_or_default()));
    let mut tracks = HashSet::new();
    let mut titles = HashSet::new();
    let indices: Vec<_> = order
        .into_iter()
        .filter(|&i| {
            let row = &rows[i];
            row["hidden"] != true && row["id"].as_str().is_some_and(|id| tracks.insert(id))
        })
        .take(limit)
        .filter(|&i| {
            if !watching {
                return true;
            }
            let row = &rows[i];
            let id = row["film"].as_str().or_else(|| row["id"].as_str());
            // Only the most recent track of each title controls Continue Watching.
            titles.insert(id)
                && !row_finished(row)
                && (row["position"].as_f64().unwrap_or_default() > 0.0 || row["site"] == true)
        })
        .collect();
    Some(json!({"indices":indices}))
}

fn completed(input: &Value) -> Option<Value> {
    let mut watched = HashMap::<&str, HashSet<(i64, i64)>>::new();
    for row in input["rows"]
        .as_array()?
        .iter()
        .filter(|row| row_finished(row))
    {
        let tracks = watched.entry(row["id"].as_str()?).or_default();
        if row["perEpisode"] != false {
            tracks.insert((row["season"].as_i64()?, row["episode"].as_i64()?));
        }
    }
    let mut ids = Vec::new();
    for film in input["films"].as_array()? {
        let id = film["id"].as_str()?;
        let Some(tracks) = watched.get(id) else {
            continue;
        };
        // A regular series may still get new seasons. For anime, require a
        // known episode count from the current card and the same season.
        if film["series"] == true {
            let total = film["total"].as_i64()?;
            let season = film["season"].as_i64()?;
            if film["anime"] != true
                || total <= 0
                || total as u64 > tracks.len() as u64
                || !(1..=total).all(|episode| tracks.contains(&(season, episode)))
            {
                continue;
            }
        }
        ids.push(id);
    }
    Some(json!({"ids":ids}))
}

// The TV keeps a separate clock per torrent release. Ignore a stale active
// torrent after another source has updated the main history.
fn bookmark(input: &Value) -> Option<Value> {
    let active = input["active"].as_str()?;
    let (item, route, clock) =
        if !active.is_empty() && input["stamp"].as_i64()? == input["last"].as_i64()? {
            (active, "remote", &input["remote"])
        } else {
            let route = input["route"].as_str()?;
            (
                "",
                route,
                if route == "site" {
                    &input["site"]
                } else {
                    &input["local"]
                },
            )
        };
    let pos = clock["position"].as_i64()?;
    let dur = clock["duration"].as_i64()?;
    let done = clock["finished"].as_bool()?;
    let fraction = if dur > 0 {
        (pos as f64 / dur as f64).clamp(0.0, 1.0)
    } else {
        0.0
    };
    Some(json!({"item":item,"route":route,"position":pos,"finished":done,"fraction":fraction}))
}

// Keep legacy release-only bookmarks. Selecting another file inside a
// previously saved pack must never seek to the old file's position.
fn torrent_position(input: &Value) -> Option<Value> {
    // Desktop clients keep a file index, TV keeps index + size + name.
    let known =
        |file: &Value| file.as_u64().is_some() || file.as_str().is_some_and(|s| !s.is_empty());
    let saved = &input["saved"];
    let selected = &input["selected"];
    let changed = known(saved) && known(selected) && saved != selected;
    Some(json!({"position":if changed {json!(0)} else {input["position"].clone()}}))
}

fn torrent_checkpoint(input: &Value) -> Option<Value> {
    if input["started"] != true {
        return Some(json!({"save":false}));
    }
    let ended = input["ended"] == true;
    // A committed remote-control seek is authoritative during rebuffering.
    // A startup failure or a stalled read by itself is not a new checkpoint.
    let position = if ended || input["ready"] == true {
        input["position"].as_i64()?
    } else if input["buffering"] == true {
        input["seek"].as_i64()?
    } else {
        return Some(json!({"save":false}));
    };
    if !ended && (position as f64) < ANDROID_MIN_MS {
        return Some(json!({"save":false}));
    }
    let studio = input["studio"].as_str().unwrap_or_default();
    let studio = if studio.encode_utf16().count() > 72
        || studio.contains("://")
        || studio.to_ascii_lowercase().contains("magnet:")
    {
        ""
    } else {
        studio
    };
    Some(
        json!({"save":true, "resume":if ended {0} else {position}, "finished":ended,
        "studio":studio, "track":input["track"].as_u64().unwrap_or_default(),
        "file":input["file"].as_str().unwrap_or_default()}),
    )
}

fn reset(input: &Value) -> Option<Value> {
    let film = input["id"].as_str()?;
    let remote = input["remote"].as_bool()?;
    let mut remove = Vec::new();
    if !film.is_empty() {
        for key in input["keys"].as_array()? {
            let Some((kind, value)) = key.as_str()?.split_once(':') else {
                continue;
            };
            let exact = value == film;
            let track = exact
                || value
                    .strip_prefix(film)
                    .is_some_and(|tail| tail.starts_with(':'));
            let matches = if remote {
                track
            } else {
                match kind {
                    "last" | "hidden" | "ep" | "route" | "webPos" | "webDur" | "webDone" => exact,
                    "pos" | "dur" | "done" | "fileKey" | "directPick" | "directId"
                    | "animeHeight" => track,
                    _ => false,
                }
            };
            if matches {
                remove.push(key);
            }
        }
    }
    Some(json!({"remove":remove}))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn thresholds_and_clock_units_follow_the_original_stores() {
        let checkpoint = |kind, position, duration, ended| {
            progress(&json!({"kind":kind,"position":position,"duration":duration,"ended":ended}))
                .unwrap()
        };
        assert_eq!(checkpoint("macos", 0.25, 0, false)["resume"], 0.25);
        assert_eq!(checkpoint("macos", 97.0, 100, false)["resume"], 0);
        assert_eq!(checkpoint("windows", 10_000.0, 0, false)["save"], false);
        assert_eq!(
            checkpoint("windows", 4_999.0, 100_000, false)["save"],
            false
        );
        assert_eq!(checkpoint("windows", 5_000.0, 100_000, false)["save"], true);
        assert_eq!(checkpoint("windows", 980.0, 1_000, false)["finished"], true);
        assert_eq!(checkpoint("windows", 9000.0, 9_500, false)["resume"], 8500);
        assert_eq!(checkpoint("windows", 5500.5, 9_500, false)["resume"], 5500);
        assert_eq!(checkpoint("android", 1199.0, 2_000, false)["save"], false);
        assert_eq!(checkpoint("android", 1200.0, 2_000, false)["save"], true);
        assert_eq!(
            checkpoint("android", 1999.0, 2_000, false)["finished"],
            false
        );
        assert_eq!(checkpoint("android", 100.0, 2_000, true)["resume"], 0);
        assert_eq!(checkpoint("site", -1.0, 0, false)["save"], true);
    }

    #[test]
    fn edits_preserve_other_episodes_and_do_not_limit_favorites() {
        let mut keys: Vec<String> = (0..510).map(|i| format!("show:1:{i}")).collect();
        keys.push("show:1:0".into());
        let mut req = json!({"keys":keys,"key":"show:1:0","action":"record"});
        let record = edit(&req).unwrap();
        assert_eq!(record["keep"].as_array().unwrap().len(), HISTORY_LIMIT - 1);
        assert_eq!(record["keep"][0], 1);
        assert_eq!(record["insert"], true);
        req["action"] = json!("favorite");
        let removed = edit(&req).unwrap();
        assert_eq!(removed["insert"], false);
        assert_eq!(removed["keep"].as_array().unwrap().len(), 509);
        req["key"] = json!("new");
        assert_eq!(edit(&req).unwrap()["insert"], true);
    }

    #[test]
    fn latest_completion_hides_earlier_episodes_only_on_the_continue_shelf() {
        let mut req = json!({"watching":true,"rows":[
            {"id":"a:1","film":"a","stamp":5,"position":10},
            {"id":"b","stamp":3,"site":true},
            {"id":"a:2","film":"a","stamp":7,"finished":true},
            {"id":"c","stamp":9,"hidden":true,"position":10},
            {"id":"d","stamp":7,"position":6,"duration":10},
            {"id":"d","stamp":7,"finished":true}
        ]});
        assert_eq!(history(&req).unwrap()["indices"], json!([4, 1]));
        req["watching"] = json!(false);
        assert_eq!(history(&req).unwrap()["indices"], json!([2, 4, 0, 1]));
    }

    #[test]
    fn completion_requires_all_known_episodes_in_the_same_season() {
        let mut req = json!({"films":[{"id":"a","series":true,"anime":true,"season":1,"total":2}],
        "rows":[
            {"id":"a","season":1,"episode":1,"finished":true},
            {"id":"a","season":2,"episode":2,"finished":true},
            {"id":"a","season":1,"episode":2,"finished":true,"perEpisode":false}
        ]});
        assert_eq!(completed(&req).unwrap()["ids"], json!([]));
        req["rows"][2]["perEpisode"] = json!(true);
        assert_eq!(completed(&req).unwrap()["ids"], json!(["a"]));
        req["films"][0]["total"] = json!(3);
        assert_eq!(completed(&req).unwrap()["ids"], json!([]));
    }

    #[test]
    fn switching_away_from_a_torrent_preserves_independent_clocks() {
        let mut req = json!({"active":"f:1:1","last":9,"stamp":9,"route":"site",
            "remote":{"position":25,"duration":100,"finished":false},
            "site":{"position":0,"duration":0,"finished":true},
            "local":{"position":80,"duration":100,"finished":false}});
        let stream = bookmark(&req).unwrap();
        assert_eq!(stream["route"], "remote");
        assert_eq!(stream["fraction"], 0.25);
        req["last"] = json!(10);
        let site = bookmark(&req).unwrap();
        assert_eq!(site["item"], "");
        assert_eq!(site["finished"], true);
        req["route"] = json!("direct");
        assert_eq!(bookmark(&req).unwrap()["position"], 80);
    }

    #[test]
    fn reset_keeps_links_favorites_and_similar_ids() {
        let req = json!({"id":"film","remote":false,"keys":[
            "pos:film:1:2","ep:film","fav:film","link:film","pos:film2:1:2","webPos:film","other"
        ]});
        assert_eq!(
            reset(&req).unwrap()["remove"],
            json!(["pos:film:1:2", "ep:film", "webPos:film"])
        );
    }

    #[test]
    fn different_torrent_file_never_inherits_a_seek_or_overwrites_a_good_bookmark_on_failure() {
        let mut resume = json!({"selected":"1|500|first","saved":"1|500|first","position":80000});
        assert_eq!(torrent_position(&resume).unwrap()["position"], 80000);
        resume["selected"] = json!("1|600|second");
        assert_eq!(torrent_position(&resume).unwrap()["position"], 0);
        let mut save = json!({"started":false,"ready":false,"buffering":true,"file":"1|600|second",
            "studio":"Вторая", "track":2, "position":10000,"seek":20500});
        assert_eq!(torrent_checkpoint(&save).unwrap(), json!({"save":false}));
        save["started"] = json!(true);
        assert_eq!(
            torrent_checkpoint(&save).unwrap(),
            json!({"save":true,"resume":20500,"finished":false,
            "file":"1|600|second","studio":"Вторая","track":2})
        );
        save["seek"] = json!(-1);
        assert_eq!(torrent_checkpoint(&save).unwrap(), json!({"save":false}));
        save["ready"] = json!(true);
        save["studio"] = json!("https://example.invalid/");
        assert_eq!(torrent_checkpoint(&save).unwrap()["studio"], "");
    }
}
