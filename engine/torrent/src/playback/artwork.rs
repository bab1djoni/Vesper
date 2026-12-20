use super::catalog::normalized;
use serde_json::{json, Value};

// A neighbouring year may supply a poster, never a playback binding.
pub fn artwork(input: &Value) -> Option<Value> {
    let year = input["year"].as_i64()?;
    let title = normalized(input["title"].as_str()?);
    let adjacent = input["adjacent"] == true;
    let mut found = None;
    let mut path = "";
    if year != 0 && !title.is_empty() {
        for (index, row) in input["rows"].as_array()?.iter().enumerate() {
            let web = row["web"].as_str().unwrap_or_default();
            if web.is_empty()
                || row["series"] != input["series"]
                || normalized(row["title"].as_str()?) != title
            {
                continue;
            }
            let diff = year.abs_diff(row["year"].as_i64()?);
            if adjacent && diff == 0 {
                return Some(json!({"index":-1}));
            }
            if diff != u64::from(adjacent) {
                continue;
            }
            if !path.is_empty() && web != path {
                return Some(json!({"index":-1}));
            }
            found = Some(index);
            path = web;
        }
    }
    Some(json!({"index":found.map_or(-1,|i|i as i64)}))
}
