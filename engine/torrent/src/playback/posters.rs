//! Public cover cache. Only decoded images are committed by the client.
//! Keep legacy TV names and Windows SHA-256 names so upgrades work offline.
use crate::image_url::{public, resolve, PUBLIC};
use regex::Regex;
use serde_json::{json, Value};
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::{LazyLock, Mutex};
use std::time::Duration;

mod mirrors;

const TV_MAX: u64 = 2 << 20;
const WINDOWS_MAX: u64 = 14 << 20;
fn hash(s: &str) -> bool {
    s.len() == 64 && s.bytes().all(|b| b.is_ascii_hexdigit())
}

struct Cover {
    path: PathBuf,
    tv: bool,
}

impl Cover {
    fn new(input: &Value) -> Option<Self> {
        let dir = Path::new(input["directory"].as_str()?);
        if !dir.is_absolute() {
            return None;
        }
        if let Some(url) = input["url"].as_str() {
            if !public(url) {
                return None;
            }
            return Some(Self {
                path: dir.join("covers-v1").join(url[8..].replace('/', "_")),
                tv: true,
            });
        }
        let name = input["hash"].as_str()?;
        hash(name).then(|| Self {
            path: dir.join(format!("{name}.img")),
            tv: false,
        })
    }

    fn max(&self) -> u64 {
        if self.tv {
            TV_MAX
        } else {
            WINDOWS_MAX
        }
    }

    fn fresh(&self) -> Option<u64> {
        let m = self.path.symlink_metadata().ok()?;
        if !m.is_file() || !(1..=self.max()).contains(&m.len()) {
            return None;
        }
        if self.tv && m.modified().ok()?.elapsed().ok()? >= Duration::from_secs(3 * 86400) {
            return None;
        }
        Some(m.len())
    }
}

pub(super) fn handle(input: &Value) -> Option<Value> {
    match input["op"].as_str()? {
        "poster.sources" => Some(json!({"urls":mirrors::ordered(input["url"].as_str()?)})),
        "poster.report" => {
            mirrors::report(
                input["url"].as_str()?,
                input["ok"].as_bool()?,
                input["elapsedMs"].as_u64()?,
            );
            Some(json!({}))
        }
        "poster.resolve" => Some(json!({"url":resolve(input["url"].as_str()?)})),
        "poster.public" => {
            let url = input["url"].as_str()?;
            let allowed = public(url);
            let tmdb = allowed && url.starts_with("https://image.tmdb.org/");
            let backup = if tmdb {
                format!("https://wsrv.nl/?url={url}&output=jpg")
            } else {
                String::new()
            };
            Some(json!({"allowed":allowed,"tmdb":tmdb,"backup":backup}))
        }
        "poster.policy" => Some(json!({"maxBytes":WINDOWS_MAX})),
        "poster.lookup" => Some(match Cover::new(input) {
            Some(cover) => json!({"fresh":cover.fresh().is_some(),"path":cover.path}),
            None => json!({"fresh":false}),
        }),
        _ => None,
    }
}

#[derive(Default)]
struct Index {
    root: PathBuf,
    sizes: Vec<(PathBuf, u64)>,
    writes: usize,
}
static INDEX: LazyLock<Mutex<Index>> = LazyLock::new(Default::default);

impl Index {
    fn scan(&mut self, root: &Path, tv: bool) -> std::io::Result<()> {
        let mut files = vec![];
        for file in fs::read_dir(root)?.flatten() {
            let path = file.path();
            if !tv
                && (path.extension().is_none_or(|x| x != "img")
                    || !path.file_stem().and_then(|n| n.to_str()).is_some_and(hash))
            {
                continue;
            }
            // Only trim files that we could have written. The legacy name
            // maps each slash after the scheme to an underscore.
            static LEGACY: LazyLock<Regex> = LazyLock::new(|| {
                Regex::new(&PUBLIC.as_str().replace("https://", "").replace('/', "_")).unwrap()
            });
            if tv
                && !path
                    .file_name()
                    .and_then(|n| n.to_str())
                    .is_some_and(|n| LEGACY.is_match(n))
            {
                continue;
            }
            let cover = Cover { path, tv };
            if let Some(size) = cover.fresh() {
                files.push((cover.path.metadata()?.modified()?, cover.path, size));
            } else {
                let _ = fs::remove_file(cover.path);
            }
        }
        files.sort_by_key(|row| row.0);
        self.sizes = files
            .into_iter()
            .map(|(_, path, size)| (path, size))
            .collect();
        self.root = root.to_owned();
        Ok(())
    }

    fn save(&mut self, cover: Cover, bytes: &[u8]) -> std::io::Result<()> {
        let root = cover.path.parent().unwrap();
        fs::create_dir_all(root)?;
        if cover.tv && self.root != root {
            self.scan(root, true)?;
        }
        super::storage::atomic_write(&cover.path, bytes, false)?;
        if cover.tv {
            self.sizes.retain(|(file, _)| file != &cover.path);
            self.sizes.push((cover.path, bytes.len() as u64));
        } else {
            self.writes += 1;
            if self.writes % 40 != 0 {
                return Ok(());
            }
            self.scan(root, false)?;
            if self.sizes.len() <= 700 {
                return Ok(());
            }
        }
        let (limit, budget) = if cover.tv {
            (200, 16 << 20)
        } else {
            (450, u64::MAX)
        };
        let mut total: u64 = self.sizes.iter().map(|row| row.1).sum();
        let mut count = self.sizes.len();
        self.sizes.retain(|(path, size)| {
            if count <= limit && total <= budget {
                return true;
            }
            if fs::remove_file(path).is_err() && path.exists() {
                return true;
            }
            total -= size;
            count -= 1;
            false
        });
        Ok(())
    }
}

/// # Safety
/// Both pointers must reference readable bytes for the supplied lengths.
/// The caller owns both buffers and retains them throughout this call.
#[no_mangle]
pub unsafe extern "C" fn vesper_store_poster(
    input: *const u8,
    len: usize,
    data: *const u8,
    size: usize,
) -> u8 {
    if input.is_null()
        || data.is_null()
        || !(1..=65536).contains(&len)
        || !(1..=WINDOWS_MAX as usize).contains(&size)
    {
        return 0;
    }
    let input = unsafe { std::slice::from_raw_parts(input, len) };
    let Some(cover) = serde_json::from_slice(input)
        .ok()
        .as_ref()
        .and_then(Cover::new)
    else {
        return 0;
    };
    if size as u64 > cover.max() {
        return 0;
    }
    let bytes = unsafe { std::slice::from_raw_parts(data, size) };
    INDEX
        .lock()
        .is_ok_and(|mut index| index.save(cover, bytes).is_ok()) as u8
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn image_sources_only_rebase_verified_zona_paths() {
        let sources =
            |url: &str| handle(&json!({"op":"poster.sources","url":url})).unwrap()["urls"].clone();
        for (path, count) in [
            ("images/film_240/5512/5512084.jpg", 4),
            ("images/backdrop_1280/83/83927.jpg", 4),
            ("3096/3096150/bigthumb0.jpg", 5),
            ("2790/2790709/frame00001.jpg", 5),
        ] {
            let url = format!("https://img2.zonapic.com/{path}");
            let rows = sources(&url);
            let urls = rows.as_array().unwrap();
            assert_eq!(urls.len(), count);
            assert!(urls.contains(&json!(url)));
            for entry in urls {
                let target = entry.as_str().unwrap();
                assert!(target.ends_with(path));
                assert_eq!(resolve(target).as_deref(), Some(target));
            }
        }
        assert_eq!(
            sources("https://img1.zonapic.com/images/film_240/1/1.jpg?key=x"),
            json!([])
        );
        assert_eq!(
            sources("https://img1.zonapic.com.evil/1/1/frame1.jpg"),
            json!([])
        );
        let other = "https://pic.rtbcdn.ru/1/1/frame1.jpg";
        assert_eq!(sources(other), json!([other]));
        assert_eq!(
            sources("https://aniliberty.top/storage/releases/posters/7/test.jpg"),
            json!(["https://api.anilibria.app/storage/releases/posters/7/test.jpg"])
        );
    }
    #[test]
    fn liberty_posters_accept_current_and_saved_addresses_only() {
        for host in ["api.anilibria.app", "aniliberty.top"] {
            assert!(public(&format!(
                "https://{host}/storage/releases/posters/77/poster.jpg"
            )));
        }
        assert!(!public(
            "https://api.anilibria.app.example.org/storage/releases/posters/77/poster.jpg"
        ));
        assert!(!public(
            "https://api.anilibria.app/api/v1/anime/releases/77"
        ));
    }

    #[test]
    fn original_paths_and_budget_survive_restart() {
        let dir = std::env::temp_dir().join(format!(
            "vesper-covers-{}-{:?}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let tv = |index| json!({"directory":dir,"url":format!("https://smotret-anime.org/posters/{index}.314.jpg"),"op":"poster.lookup"});
        let store = |request: Value, data: &[u8]| {
            let input = serde_json::to_vec(&request).unwrap();
            unsafe { vesper_store_poster(input.as_ptr(), input.len(), data.as_ptr(), data.len()) }
        };
        assert_eq!(store(json!({"directory":dir,"hash":"../state"}), b"x"), 0);
        assert_eq!(
            store(
                json!({"directory":dir,"url":"https://smotret-anime.org/posters/1.1.jpg?token=x"}),
                b"x"
            ),
            0
        );
        fs::create_dir_all(dir.join("covers-v1")).unwrap();
        let other = dir.join("covers-v1/unknown");
        fs::write(&other, b"").unwrap();
        for id in 1..=201 {
            assert_eq!(store(tv(id), b"cover"), 1);
        }
        assert_eq!(handle(&tv(1)).unwrap()["fresh"], false);
        assert_eq!(
            fs::read(dir.join("covers-v1/smotret-anime.org_posters_201.314.jpg")).unwrap(),
            b"cover"
        );
        let win = json!({"directory":dir,"hash":"a".repeat(64),"op":"poster.lookup"});
        assert_eq!(store(win.clone(), b"win"), 1);
        assert_eq!(handle(&win).unwrap()["fresh"], true);
        assert!(other.exists());
        let mut second = Index::default();
        second.scan(&dir.join("covers-v1"), true).unwrap();
        assert_eq!(second.sizes.len(), 200);
        fs::remove_dir_all(dir).unwrap();
    }
}
