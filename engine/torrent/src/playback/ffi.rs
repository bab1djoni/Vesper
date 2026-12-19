//! Synchronous decisions only. Media bytes, network access, files and native
//! player handles never cross this interface.
mod downloads;
mod library;
mod selection;
mod transport;

use serde_json::Value;
use std::ffi::{c_char, CString};

const MAX_REQUEST: usize = 32 << 20;

fn decide(bytes: &[u8]) -> Option<CString> {
    let input: Value = serde_json::from_slice(bytes).ok()?;
    let result = match input["op"].as_str()?.split_once('.')?.0 {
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
