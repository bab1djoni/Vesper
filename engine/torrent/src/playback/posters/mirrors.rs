//! Sample actual downloads, without a separate speed test on every screen.
use crate::image_url::sources;
use std::collections::HashMap;
use std::sync::{LazyLock, Mutex};
use std::time::{Duration, Instant};

static SPEED: LazyLock<Mutex<Ranking>> = LazyLock::new(Default::default);

#[derive(Default)]
struct Ranking(HashMap<String, (Instant, Option<u64>)>);

fn host(url: &str) -> &str {
    url.split('/').nth(2).unwrap_or_default()
}

impl Ranking {
    fn order(&mut self, urls: &mut [String], now: Instant) {
        // Spread the first few simultaneous requests across unmeasured hosts.
        // Revisit a failed host after a minute, and refresh good samples periodically.
        urls.sort_by_key(|url| match self.0.get(host(url)) {
            Some(&(until, ms)) if until > now => ms.unwrap_or(u64::MAX),
            _ => 0,
        });
        let first = host(&urls[0]);
        if self.0.get(first).is_none_or(|(until, _)| *until <= now) {
            self.0
                .insert(first.into(), (now + Duration::from_secs(3), None));
        }
    }

    fn record(&mut self, url: &str, ok: bool, ms: u64, now: Instant) {
        let sample = ms.clamp(1, 60_000);
        let previous = self.0.get(host(url)).and_then(|(_, ms)| *ms);
        let average = previous.map_or(sample, |old| (old * 3 + sample) / 4);
        let ttl = Duration::from_secs(if ok { 300 } else { 60 });
        self.0
            .insert(host(url).into(), (now + ttl, ok.then_some(average)));
    }
}

pub(super) fn ordered(url: &str) -> Vec<String> {
    let mut urls = sources(url);
    if urls.len() > 1 {
        SPEED.lock().unwrap().order(&mut urls, Instant::now());
    }
    urls
}

pub(super) fn report(url: &str, ok: bool, ms: u64) {
    if sources(url).len() > 1 {
        SPEED.lock().unwrap().record(url, ok, ms, Instant::now());
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn learns_from_real_downloads_and_retries_failed_hosts_later() {
        let mut ranking = Ranking::default();
        let now = Instant::now();
        let mut urls = sources("https://img3.zonapic.com/images/film_240/1/1000.jpg");
        let original = urls[0].clone();
        ranking.order(&mut urls, now);
        ranking.order(&mut urls, now);
        assert_ne!(urls[0], original);
        for (url, ms) in urls.iter().zip([450, 120, 40, 260]) {
            ranking.record(url, true, ms, now);
        }
        let fastest = urls[2].clone();
        let next = urls[1].clone();
        ranking.order(&mut urls, now);
        assert_eq!(urls[0], fastest);
        ranking.record(&fastest, false, 1, now);
        ranking.order(&mut urls, now);
        assert_eq!(urls[0], next);
        assert_eq!(urls.last(), Some(&fastest));
        ranking.order(&mut urls, now + Duration::from_secs(61));
        assert_eq!(urls[0], fastest);
    }
}
