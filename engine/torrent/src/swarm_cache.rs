//! Only validated swarm data. No titles, signed links or tracker URLs on disk.
use crate::{
    discovery::{public, Address},
    Hash,
};
use sha1::{Digest, Sha1};
use std::{
    fs,
    io::Write,
    path::{Path, PathBuf},
    time::Duration,
};

const MAX_INFO: u64 = 8 << 20;
const MAX_DISK: u64 = 64 << 20;
const MAX_AGE: u64 = 7 * 86400;
pub const PEER_TTL: u64 = 600;
pub const NODE_TTL: u64 = 1800;

fn root() -> Option<PathBuf> {
    let dir = PathBuf::from(std::env::var_os("VESPER_PEER_CACHE")?);
    fs::create_dir_all(&dir).ok()?;
    Some(dir)
}
fn load(path: &Path, ttl: u64, max: u64) -> Option<Vec<u8>> {
    let m = fs::symlink_metadata(path).ok()?;
    if !m.is_file()
        || m.len() > max
        || m.modified().ok()?.elapsed().ok()? > Duration::from_secs(ttl)
    {
        return None;
    }
    fs::read(path).ok()
}
fn store(name: &str, data: &[u8]) {
    let Some(dir) = root() else { return };
    let Ok(mut tmp) = tempfile::NamedTempFile::new_in(&dir) else {
        return;
    };
    if tmp.write_all(data).is_err() || tmp.persist(dir.join(name)).is_err() {
        return;
    }
    prune(&dir);
}
fn prune(dir: &Path) {
    let Ok(entries) = fs::read_dir(dir) else {
        return;
    };
    let mut files = entries
        .flatten()
        .filter_map(|e| {
            let path = e.path();
            let name = path.file_name()?.to_str()?;
            let ttl = if name == "nodes" {
                NODE_TTL
            } else if name.ends_with(".peers") {
                PEER_TTL
            } else if name.ends_with(".info") {
                MAX_AGE
            } else {
                return None;
            };
            let m = fs::symlink_metadata(&path).ok()?;
            if !m.is_file() {
                return None;
            }
            Some((m.modified().ok()?, path, m.len(), ttl))
        })
        .collect::<Vec<_>>();
    files.sort_unstable_by_key(|e| std::cmp::Reverse(e.0));
    let mut size = 0;
    for (i, (when, path, len, ttl)) in files.into_iter().enumerate() {
        if i >= 256 || size + len > MAX_DISK || when.elapsed().is_ok_and(|age| age.as_secs() > ttl)
        {
            let _ = fs::remove_file(path);
        } else {
            size += len
        }
    }
}
pub fn info(hash: &Hash) -> Option<Vec<u8>> {
    let bytes = load(
        &root()?.join(format!("{}.info", data_encoding::HEXLOWER.encode(hash))),
        MAX_AGE,
        MAX_INFO,
    )?;
    (Sha1::digest(&bytes)[..] == *hash).then_some(bytes)
}
pub fn remember_info(bytes: &[u8]) {
    if bytes.len() as u64 <= MAX_INFO {
        store(&format!("{:x}.info", Sha1::digest(bytes)), bytes);
    }
}
fn name(hash: Option<&Hash>) -> String {
    hash.map(|h| format!("{}.peers", data_encoding::HEXLOWER.encode(h)))
        .unwrap_or_else(|| "nodes".into())
}
pub fn addresses(hash: Option<&Hash>) -> Vec<Address> {
    let ttl = if hash.is_some() { PEER_TTL } else { NODE_TTL };
    let bytes = root()
        .and_then(|d| load(&d.join(name(hash)), ttl, 4096))
        .unwrap_or_default();
    String::from_utf8_lossy(&bytes)
        .lines()
        .filter_map(|s| s.parse().ok())
        .filter(|a| public(*a))
        .take(24)
        .collect()
}
pub fn remember(hash: Option<&Hash>, addresses: &[Address]) {
    let rows = addresses
        .iter()
        .filter(|a| public(**a))
        .take(24)
        .map(ToString::to_string)
        .collect::<Vec<_>>();
    if !rows.is_empty() {
        store(&name(hash), rows.join("\n").as_bytes())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn bounded_and_expiring() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("one.info");
        fs::write(&path, b"hello").unwrap();
        assert_eq!(load(&path, 10, 5).unwrap(), b"hello");
        assert!(load(&path, 10, 4).is_none());
        let file = fs::File::open(&path).unwrap();
        file.set_modified(std::time::SystemTime::UNIX_EPOCH)
            .unwrap();
        assert!(load(&path, 10, 5).is_none());
        prune(dir.path());
        assert!(!path.exists());
    }
}
