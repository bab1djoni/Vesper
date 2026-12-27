//! Stateless decisions. Callers hold the queue or file lock across plan + commit.
//! Playlist references are ephemeral. File paths and platform handles stay native.
use serde_json::{json, Value};
#[path = "cache_policy.rs"]
mod cache_policy;
#[path = "manifest.rs"]
mod manifest;
use cache_policy::{block, slot, variant_order, Variant, MAX_CACHE, MIB};

fn cache(input: &Value) -> Option<Value> {
    let free = input["free"].as_u64()?;
    let tv = input["tv"].as_bool().unwrap_or(false);
    let low = tv && (input["lowRam"].as_bool()? || input["heapMiB"].as_u64()? <= 192);
    let limit = if tv { 768 * MIB } else { MAX_CACHE };
    let capacity = if free < 256 * MIB {
        0
    } else {
        limit.min(free / 8)
    };
    Some(json!({
        "capacity":capacity, "aheadMs":cache_policy::AHEAD_MS, "historyMs":cache_policy::HISTORY_MS, "usable":free >= 128 * MIB,
        "fragment":2 * MIB, "buffer":if low {32 * MIB} else {48 * MIB},
        "backMs":if low {10000} else {25000}, "minMs":12000, "maxMs":33000,
        "startMs":1000, "restartMs":2200,
    }))
}

fn transition(input: &Value) -> Option<Value> {
    let previous = input["state"].as_str()?;
    let next = input["next"].as_str()?;
    let accepted = match previous {
        "Completed" | "Canceled" | "Failed" => false,
        "Finalizing" => matches!(next, "Completed" | "Canceled" | "Failed"),
        "Waiting" | "Preparing" | "Downloading" => matches!(
            next,
            "Preparing"
                | "Waiting"
                | "Downloading"
                | "Finalizing"
                | "Completed"
                | "Canceled"
                | "Failed"
        ),
        _ => return None,
    };
    let received = input["received"].as_i64().unwrap_or(0).max(0);
    let total = input["total"].as_i64().unwrap_or(0).max(0);
    let percent = if total > 0 {
        (received as f64 * 100.0 / total as f64).min(100.0)
    } else {
        0.0
    };
    Some(json!({"accepted":accepted,"received":received,"total":total,"percent":percent}))
}

pub(super) fn handle(input: &Value) -> Option<Value> {
    match input["op"].as_str()? {
        "downloads.begin" => {
            // Encoding each component separately avoids ambiguous concatenation.
            let key = json!([
                input["torrent"].as_bool()?,
                input["film"].as_str()?,
                input["season"].as_i64()?,
                input["episode"].as_i64()?,
                input["source"].as_str()?
            ])
            .to_string();
            let duplicate = input["active"].as_array()?.iter().any(|k| k == &key);
            Some(json!({"key":key, "accepted":!duplicate}))
        }
        "downloads.transition" => transition(input),
        "downloads.cache" => cache(input),
        "downloads.rewind" => Some(match super::rewind::rewrite(input["text"].as_str()?) {
            Ok((manifest, segments)) => json!({"manifest":manifest,"segments":segments}),
            Err(reason) => json!({"error":reason}),
        }),
        "downloads.space" => {
            let free = input["free"].as_u64()?;
            // Unknown lengths use one write window, checked again as data arrives.
            let bytes = match input["bytes"].as_u64()? {
                0 => 4 << 20,
                known => known,
            };
            // Remux writes a second file while the input is still present.
            let overhead = if input["remux"] == true {
                bytes / 20
            } else {
                0
            };
            let needed = bytes.saturating_add(overhead);
            Some(json!({"allowed":free>=needed,"needed":needed}))
        }
        "downloads.manifest" => {
            let text = input["text"].as_str()?;
            let height = input["height"].as_i64()?.max(0).try_into().ok()?;
            Some(match manifest::parse(text, height) {
                Ok(value) => serde_json::to_value(value).ok()?,
                Err(error) => json!({"error":error,"unsupported":manifest::unsupported(error)}),
            })
        }
        "downloads.limits" => Some(json!({"direct":64_u64 << 30,"hls":cache_policy::HLS_LIMIT})),
        "downloads.range" => {
            let start = input["start"].as_u64()?;
            let end = input["end"].as_u64()?;
            let length = input["length"].as_u64()?;
            let range = input["range"].as_str().unwrap_or_default();
            let total = cache_policy::check_range(range, start, end, length)
                .ok()
                .filter(|_| {
                    cache_policy::same_entity(input["expected"].as_str(), input["etag"].as_str())
                });
            Some(json!({"total":total}))
        }
        "downloads.block" => {
            let (start, end) = block(input["offset"].as_u64()?, input["length"].as_u64()?);
            Some(json!({"start":start,"end":end}))
        }
        "downloads.slot" => {
            let (start, evict_before) = slot(
                input["cursor"].as_u64()?,
                input["capacity"].as_u64()?,
                input["size"].as_u64()?,
            )?;
            Some(json!({"start":start,"evictBefore":evict_before}))
        }
        "downloads.variants" => {
            let variants: Vec<Variant> = serde_json::from_value(input["variants"].clone()).ok()?;
            let height = input["height"].as_i64()?.max(0).try_into().ok()?;
            Some(json!({"order":variant_order(&variants,height)}))
        }
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn disk_checks_include_the_new_container_without_counting_input_twice() {
        let allowed = |bytes: u64, free: u64, remux: bool| {
            handle(&json!({"op":"downloads.space","free":free,"bytes":bytes,"remux":remux}))
                .unwrap()["allowed"]
                == true
        };
        assert!(!allowed(0, (4 << 20) - 1, false));
        assert!(allowed(0, 4 << 20, false));
        assert!(allowed(100, 100, false));
        assert!(!allowed(101, 100, false));
        assert!(!allowed(100, 104, true));
        assert!(allowed(100, 105, true));
        assert!(!allowed(i64::MAX as u64, i64::MAX as u64, true));
    }
    #[test]
    fn admission_is_scoped_to_episode_and_source() {
        let mut job = json!({"op":"downloads.begin","film":"show","season":1,"episode":1,
            "torrent":false,"source":"Dub A","active":[]});
        let first = handle(&job).unwrap();
        assert_eq!(first["accepted"], true);
        job["active"] = json!([first["key"]]);
        assert_eq!(handle(&job).unwrap()["accepted"], false);
        for (k, v) in [
            ("episode", json!(2)),
            ("torrent", json!(true)),
            ("source", json!("Dub B")),
        ] {
            let mut other = job.clone();
            other[k] = v;
            assert_eq!(handle(&other).unwrap()["accepted"], true);
        }
    }

    #[test]
    fn late_callbacks_cannot_revive_finished_or_canceled_jobs() {
        let mut job = json!({"op":"downloads.transition","state":"Preparing","next":"Downloading","total":-1,"received":32});
        assert_eq!(handle(&job).unwrap()["total"], 0);
        job["total"] = json!(16);
        assert_eq!(handle(&job).unwrap()["percent"], 100.0);
        for state in ["Finalizing", "Canceled", "Completed", "Failed"] {
            job["state"] = json!(state);
            assert_eq!(handle(&job).unwrap()["accepted"], false);
        }
    }

    #[test]
    fn disk_budget_and_tv_memory_class() {
        let desktop = |free| {
            cache(&json!({"free":free})).unwrap()["capacity"]
                .as_u64()
                .unwrap()
        };
        assert_eq!(desktop(256 * MIB - 1), 0);
        assert_eq!(desktop(256 * MIB), 32 * MIB);
        assert_eq!(desktop(u64::MAX), MAX_CACHE);
        for (heap, low, back) in [(192, false, 10000), (512, true, 10000), (512, false, 25000)] {
            let policy =
                cache(&json!({"free":u64::MAX,"tv":true,"heapMiB":heap,"lowRam":low})).unwrap();
            assert_eq!(policy["capacity"], 768 * MIB);
            assert_eq!(policy["backMs"], back);
        }
    }

    #[test]
    fn response_matches_requested_file_and_block() {
        let mut r = json!({"op":"downloads.range","range":"bytes 20-29/30","start":20,
            "end":40,"length":30,"expected":"\"a\"","etag":"\"a\""});
        assert_eq!(handle(&r).unwrap()["total"], 30);
        for bad in ["\"b\"", "W/\"a\""] {
            r["etag"] = json!(bad);
            assert!(handle(&r).unwrap()["total"].is_null());
        }
        r["etag"] = Value::Null;
        r["range"] = json!("bytes 20-29/31");
        assert!(handle(&r).unwrap()["total"].is_null());
    }

    #[test]
    fn aligned_ranges_and_circular_file() {
        let first = 256 << 10;
        let probe = 64 << 10;
        let tail = 128 << 10;
        assert_eq!(block(0, 0), (0, probe - 1));
        assert_eq!(block(first - 1, 4 * MIB), (probe, first - 1));
        assert_eq!(block(first + 1, 4 * MIB), (first, first + 2 * MIB - 1));
        assert_eq!(
            block(3 * MIB, 4 * MIB),
            (first + 2 * MIB, 4 * MIB - tail - 1)
        );
        assert_eq!(block(4 * MIB - 1, 4 * MIB), (4 * MIB - tail, 4 * MIB - 1));
        for length in [
            1,
            probe - 1,
            probe,
            probe + 1,
            first,
            first + 1,
            first + tail,
            first + tail + 1,
            4 * MIB,
            4 * MIB + 1,
        ] {
            let mut cursor = 0;
            while cursor < length {
                let (start, end) = block(cursor, length);
                assert_eq!(start, cursor);
                assert!((start..length).contains(&end));
                assert_eq!(block(end, length), (start, end));
                cursor = end + 1;
            }
            assert_eq!(cursor, length);
        }
        assert_eq!(slot(9, 10, 3), Some((10, 3)));
        assert_eq!(slot(9, 10, 1), Some((9, 0)));
        assert_eq!(slot(9, 10, 11), None);
        assert_eq!(slot(0, 0, 0), None);
        assert_eq!(slot(u64::MAX, 10, 1), None);
    }

    #[test]
    fn exact_quality_then_bandwidth_and_manifest_order() {
        let mut input = json!({"op":"downloads.variants","height":0,"variants":[
            {"width":1920,"height":1080,"bandwidth":3000,"compatible":false},
            {"width":1280,"height":720,"bandwidth":2000,"compatible":true},
            {"width":1920,"height":1080,"bandwidth":3000,"compatible":true},
            {"width":1280,"height":720,"bandwidth":2500,"compatible":true}]});
        assert_eq!(handle(&input).unwrap()["order"], json!([2, 3, 1]));
        input["height"] = json!(720);
        assert_eq!(handle(&input).unwrap()["order"], json!([3, 1]));
        input["height"] = json!(480);
        assert_eq!(handle(&input).unwrap()["order"], json!([]));
    }
}
