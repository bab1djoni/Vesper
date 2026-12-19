//! Only select known origins. Neither registry entries nor cached URLs may introduce new hosts.
use super::{
    read_body,
    sites::{Listing, Site},
    Client, Query,
};
use serde::{Deserialize, Serialize};
use std::time::{Duration, SystemTime, UNIX_EPOCH};
use tokio::time::timeout;

const ALLOWED: [&str; 2] = ["https://rutor.info", "https://rutor.is"];
const DEFINITION:&str="https://raw.githubusercontent.com/Jackett/Jackett/master/src/Jackett.Common/Definitions/rutor.yml";
const CACHE: &str = "vesper-mirrors-rutor.json";

#[derive(Default, Serialize, Deserialize)]
struct State {
    active: Vec<String>,
    refresh: u64,
    preferred: String,
    until: u64,
}

fn links(body: &str) -> Vec<String> {
    let mut id = false;
    let mut inside = false;
    let mut values = vec![];
    for line in body.lines().map(str::trim_end) {
        if line.is_empty() || line.trim_start().starts_with('#') {
            continue;
        }
        if !inside {
            if line == "id: rutor" {
                id = true;
            }
            if id && line == "links:" {
                inside = true;
            }
            continue;
        }
        let Some(value) = line.strip_prefix("  - ") else {
            break;
        };
        let origin = value.split(" #").next().unwrap_or_default().trim();
        values.push(origin.strip_suffix('/').unwrap_or(origin));
    }
    ALLOWED
        .iter()
        .filter(|host| values.contains(host))
        .map(|&s| s.to_owned())
        .collect()
}

async fn refresh(client: &Client) -> Result<Vec<String>, ()> {
    let response = client.get(DEFINITION).send().await.map_err(|_| ())?;
    if response.status() != 200 {
        return Err(());
    }
    let data = read_body(response, 65536).await?;
    Ok(links(std::str::from_utf8(&data).map_err(|_| ())?))
}

impl State {
    fn load() -> Self {
        if cfg!(target_os = "android")
            && std::fs::metadata(CACHE).is_ok_and(|m| m.is_file() && m.len() <= 4096)
        {
            if let Ok(data) = std::fs::read(CACHE) {
                return serde_json::from_slice(&data).unwrap_or_default();
            }
        }
        Self::default()
    }
    fn save(&self) {
        if !cfg!(target_os = "android") {
            return;
        }
        if let Ok(mut tmp) = tempfile::NamedTempFile::new_in(".") {
            if serde_json::to_writer(&mut tmp, self).is_ok() {
                let _ = tmp.persist(CACHE);
            }
        }
    }
    fn origins(&self, now: u64) -> Vec<&'static str> {
        let mut active: Vec<_> = ALLOWED
            .into_iter()
            .filter(|s| self.active.iter().any(|a| a == s))
            .collect();
        if active.is_empty() {
            active.extend(ALLOWED)
        }
        if self.until > now
            && self.until - now <= 21600
            && active.len() == 2
            && self.preferred == active[1]
        {
            active.swap(0, 1);
        }
        active
    }
}

pub(super) async fn search(
    site: Site,
    client: &Client,
    q: &Query,
    budget: Duration,
) -> Result<(Site, Vec<Listing>), ()> {
    if site.origin != ALLOWED[0] {
        return Ok((site, site.fetch(client, q).await?));
    }
    let now = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs();
    let mut state = State::load();
    let origins = state.origins(now);
    let attempts = async {
        for (i, &origin) in origins.iter().enumerate() {
            let trial = Site { origin, ..site };
            let limit = if i == 0 && origins.len() > 1 {
                budget / 2
            } else {
                budget
            };
            if let Ok(Ok(rows)) = timeout(limit, trial.fetch(client, q)).await {
                return Ok((trial, rows));
            }
        }
        Err(())
    };
    let mut dirty = false;
    let result = if state.refresh <= now || state.refresh - now > 86400 {
        // Refresh in parallel. Do not hold a successful search more than 75 ms.
        let update = timeout(Duration::from_millis(1200), refresh(client));
        tokio::pin!(attempts, update);
        let (res, change) = tokio::select! {
            res=&mut attempts=>(res, timeout(Duration::from_millis(75),&mut update).await.ok()),
            change=&mut update=>(attempts.await,Some(change)),
        };
        dirty = true;
        state.refresh = now
            + match change {
                Some(Ok(Ok(entries))) if !entries.is_empty() => {
                    state.active = entries;
                    86400
                }
                Some(_) => 3600,
                None => 600,
            };
        res
    } else {
        attempts.await
    };
    if let Ok((good, _)) = &result {
        if state.preferred != good.origin || state.until <= now || state.until - now > 21600 {
            state.preferred = good.origin.into();
            state.until = now + 21600;
            dirty = true;
        }
    }
    if dirty {
        state.save()
    }
    result
}

#[test]
fn mirror_policy() {
    let body="id: rutor\nlinks:\n  - https://rutor.is/\n  - https://rutor.is/\n  - https://rutor.info.evil.test/\n  - https://rutor.info@evil.test/\n  - http://rutor.info/\n  - https://rutor.info/search\nlegacylinks:\n  - https://rutor.info/";
    assert_eq!(links(body), [ALLOWED[1]]);
    assert!(links("id: other\nlinks:\n  - https://rutor.is/").is_empty());
    let state = State {
        active: vec!["https://untrusted.invalid".into()],
        preferred: ALLOWED[1].into(),
        until: 500,
        ..Default::default()
    };
    assert_eq!(state.origins(499), [ALLOWED[1], ALLOWED[0]]);
    assert_eq!(state.origins(501), ALLOWED);
}
