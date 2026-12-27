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
            let ttl = if matches!(name, "nodes" | "nodes6") {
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
fn peer_file(hash: &Hash) -> String {
    format!("{}.peers", data_encoding::HEXLOWER.encode(hash))
}

pub fn addresses(hash: &Hash) -> Vec<Address> {
    load_addresses(&peer_file(hash), PEER_TTL)
}

pub fn remember(hash: &Hash, addresses: &[Address]) {
    store_addresses(&peer_file(hash), addresses)
}

// Independent DHT lookups must not overwrite the other family's routing seeds.
fn node_file(ipv6: bool) -> &'static str {
    if ipv6 {
        "nodes6"
    } else {
        "nodes"
    }
}

pub fn nodes(ipv6: bool) -> Vec<Address> {
    load_addresses(node_file(ipv6), NODE_TTL)
        .into_iter()
        .filter(|addr| addr.is_ipv6() == ipv6)
        .collect()
}

pub fn remember_nodes(ipv6: bool, addresses: &[Address]) {
    store_addresses(node_file(ipv6), addresses)
}

fn load_addresses(name: &str, ttl: u64) -> Vec<Address> {
    let bytes = root()
        .and_then(|d| load(&d.join(name), ttl, 4096))
        .unwrap_or_default();
    parse_addresses(&bytes)
}

fn parse_addresses(bytes: &[u8]) -> Vec<Address> {
    String::from_utf8_lossy(bytes)
        .lines()
        .filter_map(|s| s.parse().ok())
        .filter(|a| public(*a))
        .take(24)
        .collect()
}
fn store_addresses(name: &str, addresses: &[Address]) {
    let rows = addresses
        .iter()
        .filter(|a| public(**a))
        .take(24)
        .map(ToString::to_string)
        .collect::<Vec<_>>();
    if !rows.is_empty() {
        store(name, rows.join("\n").as_bytes())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn peer_cache_preserves_legacy_ipv4_and_accepts_global_ipv6() {
        let peers = parse_addresses(
            b"8.8.8.8:6881\n[2606:4700::1]:6882\n[::ffff:127.0.0.1]:80\n[fe80::1%3]:80\nbad",
        );
        assert_eq!(peers.len(), 2);
        assert_eq!(peers[0].to_string(), "8.8.8.8:6881");
        assert_eq!(peers[1].to_string(), "[2606:4700::1]:6882");
        assert_eq!(node_file(false), "nodes");
        assert_ne!(node_file(false), node_file(true));
    }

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
