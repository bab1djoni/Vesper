//! In-process playback decisions and app storage. Never accept operations
//! from a provider or web view. The host chooses the data directory.
mod artwork;
mod catalog;
mod downloads;
mod endpoints;
mod image_url;
mod library;
mod posters;
mod provider_policy;
mod provider_url;
mod publications;
mod requests;
mod rewind;
mod selection;
mod storage;
mod transport;
mod tv_history;

use serde_json::Value;
use std::ffi::{c_char, CString};

const MAX_REQUEST: usize = 32 << 20;

fn decide(bytes: &[u8]) -> Option<CString> {
    let input: Value = serde_json::from_slice(bytes).ok()?;
    let result = match input["op"].as_str()?.split_once('.')?.0 {
        "poster" => posters::handle(&input),
        "storage" => Some(storage::handle(&input)),
        "request" => requests::handle(&input),
        "catalog" => match input["op"].as_str()? {
            "catalog.plan" => endpoints::plan(input),
            "catalog.animeRoute" => endpoints::anime_route(&input),
            "catalog.match" => artwork::artwork(&input),
            "catalog.bookmark" => {
                let keys = catalog::keys(
                    input["id"].as_str()?,
                    input["title"].as_str()?,
                    input["year"].as_i64()?.try_into().ok()?,
                    input["series"] == true,
                    false,
                    0,
                    0,
                );
                Some(serde_json::json!({"key":keys.last()?}))
            }
            "catalog.query" => catalog::query(&input).ok(),
            "catalog.normalize" => Some(serde_json::json!({
                "title": catalog::normalized(input["title"].as_str()?)
            })),
            "catalog.order" => {
                let rows = input["rows"].as_array()?;
                let mut indices: Vec<_> = (0..rows.len())
                    .filter(|&i| rows[i]["watched"] != true)
                    .collect();
                catalog::order(
                    &mut indices,
                    input["sort"].as_i64()? as i32,
                    false,
                    |i| rows[i]["year"].as_i64().unwrap_or_default() as i32,
                    |i| rows[i]["rating"].as_f64().unwrap_or_default(),
                    |i| rows[i]["title"].as_str().unwrap_or_default().to_owned(),
                );
                Some(serde_json::json!({"indices":indices}))
            }
            "catalog.keys" => {
                let mut keys = Vec::new();
                for row in input["rows"].as_array()? {
                    let num = |field: &str| row[field].as_i64().unwrap_or(0) as i32;
                    keys.push(catalog::keys(
                        row["id"].as_str()?,
                        row["title"].as_str()?,
                        num("year"),
                        row["series"] == true,
                        row["anime"] == true,
                        num("liberty"),
                        num("shiki"),
                    ));
                }
                Some(serde_json::json!({"keys":keys}))
            }
            _ => None,
        },
        "provider" if input["op"] == "provider.url" => Some(serde_json::json!({"allowed":
            provider_url::allowed(input["provider"].as_str()?,input["url"].as_str().unwrap_or_default(),input["master"].as_str().unwrap_or_default())})),
        "provider" if input["op"] == "provider.catalog" => Some(provider_policy::catalog()),
        "provider" if input["op"] == "provider.policy" => Some(provider_policy::policy(&input)),
        "provider" if input["op"] == "provider.rank" => Some(
            serde_json::json!({"rank":publications::rank(input["minutes"].as_i64()?.try_into().ok()?,input["seconds"].as_i64()?.try_into().ok()?)}),
        ),
        "provider" if input["op"] == "provider.order" => {
            use serde::Deserialize;
            let rows = Vec::<publications::Resolved>::deserialize(&input["rows"]).ok()?;
            let minutes = input["minutes"].as_i64()?.try_into().ok()?;
            Some(
                serde_json::json!({"indices":publications::order(&rows,minutes,input["tv"]==true)}),
            )
        }
        "provider" if input["op"] == "provider.plan" => {
            use serde::Deserialize;
            let rows = Vec::<publications::Candidate>::deserialize(&input["rows"]).ok()?;
            let minutes = input["minutes"].as_i64()?.try_into().ok()?;
            let groups = publications::plan(&rows, minutes, input["mobile"].as_bool()?);
            Some(serde_json::json!({"groups":groups}))
        }
        "downloads" => downloads::handle(&input),
        "library" => library::handle(&input),
        "selection" => selection::handle(&input),
        "transport" => transport::handle(&input),
        _ => None,
    }?;
    if !result.is_object() {
        return None;
    }
    CString::new(serde_json::to_vec(&result).ok()?).ok()
}

/// Returns an owned NUL-terminated UTF-8 reply, or null on invalid input.
///
/// # Safety
/// `data` must point to `len` readable bytes until this call returns.
#[no_mangle]
pub unsafe extern "C" fn vesper_decide(data: *const u8, len: usize) -> *mut c_char {
    if data.is_null() || len == 0 || len > MAX_REQUEST {
        return std::ptr::null_mut();
    }
    let input = unsafe { std::slice::from_raw_parts(data, len) };
    decide(input).map_or(std::ptr::null_mut(), CString::into_raw)
}

/// # Safety
/// Pass only a pointer returned by vesper_decide, exactly once, or null.
#[no_mangle]
pub unsafe extern "C" fn vesper_release(reply: *mut c_char) {
    if !reply.is_null() {
        drop(unsafe { CString::from_raw(reply) });
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::ffi::CStr;

    #[test]
    fn rejects_invalid_and_oversized_requests() {
        for bytes in [b"null".as_slice(), b"{}", b"{", br#"{"op":"other.x"}"#] {
            assert!(decide(bytes).is_none());
        }
        unsafe {
            assert!(vesper_decide(std::ptr::null(), 42).is_null());
            assert!(vesper_decide(b"x".as_ptr(), MAX_REQUEST + 1).is_null());
            vesper_release(std::ptr::null_mut());
        }
    }

    #[test]
    fn reply_outlives_input() {
        let reply = {
            let input = String::from(r#"{"op":"transport.seek","position":9000,"delta":10000}"#);
            unsafe { vesper_decide(input.as_ptr(), input.len()) }
        };
        assert!(!reply.is_null());
        unsafe {
            let value: Value = serde_json::from_slice(CStr::from_ptr(reply).to_bytes()).unwrap();
            vesper_release(reply);
            assert_eq!(value["target"], 19000);
        }
    }
}
