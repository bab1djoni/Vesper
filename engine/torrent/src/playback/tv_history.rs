//! Preference deltas for the existing cinema and stream_bookmarks stores.
//! Null removes a key. Missing keys retain their previous value.
use serde_json::{json, Value};

fn base(item: &str) -> &str {
    item.rsplit_once(":file:")
        .map_or(item, |(prefix, _)| prefix)
}

pub(super) fn change(r: &Value) -> Option<Value> {
    let kind = r["kind"].as_str()?;
    let item = r["item"].as_str()?;
    if kind == "base" {
        return Some(json!({"base":base(item)}));
    }
    let id = r["id"].as_str()?;
    let stamp = r["stamp"].as_i64()?;
    let update = &r["update"];
    if update["save"] != true {
        return Some(json!({}));
    }
    let done = update["finished"].as_bool()?;
    let dur = r["duration"].as_i64()?;
    let mut local = json!({format!("last:{id}"):stamp,format!("hidden:{id}"):null});
    let mut remote = json!({});
    if kind == "remote" {
        let release = r["release"].as_str()?;
        let key = format!("{item}:{release}");
        remote[format!("active:{id}")] = json!(item);
        remote[format!("stamp:{id}")] = json!(stamp);
        remote[format!("pick:{item}")] = json!(release);
        remote[format!("pos:{key}")] = json!(update["resume"].as_i64()?);
        remote[format!("dur:{key}")] = json!(dur.max(0));
        remote[format!("done:{key}")] = json!(done);
        if let Some(file) = update["file"].as_str().filter(|s| !s.is_empty()) {
            remote[format!("torrentFile:{key}")] = json!(file);
        }
        if let Some(studio) = update["studio"].as_str() {
            remote[format!("studio:{key}")] = json!(studio);
            remote[format!("track:{key}")] = json!(update["track"].as_i64().unwrap_or_default());
        }
    } else {
        let key = if kind == "site" { id } else { base(item) };
        // serde_json indexing a missing field with null still inserts it.
        remote[format!("active:{id}")] = Value::Null;
        remote[format!("pick:{key}")] = Value::Null;
        match kind {
            "site" => {
                local[format!("route:{id}")] = json!("site");
                local[format!("webDone:{id}")] = json!(done);
                let pos = update["resume"].as_i64()?;
                if done || pos >= 0 {
                    local[format!("webPos:{id}")] = json!((!done).then_some(pos));
                    local[format!("webDur:{id}")] = json!((!done).then_some(dur.max(0)));
                }
            }
            "local" => {
                local[format!("route:{id}")] = json!(r["route"].as_str().unwrap_or("media"));
                local[format!("ep:{id}")] = json!(item);
                local[format!("fileKey:{key}")] = json!(item);
                local[format!("pos:{item}")] = json!(update["resume"].as_i64()?);
                local[format!("dur:{item}")] = json!(dur);
                local[format!("done:{item}")] = json!(done);
                if let (Some(pick), Some(identity)) =
                    (r["preference"].as_str(), r["identity"].as_str())
                {
                    local[format!("directPick:{item}")] = json!(pick);
                    local[format!("directId:{item}")] = json!(identity);
                }
            }
            _ => return None,
        }
    }
    Some(json!({"local":local,"remote":remote}))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn separate_clocks_and_opaque_release_ids() {
        let mut r = json!({"kind":"remote","stamp":7,"item":"f:2:3","id":"f","release":"opaque:a","duration":-1,
            "update":{"save":true,"resume":5500,"finished":false,"studio":"A","track":3}});
        let out = change(&r).unwrap();
        assert_eq!(out["remote"]["track:f:2:3:opaque:a"], 3);
        assert_eq!(out["remote"]["stamp:f"], out["local"]["last:f"]);
        assert_eq!(out["remote"]["dur:f:2:3:opaque:a"], 0);
        r["kind"] = json!("site");
        r["update"]["resume"] = json!(-1);
        let out = change(&r).unwrap();
        assert!(out["local"].get("webPos:f").is_none());
        assert_eq!(out["remote"].get("active:f"), Some(&Value::Null));
        r["update"]["finished"] = json!(true);
        assert_eq!(
            change(&r).unwrap()["local"].get("webPos:f"),
            Some(&Value::Null)
        );
        r["kind"] = json!("local");
        r["item"] = json!("f:2:3:file:1");
        assert_eq!(
            change(&r).unwrap()["local"]["fileKey:f:2:3"],
            "f:2:3:file:1"
        );
        r["update"]["save"] = json!(false);
        assert_eq!(change(&r), Some(json!({})));
    }
}
