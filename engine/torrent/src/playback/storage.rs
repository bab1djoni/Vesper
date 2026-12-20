//! The host supplies its data directory and codec. Keep the original JSON bytes
//! intact, including Windows' legacy casing, comments and trailing commas.
use serde_json::{json, Value};
use std::fs::{self, File, OpenOptions};
use std::io::{self, Read, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{SystemTime, UNIX_EPOCH};

const LIMIT: u64 = 32 << 20;
static NEXT: AtomicU64 = AtomicU64::new(0);

fn unique(dir: &Path, stem: &str, suffix: &str) -> io::Result<(PathBuf, File)> {
    let time = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_nanos();
    let mut options = OpenOptions::new();
    options.create_new(true).write(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        options.mode(0o600);
    }
    loop {
        let n = NEXT.fetch_add(1, Ordering::Relaxed);
        let path = dir.join(format!("{stem}-{time}-{}-{n}.{suffix}", std::process::id()));
        match options.open(&path) {
            Err(e) if e.kind() == io::ErrorKind::AlreadyExists => continue,
            result => return Ok((path, result?)),
        }
    }
}

fn save(path: &Path, content: &[u8]) -> io::Result<()> {
    if content.len() as u64 > LIMIT || !serde_json::from_slice::<Value>(content)?.is_object() {
        return Err(io::ErrorKind::InvalidData.into());
    }
    atomic_write(path, content, true)
}

pub(super) fn atomic_write(path: &Path, content: &[u8], durable: bool) -> io::Result<()> {
    let dir = path.parent().ok_or(io::ErrorKind::InvalidInput)?;
    fs::create_dir_all(dir)?;
    let (tmp, mut file) = unique(dir, ".vesper", "tmp")?;
    let result = (|| {
        file.write_all(content)?;
        if durable {
            file.sync_all()?;
        }
        drop(file);
        fs::rename(&tmp, path)
    })();
    if result.is_err() {
        let _ = fs::remove_file(tmp);
    }
    result
}

fn read(path: &Path) -> io::Result<Vec<u8>> {
    let file = File::open(path)?;
    if !file.metadata()?.is_file() {
        return Err(io::ErrorKind::InvalidInput.into());
    }
    let mut data = Vec::new();
    file.take(LIMIT + 1).read_to_end(&mut data)?;
    if data.len() as u64 > LIMIT {
        return Err(io::ErrorKind::InvalidData.into());
    }
    Ok(data)
}

fn decode(data: Vec<u8>) -> Option<String> {
    if data.starts_with(&[0xff, 0xfe, 0, 0]) || data.starts_with(&[0, 0, 0xfe, 0xff]) {
        let words = data[4..].chunks_exact(4);
        if !words.remainder().is_empty() {
            return None;
        }
        return words
            .map(|b| {
                let bytes = b.try_into().ok()?;
                char::from_u32(if data[0] == 0xff {
                    u32::from_le_bytes(bytes)
                } else {
                    u32::from_be_bytes(bytes)
                })
            })
            .collect();
    }
    if data.starts_with(&[0xff, 0xfe]) || data.starts_with(&[0xfe, 0xff]) {
        let mut words = data[2..].chunks_exact(2);
        if !words.remainder().is_empty() {
            return None;
        }
        let units = words.by_ref().map(|b| {
            if data[0] == 0xff {
                u16::from_le_bytes([b[0], b[1]])
            } else {
                u16::from_be_bytes([b[0], b[1]])
            }
        });
        return char::decode_utf16(units)
            .collect::<Result<String, _>>()
            .ok();
    }
    let mut text = String::from_utf8(data).ok()?;
    if text.starts_with('\u{feff}') {
        text.remove(0);
    }
    Some(text)
}

fn run(input: &Value, bytes: Option<&[u8]>) -> io::Result<Value> {
    let dir = Path::new(
        input["directory"]
            .as_str()
            .ok_or(io::ErrorKind::InvalidInput)?,
    );
    let name = match input["name"].as_str() {
        Some("library") => "library",
        Some("state") => "state",
        _ => return Err(io::ErrorKind::InvalidInput.into()),
    };
    if !dir.is_absolute() {
        return Err(io::ErrorKind::InvalidInput.into());
    }
    let path = dir.join(format!("{name}.json"));
    match input["op"].as_str() {
        Some("storage.read") => match read(&path) {
            Ok(bytes) => Ok(match decode(bytes) {
                Some(content) => json!({"content":content}),
                None => json!({"corrupt":true}),
            }),
            Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(json!({"missing":true})),
            Err(e) => Err(e),
        },
        Some("storage.backup") => {
            let original = read(&path)?;
            let (backup, mut file) = unique(dir, &format!("{name}.corrupt"), "json")?;
            if let Err(e) = file.write_all(&original).and_then(|_| file.sync_all()) {
                drop(file);
                let _ = fs::remove_file(backup);
                return Err(e);
            }
            Ok(json!({"backup":backup.file_name().and_then(|n|n.to_str())}))
        }
        Some("storage.save") => {
            save(
                &path,
                bytes
                    .or_else(|| input["content"].as_str().map(str::as_bytes))
                    .ok_or(io::ErrorKind::InvalidInput)?,
            )?;
            Ok(json!({"saved":true}))
        }
        _ => Err(io::ErrorKind::InvalidInput.into()),
    }
}

pub(super) fn handle(input: &Value) -> Value {
    run(input, None).unwrap_or_else(|e| json!({"error":e.to_string()}))
}

/// Save a JSON file without embedding it in a second JSON string.
///
/// # Safety
/// Both pointers must be readable for their respective lengths. Release the
/// returned JSON reply with vesper_release.
#[no_mangle]
pub unsafe extern "C" fn vesper_storage_save(
    metadata: *const u8,
    len: usize,
    data: *const u8,
    size: usize,
) -> *mut std::ffi::c_char {
    if metadata.is_null() || len > 1024 * 1024 || data.is_null() || size as u64 > LIMIT {
        return std::ptr::null_mut();
    }
    let Ok(input) =
        serde_json::from_slice::<Value>(unsafe { std::slice::from_raw_parts(metadata, len) })
    else {
        return std::ptr::null_mut();
    };
    if input["op"] != "storage.save" {
        return std::ptr::null_mut();
    }
    let content = unsafe { std::slice::from_raw_parts(data, size) };
    let reply = run(&input, Some(content)).unwrap_or_else(|e| json!({"error":e.to_string()}));
    std::ffi::CString::new(reply.to_string())
        .unwrap()
        .into_raw()
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn windows_legacy_encodings() {
        for data in [
            vec![0xff, 0xfe, 0x01, 0x04],
            vec![0xfe, 0xff, 0x04, 0x01],
            vec![0xff, 0xfe, 0, 0, 1, 4, 0, 0],
            vec![0, 0, 0xfe, 0xff, 0, 0, 4, 1],
        ] {
            assert_eq!(decode(data).as_deref(), Some("Ё"));
        }
        assert_eq!(decode(vec![0xff, 0xfe, 0, 0, 0xff]), None);
    }
    #[test]
    fn file_limit_applies_to_bytes_before_json_escaping() {
        let dir = std::env::temp_dir().join(format!("vesper-limit-{}", std::process::id()));
        fs::create_dir(&dir).unwrap();
        let meta = json!({"op":"storage.save","directory":dir,"name":"state"}).to_string();
        let mut bytes = br#"{"text":""#.to_vec();
        bytes.resize(LIMIT as usize - 2, b'a');
        bytes.extend_from_slice(br#""}"#);
        let write = |data: &[u8]| unsafe {
            vesper_storage_save(meta.as_ptr(), meta.len(), data.as_ptr(), data.len())
        };
        let reply = write(&bytes);
        assert!(!reply.is_null());
        unsafe { super::super::vesper_release(reply) };
        bytes.push(b' ');
        assert!(write(&bytes).is_null());
        bytes.pop();
        assert_eq!(read(&dir.join("state.json")).unwrap(), bytes);
        fs::remove_dir_all(dir).unwrap();
    }
    #[test]
    fn restart_backup_and_rejected_writes_preserve_the_original() {
        let (dir, token) = unique(&std::env::temp_dir(), "vesper-state", "test").unwrap();
        drop(token);
        fs::remove_file(&dir).unwrap();
        fs::create_dir(&dir).unwrap();
        for name in ["library", "state"] {
            let path = dir.join(format!("{name}.json"));
            let call = |op: &str, s: &str| {
                handle(&json!({"directory":dir,"name":name,"op":op,"content":s}))
            };
            assert_eq!(call("storage.read", "")["missing"], true);
            let record = r#"{"Title":"Ёж 🦔","unknown":1234567890123456789}"#;
            assert_eq!(call("storage.save", record)["saved"], true);
            assert!(call("storage.save", "[]")["error"].is_string());
            assert_eq!(call("storage.read", "")["content"], record);
            fs::write(&path, [0xff, 0x32]).unwrap();
            assert_eq!(call("storage.read", "")["corrupt"], true);
            let backup = call("storage.backup", "");
            assert_ne!(backup, call("storage.backup", ""));
            assert_eq!(call("storage.save", "{}")["saved"], true);
            assert_eq!(
                fs::read(dir.join(backup["backup"].as_str().unwrap())).unwrap(),
                [0xff, 0x32]
            );
            assert_eq!(call("storage.read", "")["content"], "{}");
        }
        fs::remove_dir_all(dir).unwrap();
    }
}
