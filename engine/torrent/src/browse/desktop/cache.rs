//! macOS keeps the v3 page keys and the raw documents of earlier installations.
use super::*;
use sha2::{Digest, Sha256};
use std::{
    collections::HashMap,
    fs,
    path::{Path, PathBuf},
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc, Mutex,
    },
    time::{SystemTime, UNIX_EPOCH},
};
use tokio::sync::{OnceCell, Semaphore};

use vesper_torrent::provider_policy::{self as rules, CatalogKind as Kind};
type Pending = Arc<OnceCell<Result<Arc<str>, ()>>>;
pub(super) struct Session {
    client: reqwest::Client,
    bridge: Option<super::bridge::Bridge>,
    root: Option<PathBuf>,
    provider_cache: Option<PathBuf>,
    pub refresh: bool,
    dirty: AtomicBool,
    loads: Mutex<HashMap<String, Pending>>,
    gate: Semaphore,
    shiki: tokio::sync::Mutex<tokio::time::Instant>,
    #[cfg(test)]
    pub offline: bool,
}
fn now() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_millis() as u64
}
fn path(root: &Path, kind: &str, key: &str) -> PathBuf {
    root.join(kind)
        .join(format!("{:x}.json", Sha256::digest(key.as_bytes())))
}
fn read(file: &Path, limit: usize) -> Option<Value> {
    let f = fs::File::open(file).ok()?;
    if f.metadata().ok()?.len() > limit as u64 {
        return None;
    }
    let mut buf = Vec::new();
    f.take(limit as u64 + 1).read_to_end(&mut buf).ok()?;
    if buf.len() > limit {
        return None;
    }
    serde_json::from_slice(&buf).ok()
}
fn write(file: &Path, v: &Value) -> io::Result<()> {
    let dir = file.parent().ok_or(io::ErrorKind::InvalidInput)?;
    fs::create_dir_all(dir)?;
    let mut temp = tempfile::NamedTempFile::new_in(dir)?;
    temp.write_all(&serde_json::to_vec(v)?)?;
    temp.persist(file)?;
    Ok(())
}
fn prune(dir: &Path, max: usize, keep: usize) {
    let Ok(files) = dir.read_dir() else { return };
    let mut files: Vec<_> = files
        .flatten()
        .filter_map(|f| {
            let name = f.file_name();
            let hash = name.to_str()?.strip_suffix(".json")?;
            if hash.len() != 64
                || !hash.bytes().all(|c| c.is_ascii_hexdigit())
                || !f.file_type().ok()?.is_file()
            {
                return None;
            }
            Some((f.metadata().ok()?.modified().ok()?, f.path()))
        })
        .collect();
    if files.len() > max {
        files.sort_unstable_by_key(|f| std::cmp::Reverse(f.0));
        for (_, path) in files.into_iter().skip(keep) {
            let _ = fs::remove_file(path);
        }
    }
}
impl Drop for Session {
    fn drop(&mut self) {
        if let Some(root) = &self.root {
            prune(&root.join("raw"), 64, 44);
            prune(&root.join("results"), 40, 25)
        }
    }
}
impl Session {
    pub fn new(refresh: bool) -> Result<Self, ()> {
        let client = reqwest::Client::builder()
            .https_only(true)
            .redirect(reqwest::redirect::Policy::none())
            .user_agent("Vesper/1.8.6 Windows")
            .connect_timeout(Duration::from_secs(rules::CONNECT_SECONDS))
            .build()
            .map_err(|_| ())?;
        Ok(Self {
            client,
            bridge: None,
            provider_cache: None,
            root: std::env::var_os("VESPER_CATALOG_CACHE")
                .map(PathBuf::from)
                .filter(|p| p.is_absolute()),
            refresh,
            dirty: AtomicBool::new(false),
            loads: Mutex::new(HashMap::new()),
            gate: Semaphore::new(12),
            shiki: tokio::sync::Mutex::new(tokio::time::Instant::now()),
            #[cfg(test)]
            offline: false,
        })
    }
    pub fn use_client(&mut self) {
        // Ordinary HTTP and page caches belong to the client. A provider with
        // its own protocol (RUTUBE) must not spawn a second engine on a miss.
        self.provider_cache = self.root.take();
        self.bridge = Some(super::bridge::Bridge::start());
    }
    pub fn cacheable(&self) -> bool {
        !self.dirty.load(Ordering::Relaxed)
    }
    pub fn stale(&self) {
        self.dirty.store(true, Ordering::Relaxed)
    }
    pub fn cached(&self, section: &str, scope: &str, age: u64) -> Option<Value> {
        let file = path(
            self.root.as_ref()?,
            "results",
            &format!("{section}|{scope}"),
        );
        let v = read(&file, super::super::LIMIT)?;
        if v["version"] != 3
            || v["section"] != section
            || v["query"] != scope
            || !v["hasMore"].is_boolean()
            || array(&v["items"]).is_empty()
            || now().checked_sub(v["saved"].as_u64()?)? > age * 1000
        {
            return None;
        }
        Some(json!({"items":v["items"],"hasMore":v["hasMore"]}))
    }
    pub fn save(&self, section: &str, scope: &str, page: &Value) {
        if self.dirty.load(Ordering::Relaxed) || array(&page["items"]).is_empty() {
            return;
        }
        if let Some(root) = &self.root {
            let _ = write(
                &path(root, "results", &format!("{section}|{scope}")),
                &json!({
                    "version":3,"section":section,"query":scope,"saved":now(),"hasMore":page["hasMore"],"items":page["items"]
                }),
            );
        }
    }
    pub async fn get(&self, url: &str, kind: Kind) -> Result<Arc<str>, ()> {
        let cell = self
            .loads
            .lock()
            .map_err(|_| ())?
            .entry(url.into())
            .or_default()
            .clone();
        cell.get_or_init(|| self.fetch(url, kind)).await.clone()
    }
    pub async fn json(&self, url: &str) -> Result<Value, ()> {
        serde_json::from_str(&self.get(url, Api).await?).map_err(|_| ())
    }
    async fn fetch(&self, url: &str, kind: Kind) -> Result<Arc<str>, ()> {
        let (ttl, seconds, limit) = kind.limits();
        let cards = url.starts_with("https://rutube.ru/api/search/video/?vesper=cards-v1&");
        if let Some(bridge) = self
            .bridge
            .as_ref()
            .filter(|_| !cards || self.provider_cache.is_none())
        {
            let _permit = self.gate.acquire().await.map_err(|_| ())?;
            let label = match kind {
                Listing => "Listing",
                Feed => "Feed",
                Api => "Api",
                Detail => "Detail",
            };
            let body = bridge.fetch(url, label).await?;
            if body.len() > limit {
                return Err(());
            }
            return Ok(body.into());
        }
        let file = self
            .root
            .as_ref()
            .or(self.provider_cache.as_ref())
            .map(|root| path(root, "raw", url));
        let cached = file
            .as_ref()
            .and_then(|p| read(p, limit * 6 + 1024))
            .map(|v| {
                if v["Url"].is_string() {
                    json!({"url":v["Url"],"saved":v["Saved"],"body":v["Body"]})
                } else {
                    v
                }
            })
            .filter(|v| v["url"] == url && text(&v["body"]).len() <= limit);
        let age = cached
            .as_ref()
            .and_then(|v| now().checked_sub(v["saved"].as_u64()?))
            .unwrap_or(u64::MAX);
        if !self.refresh && age <= ttl * 1000 {
            return Ok(text(&cached.unwrap()["body"]).into());
        }
        let _shiki = if url.starts_with("https://shikimori.io/") {
            let mut next = self.shiki.lock().await;
            tokio::time::sleep_until(*next).await;
            *next = tokio::time::Instant::now() + Duration::from_millis(rules::SHIKI_DELAY_MS);
            Some(next)
        } else {
            None
        };
        let _permit = self.gate.acquire().await.map_err(|_| ())?;
        let result = async {
            #[cfg(test)]
            if self.offline {
                return Err(());
            }
            if cards {
                let u = url::Url::parse(url).map_err(|_| ())?;
                let params: HashMap<_, _> = u.query_pairs().collect();
                let rsp=vesper_torrent::lookup(&json!({"provider":"rutube","mode":"catalog","query":{
                    "title":params.get("query"),"year":params.get("year").and_then(|s|s.parse::<i32>().ok()).unwrap_or_default()}}).to_string()).await.map_err(|_|())?;
                return Ok(rsp["films"].to_string());
            }
            let mut rsp = self
                .client
                .get(url)
                .header("Accept-Language", "ru-RU,ru;q=0.9")
                .send()
                .await
                .map_err(|_| ())?;
            if rsp.status() != 200 || rsp.content_length().is_some_and(|s| s > limit as u64) {
                return Err(());
            }
            let mut bytes = Vec::new();
            while let Some(chunk) = rsp.chunk().await.map_err(|_| ())? {
                if chunk.len() > limit - bytes.len() {
                    return Err(());
                }
                bytes.extend_from_slice(&chunk)
            }
            String::from_utf8(bytes)
                .map(|s| s.trim_start_matches('\u{feff}').to_owned())
                .map_err(|_| ())
        };
        match timeout(Duration::from_secs(seconds), result).await {
            Ok(Ok(body)) if !body.trim().is_empty() => {
                if let Some(file) = file {
                    let _ = write(&file, &json!({"url":url,"saved":now(),"body":body}));
                }
                Ok(body.into())
            }
            _ if age < rules::STALE_RAW * 1000 => {
                self.stale();
                Ok(text(&cached.unwrap()["body"]).into())
            }
            _ => Err(()),
        }
    }
    pub async fn image(&self, url: &str) -> bool {
        if !gallery::allowed(url) {
            return false;
        }
        if let Some(bridge) = &self.bridge {
            return bridge.fetch(url, "Image").await.is_ok_and(|s| s == "1");
        }
        #[cfg(test)]
        if self.offline {
            return true;
        }
        let Ok(_guard) = self.gate.acquire().await else {
            return false;
        };
        timeout(Duration::from_secs(rules::IMAGE_SECONDS), async {
            for head in [true, false] {
                let request = if head {
                    self.client.head(url)
                } else {
                    self.client.get(url).header("Range", "bytes=0-0")
                };
                if let Ok(r) = request.send().await {
                    if r.status().is_success()
                        && r.content_length() != Some(0)
                        && r.headers()
                            .get("content-type")
                            .and_then(|h| h.to_str().ok())
                            .is_some_and(|s| s.starts_with("image/"))
                    {
                        return true;
                    }
                    if r.status() == 404 {
                        return false;
                    }
                }
            }
            false
        })
        .await
        .unwrap_or(false)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn offline(root: &Path) -> Session {
        let mut s = Session::new(false).unwrap();
        s.root = Some(root.into());
        s.offline = true;
        s
    }
    fn seed(root: &Path, url: &str, body: &str, age: u64) {
        write(
            &path(root, "raw", url),
            &json!({"url":url,"body":body,"saved":now()-age}),
        )
        .unwrap();
    }
    #[tokio::test]
    async fn stale_fallback_never_renews_page_or_raw_ttl() {
        let dir = tempfile::tempdir().unwrap();
        let root = dir.path();
        let url = format!("{ZONA}/movies");
        seed(root, &url, "old", 86_400_000);
        let file = path(root, "raw", &url);
        let original = fs::read(&file).unwrap();
        let s = offline(root);
        assert_eq!(&*s.get(&url, Listing).await.unwrap(), "old");
        assert!(!s.cacheable());
        s.save("movies", "key", &json!({"items":[{}],"hasMore":true}));
        assert!(s.cached("movies", "key", 600).is_none());
        assert_eq!(fs::read(&file).unwrap(), original);
        seed(root, &url, "expired", 8 * 86_400_000);
        assert!(offline(root).get(&url, Listing).await.is_err());
    }
    #[tokio::test]
    async fn search_deduplicates_before_saving_and_uses_only_its_own_scope() {
        let dir = tempfile::tempdir().unwrap();
        let root = dir.path();
        let s = offline(root);
        for (url, body) in [
            (format!("{ZONA}/search/Film"), "<html></html>"),
            (format!("{LIB}/app/search/releases?query=Film"), "[]"),
            (
                format!("{SHIKI}/api/animes?search=Film&limit=28&page=1&season=2024&censored=true"),
                "[]",
            ),
            (
                "https://rutube.ru/api/search/video/?vesper=cards-v1&year=2024&query=Film".into(),
                r#"[{"id":"rutube-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","type":"movie","name":"Film","year":2024,"poster":"https://pic.rtbcdn.ru/1.jpg"},
                {"id":"rutube-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","type":"movie","name":"Film","year":2024,"poster":"https://pic.rtbcdn.ru/2.jpg"}]"#,
            ),
        ] {
            seed(root, &url, body, 0)
        }
        for name in [
            "movies_id",
            "tv_id",
            "legends_id",
            "cartoons_id",
            "cartoons_tv_id",
        ] {
            seed(
                root,
                &format!("https://releases.yourok.ru/releases/{name}.json"),
                r#"{"items":[]}"#,
                0,
            )
        }
        let req = json!({"section":"search","query":"Film (2024)"});
        let reply = pages::load(&s, &req, |_| panic!()).await.unwrap();
        assert_eq!(array(&reply["items"]).len(), 1);
        assert_eq!(reply["allOk"], true);
        let cached = pages::load(&offline(root), &req, |_| panic!())
            .await
            .unwrap();
        assert_eq!(cached["items"], reply["items"]);
        assert!(cached.get("allOk").is_none());
        let other = json!({"section":"search","query":"Other (2024)"});
        assert!(array(
            &pages::load(&offline(root), &other, |_| panic!())
                .await
                .unwrap_or_default()["items"]
        )
        .is_empty());
    }
    #[tokio::test]
    async fn partial_home_emits_preview_but_does_not_cache_it() {
        let dir = tempfile::tempdir().unwrap();
        let root = dir.path();
        seed(
            root,
            &format!("{ZONA}/movies"),
            r#"<li class="results-item-wrap">
        <meta itemprop="image" content="https://img2.zonapic.com/images/film_240/1/1234.jpg">
        <a class="results-item" href="/movies/test"><div class="results-item-title">Тест</div>
        <span class="results-item-year">2024</span></a></li>"#,
            0,
        );
        seed(
            root,
            &format!("{ZONA}/movies/test"),
            r#"<video poster="https://img-vibio.imgzona.video/1/1234/frame00005.jpg"></video>"#,
            0,
        );
        let s = offline(root);
        let count = std::cell::Cell::new(0);
        let reply = pages::load(&s, &json!({"section":"home"}), |v| {
            assert_eq!(v["preview"], true);
            count.set(count.get() + 1);
            Ok(())
        })
        .await
        .unwrap();
        assert_eq!(count.get(), 1);
        assert_eq!(reply["items"][0]["id"], "zona/movies/test");
        assert_eq!(reply["hasMore"], true);
        assert!(!s.cacheable());
        assert!(!root.join("results").exists());
    }
}
