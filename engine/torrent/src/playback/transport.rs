//! All positions are milliseconds. A missing live clock is distinct from
//! seeking to zero. Player handles and timers stay with the native session.
use serde_json::{json, Value};

const SEEK_HOLD_MS: i64 = 700;
const SEEK_ACCUMULATION_MS: i64 = 1200;

fn ms(v: &Value) -> i64 {
    v.as_i64().unwrap_or_default()
}

fn bound(position: i64, duration: i64, margin: i64) -> i64 {
    let end = if duration > 0 {
        duration.saturating_sub(margin).max(0)
    } else {
        i64::MAX
    };
    position.clamp(0, end)
}

fn seek(input: &Value) -> Value {
    let duration = ms(&input["duration"]);
    let mut delta = ms(&input["delta"]);
    let remote = input["repeat"].as_i64();
    if let Some(repeat) = remote {
        if repeat > 0 && repeat % 3 != 0 {
            return json!({"accepted":false});
        }
        delta = delta.signum() * if repeat >= 15 { 30_000 } else { 10_000 };
    }
    let previous = input["previous"].as_i64().filter(|_| {
        input["elapsed"]
            .as_i64()
            .is_some_and(|t| (0..=SEEK_ACCUMULATION_MS).contains(&t))
    });
    let base = previous.unwrap_or_else(|| bound(ms(&input["position"]), duration, 0));
    let target = bound(
        base.saturating_add(delta),
        duration,
        if remote.is_some() { 500 } else { 0 },
    );
    let accumulated = if let Some(origin) = input["origin"].as_i64() {
        target.saturating_sub(origin)
    } else if previous.is_some() {
        delta.saturating_add(ms(&input["accumulated"]))
    } else {
        delta
    };
    json!({"accepted":true,"target":target,"accumulated":accumulated})
}

fn resume(input: &Value) -> Value {
    let duration = ms(&input["duration"]);
    let live = input["position"].as_i64().filter(|p| *p >= 0);
    let bookmark = ms(&input["bookmark"]);
    let position = if input["recover"] == true {
        live.unwrap_or(0).max(bookmark)
    } else {
        live.unwrap_or(if input["restart"] == true {
            0
        } else {
            bookmark
        })
    };
    let mut target = bound(position, duration, 0);
    // VLC may have already applied :start-time before Playing arrived.
    let mut apply = true;
    if input["vlc"] == true {
        if duration > 0 && target >= duration - 500 {
            target = 0;
        }
        let current = ms(&input["current"]);
        apply = target > 0 && (current < 0 || current.abs_diff(target) > 2500);
    }
    json!({"target":target,"apply":apply})
}

fn toggle(input: &Value) -> Value {
    let action = if input["failed"] == true {
        "retry"
    } else if input["ended"] == true {
        "replay"
    } else if input["paused"] == true {
        "play"
    } else if input["playing"] == true {
        if input["pausePending"] == true {
            "play"
        } else {
            "pause"
        }
    } else if input["opening"] == true {
        "defer"
    } else {
        "restart"
    };
    json!({"action":action})
}

fn progress(input: &Value) -> Value {
    let duration = ms(&input["duration"]);
    let ended = input["ended"] == true;
    let position = if ended {
        duration
    } else {
        bound(ms(&input["position"]), duration, 0)
    };
    // Clocks can report the previous frame briefly after a user seek. A
    // delayed event must not undo the committed seek when the player closes.
    let hold = input["pending"].as_i64().is_some_and(|target| {
        position.abs_diff(target) > 1000 && ms(&input["sinceSeek"]) < SEEK_HOLD_MS
    });
    let valid = !hold && position > 0 && input["waiting"] != true && input["switching"] != true;
    let due = valid && (input["force"] == true || ms(&input["elapsed"]) >= 5000);
    let changed =
        input["saved"].as_i64() != Some(position) || ms(&input["savedDuration"]) != duration;
    json!({"position":position, "valid":valid, "due":due, "hold":hold,
        "save":due && (changed || input["force"] == true)})
}

// Android site frames may emit late, untimed events. Once a real clock is
// available those events must never replace a timed bookmark.
fn observe(input: &Value) -> Value {
    let timed = input["timed"] == true;
    let basic = input["basic"] == true;
    let accepted = input["started"] == true
        && if basic {
            !timed
        } else {
            input["ended"] == true
                || (ms(&input["position"]) >= 1200
                    && input["waiting"] != true
                    && input["seeking"] != true
                    && input["recovering"] != true
                    && (timed || input["playing"] == true))
        };
    json!({"accepted":accepted,"timed":timed || (!basic && accepted)})
}

fn checkpoint(input: &Value) -> Value {
    let position = ms(&input["position"]);
    let previous = ms(&input["saved"]);
    let change = previous != position || input["savedDuration"] != input["duration"];
    let due = input["leaving"] == true
        || previous <= 0
        || input["playing"] != true
        || previous.abs_diff(position) >= 10000;
    json!({"save":input["savedEnded"] != input["ended"] || (change && due)})
}

pub(super) fn handle(input: &Value) -> Option<Value> {
    Some(match input["op"].as_str()? {
        "transport.timing" => json!({"hold":SEEK_HOLD_MS,"accumulation":SEEK_ACCUMULATION_MS}),
        "transport.seek" => seek(input),
        "transport.resume" => resume(input),
        "transport.toggle" => toggle(input),
        "transport.progress" => progress(input),
        "transport.observe" => observe(input),
        "transport.checkpoint" => checkpoint(input),
        _ => return None,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn remote_preview_and_vlc_bursts() {
        assert_eq!(
            seek(&json!({"position":5000,"delta":-1,"repeat":1}))["accepted"],
            false
        );
        let remote =
            seek(&json!({"position":5000,"delta":1,"origin":1000,"repeat":15,"duration":25000}));
        assert_eq!(remote["target"], 24500);
        assert_eq!(remote["accumulated"], 23500);
        let mut burst = json!({"position":1000,"delta":10000,"elapsed":1200,"previous":11000,"accumulated":10000});
        assert_eq!(seek(&burst)["target"], 21000);
        assert_eq!(seek(&burst)["accumulated"], 20000);
        burst["elapsed"] = json!(1201);
        assert_eq!(seek(&burst)["target"], 11000);
        assert_eq!(
            seek(&json!({"position":i64::MAX,"delta":1}))["target"],
            i64::MAX
        );
        assert_eq!(seek(&json!({"position":9000,"delta":-10000}))["target"], 0);
    }
    #[test]
    fn session_precedes_bookmark_even_at_zero() {
        assert_eq!(resume(&json!({"position":0,"bookmark":12000}))["target"], 0);
        assert_eq!(
            resume(&json!({"position":4400,"restart":true}))["target"],
            4400
        );
        assert_eq!(
            resume(&json!({"position":-1,"bookmark":1234}))["target"],
            1234
        );
        assert_eq!(
            resume(&json!({"restart":true,"bookmark":1234}))["target"],
            0
        );
        assert_eq!(
            resume(&json!({"recover":true,"position":1,"bookmark":1234}))["target"],
            1234
        );
        assert_eq!(
            resume(&json!({"vlc":true,"position":99500,"duration":100000}))["target"],
            0
        );
        assert_eq!(
            resume(&json!({"vlc":true,"position":27000,"current":25000}))["apply"],
            false
        );
    }
    #[test]
    fn replay_and_pending_pause() {
        assert_eq!(
            toggle(&json!({"failed":true,"ended":true}))["action"],
            "retry"
        );
        assert_eq!(
            toggle(&json!({"paused":true,"ended":true}))["action"],
            "replay"
        );
        assert_eq!(
            toggle(&json!({"playing":true,"pausePending":true}))["action"],
            "play"
        );
        assert_eq!(toggle(&json!({"opening":true}))["action"], "defer");
    }
    #[test]
    fn previous_clock_does_not_overwrite_a_committed_seek() {
        let mut sample = json!({"position":30000,"pending":10000,"sinceSeek":200});
        assert_eq!(progress(&sample)["hold"], true);
        assert_eq!(progress(&sample)["valid"], false);
        sample["sinceSeek"] = json!(700);
        assert_eq!(progress(&sample)["hold"], false);
        sample["position"] = json!(10500);
        sample["sinceSeek"] = json!(250);
        assert_eq!(progress(&sample)["valid"], true);
    }

    #[test]
    fn no_spurious_history() {
        assert_eq!(
            progress(&json!({"position":5000,"waiting":true,"force":true}))["save"],
            false
        );
        assert_eq!(
            progress(&json!({"position":5000,"elapsed":4999}))["save"],
            false
        );
        assert_eq!(
            progress(&json!({"position":5000,"elapsed":5000}))["save"],
            true
        );
        assert_eq!(
            progress(&json!({"position":0,"ended":true,"duration":20000,"force":true}))["position"],
            20000
        );
        assert_eq!(
            observe(&json!({"started":true,"basic":true,"timed":true}))["accepted"],
            false
        );
        assert_eq!(
            observe(&json!({"started":true,"playing":true,"position":1200,"seeking":true}))
                ["accepted"],
            false
        );
    }
}
