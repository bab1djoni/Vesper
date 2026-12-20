//! Request ownership and bounded RAM caches. Keys are local to an adapter.
//! The client keeps tasks and native object references by opaque ticket only.
use super::provider_policy as policy;
use serde_json::{json, Value};
use std::collections::HashMap;
use std::sync::{LazyLock, Mutex};
use std::time::Instant;

struct Flight {
    ticket: u64,
    waiters: usize,
}

#[derive(Default)]
struct Pool {
    active: HashMap<String, Flight>,
    // Refresh invalidates a result but existing callers still own the old task.
    replaced: HashMap<u64, usize>,
    ready: Vec<Entry>,
}

struct Entry {
    key: String,
    ticket: u64,
    saved: u64,
    ttl: u64,
    stale: u64,
    payload: Option<Value>,
}

#[derive(Default)]
struct Registry {
    next: u64,
    pools: HashMap<u64, Pool>,
}

static REQUESTS: LazyLock<Mutex<Registry>> = LazyLock::new(Default::default);
static START: LazyLock<Instant> = LazyLock::new(Instant::now);

pub(super) fn handle(r: &Value) -> Option<Value> {
    let now = r["now"]
        .as_u64()
        .unwrap_or_else(|| START.elapsed().as_millis() as u64);
    REQUESTS.lock().ok()?.apply(r, now)
}

impl Entry {
    fn valid(&self, now: u64, offline: bool) -> bool {
        now.checked_sub(self.saved)
            .is_some_and(|age| age < if offline { self.stale } else { self.ttl })
    }
}

fn limits(r: &Value) -> Option<(usize, u64, u64)> {
    let (cap, ttl) = match r["kind"].as_str()? {
        "torrent" => {
            let cap = match r["platform"].as_str() {
                Some("tv") => 1,
                Some("mac") => 12,
                _ => 32,
            };
            (
                r["capacity"].as_u64().unwrap_or(cap).clamp(1, 32) as usize,
                r["ttl"].as_u64().unwrap_or(120_000),
            )
        }
        "cinema" => (24, 600_000),
        "poster.cooldown" => (1, 600_000),
        "shiki" => (1, policy::SHIKI_DELAY_MS),
        "poster.small" => (220, u64::MAX),
        "poster.large" => (10, u64::MAX),
        "episode" => (1, policy::stream_ttl(r["provider"].as_str()?) * 1000),
        "anime" => (64, policy::stream_ttl(r["provider"].as_str()?) * 1000),
        "release" => (3, policy::stream_ttl("aniliberty") * 1000),
        "preview" => (
            12,
            r["providers"]
                .as_array()?
                .iter()
                .filter_map(Value::as_str)
                .map(policy::stream_ttl)
                .min()?
                * 1000,
        ),
        "image" => (
            1500,
            if r["payload"] == true {
                21_600_000
            } else {
                1_800_000
            },
        ),
        "catalog" => {
            let limit = r["capacity"].as_u64().filter(|n| (1..=4096).contains(n))?;
            return Some((limit as usize, r["ttl"].as_u64()?, r["stale"].as_u64()?));
        }
        _ => return None,
    };
    Some((cap, ttl, ttl))
}

impl Registry {
    fn apply(&mut self, r: &Value, now: u64) -> Option<Value> {
        let op = r["op"].as_str()?;
        self.next = self.next.checked_add(1)?;
        let ticket = self.next;
        if op == "request.open" {
            return Some(json!({"scope":ticket}));
        }
        if op == "request.context" {
            let query = r["query"].as_object()?;
            return Some(
                json!({"key":serde_json::to_string(&(&r["origin"],&r["film"],query)).ok()?}),
            );
        }
        let scope = r["scope"].as_u64()?;
        let pool = self.pools.entry(scope).or_default();
        let reply = if op == "request.clear" {
            pool.invalidate();
            pool.ready.clear();
            Some(json!({}))
        } else {
            pool.apply(r, op, ticket, now)
        };
        if pool.active.is_empty() && pool.ready.is_empty() && pool.replaced.is_empty() {
            self.pools.remove(&scope);
        }
        reply
    }
}

impl Pool {
    fn invalidate(&mut self) {
        for (_, flight) in self.active.drain() {
            self.replaced.insert(flight.ticket, flight.waiters);
        }
    }

    fn apply(&mut self, r: &Value, op: &str, ticket: u64, now: u64) -> Option<Value> {
        if op == "request.values" {
            return Some(
                json!({"tickets":self.ready.iter().filter(|e|e.valid(now,false)).map(|e|e.ticket).collect::<Vec<_>>()}),
            );
        }
        let key = r["key"].as_str()?;
        let mut retired = vec![];
        let mut id = ticket;
        if op == "request.leave" {
            let owner = r["ticket"].as_u64()?;
            if let Some(active) = self.active.get_mut(key).filter(|f| f.ticket == owner) {
                active.waiters -= 1;
                if active.waiters == 0 {
                    self.active.remove(key);
                    return Some(json!({"cancel":true}));
                }
            }
            if let Some(waiters) = self.replaced.get_mut(&owner) {
                *waiters -= 1;
                if *waiters == 0 {
                    self.replaced.remove(&owner);
                    return Some(json!({"cancel":true}));
                }
            }
            return Some(json!({"cancel":false}));
        }
        if op == "request.finish" {
            if let Some(ticket) = r["ticket"].as_u64() {
                if self.replaced.remove(&ticket).is_some() {
                    return Some(json!({"stored":false}));
                }
            }
            let Some(owner) = self.active.get(key).map(|f| f.ticket) else {
                return Some(json!({"stored":false}));
            };
            if r["ticket"].as_u64().is_some_and(|t| t != owner) {
                return Some(json!({"stored":false}));
            }
            self.active.remove(key);
            if r["keep"] != true {
                return Some(json!({"stored":false,"ticket":owner}));
            }
            id = owner;
        }
        let index = self.ready.iter().position(|e| e.key == key);
        if matches!(op, "request.get" | "request.begin") && r["refresh"] != true {
            if let Some(i) = index.filter(|&i| self.ready[i].valid(now, r["offline"] == true)) {
                let entry = self.ready.remove(i);
                let mut hit = json!({"status":"hit","ticket":entry.ticket,
                    "remaining":entry.ttl.saturating_sub(now-entry.saved)});
                if let Some(v) = &entry.payload {
                    if let Some(row) = r["row"].as_str() {
                        hit["payload"] = v.get(row).cloned().unwrap_or(Value::Null);
                    } else {
                        hit["payload"] = v.clone();
                    }
                }
                self.ready.push(entry);
                return Some(hit);
            }
            if op == "request.get" {
                if let Some(i) = index.filter(|&i| {
                    !self.ready[i].valid(now, true) && !self.ready[i].valid(now, false)
                }) {
                    retired.push(self.ready.remove(i).ticket);
                }
                return Some(json!({"status":"miss","retired":retired}));
            }
            if let Some(pending) = self.active.get_mut(key) {
                pending.waiters = pending.waiters.checked_add(1)?;
                return Some(json!({"status":"join","ticket":pending.ticket}));
            }
        }
        if let Some(i) = index {
            retired.push(self.ready.remove(i).ticket);
        }
        match op {
            "request.remove" => {
                self.active.remove(key);
                Some(json!({"retired":retired}))
            }
            "request.begin" => {
                // TV keeps exactly one selected episode per studio. A late
                // completion from a previous episode must not displace it.
                if r["kind"] == "episode" {
                    self.invalidate();
                    retired.extend(self.ready.drain(..).map(|e| e.ticket));
                }
                if let Some(old) = self
                    .active
                    .insert(key.to_owned(), Flight { ticket, waiters: 1 })
                {
                    self.replaced.insert(old.ticket, old.waiters);
                }
                Some(json!({"status":"start","ticket":ticket,"retired":retired}))
            }
            "request.put" | "request.finish" => {
                let (capacity, ttl, stale) = limits(r)?;
                if op == "request.put" {
                    self.active.remove(key);
                }
                if self.ready.len() >= capacity {
                    self.ready.retain(|e| {
                        if e.valid(now, true) {
                            return true;
                        }
                        retired.push(e.ticket);
                        false
                    });
                    while self.ready.len() >= capacity {
                        retired.push(self.ready.remove(0).ticket);
                    }
                }
                self.ready.push(Entry {
                    key: key.to_owned(),
                    ticket: id,
                    saved: now,
                    ttl,
                    stale,
                    payload: r.get("payload").cloned(),
                });
                Some(json!({"ticket":id,"stored":true,"ttl":ttl,"retired":retired}))
            }
            _ => None,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn cancelled_refresh_and_clear_never_republish_an_old_result() {
        let mut db = Registry::default();
        let mut call = |op: &str, ticket: u64, now: u64| {
            db.apply(&json!({"op":op,"scope":1,"key":"k","ticket":ticket,"kind":"release","keep":true,"payload":"data"}),now).unwrap()
        };
        let first = call("request.begin", 0, 0)["ticket"].as_u64().unwrap();
        assert_eq!(call("request.begin", 0, 1)["status"], "join");
        call("request.clear", 0, 1);
        let next = call("request.begin", 0, 2)["ticket"].as_u64().unwrap();
        assert_eq!(call("request.finish", first, 3)["stored"], false);
        assert_eq!(call("request.finish", next, 4)["stored"], true);
        assert_eq!(call("request.get", 0, 120003)["payload"], "data");
        assert_eq!(call("request.get", 0, 120004)["status"], "miss");
    }
    #[test]
    fn cancel_only_the_last_waiter_and_ignore_late_completions() {
        let mut db = Registry::default();
        let mut call = |op: &str, ticket: u64| {
            db.apply(
                &json!({"op":op,"scope":1,"key":"k","ticket":ticket,"kind":"torrent","keep":true}),
                0,
            )
            .unwrap()
        };
        let first = call("request.begin", 0)["ticket"].as_u64().unwrap();
        assert_eq!(call("request.begin", 0)["ticket"], first);
        assert_eq!(call("request.leave", first)["cancel"], false);
        assert_eq!(call("request.leave", first)["cancel"], true);
        let next = call("request.begin", 0)["ticket"].as_u64().unwrap();
        assert_eq!(call("request.finish", first)["stored"], false);
        assert_eq!(call("request.finish", next)["ttl"], 120000);
        assert_eq!(call("request.get", 0)["ticket"], next);
    }

    #[test]
    fn selections_match_the_whole_search_and_expire_in_memory() {
        let mut db = Registry::default();
        let mut key = |s| {
            db.apply(
                &json!({"op":"request.context","query":{"season":s,"episode":1},"origin":"a"}),
                0,
            )
            .unwrap()["key"]
                .clone()
        };
        let one = key(1);
        let two = key(2);
        let result = db
            .apply(
                &json!({"scope":1,"key":one,"op":"request.put","kind":"torrent","platform":"tv",
            "payload":{"a":{"id":"a"},"b":{"id":"b"}}}),
                1,
            )
            .unwrap();
        let mut get = |key: &Value, now| {
            db.apply(
                &json!({"scope":1,"op":"request.get","key":key,"row":"b"}),
                now,
            )
            .unwrap()
        };
        assert_eq!(get(&two, 2)["status"], "miss");
        assert_eq!(get(&one, 120000)["payload"], json!({"id":"b"}));
        assert_eq!(get(&one, 120001)["retired"][0], result["ticket"]);
        assert!(db.pools.is_empty());
    }
    #[test]
    fn refresh_preserves_cancellation_of_previous_waiters() {
        let mut registry = Registry::default();
        let mut call = |op: &str, ticket: u64, refresh: bool| {
            registry
                .apply(
                    &json!({"scope":1,"key":"a","ticket":ticket,"op":op,"refresh":refresh}),
                    0,
                )
                .unwrap()
        };
        let first = call("request.begin", 0, false)["ticket"].as_u64().unwrap();
        assert_eq!(call("request.begin", 0, false)["status"], "join");
        let next = call("request.begin", 0, true)["ticket"].as_u64().unwrap();
        assert_eq!(call("request.leave", first, false)["cancel"], false);
        assert_eq!(call("request.leave", first, false)["cancel"], true);
        assert_eq!(call("request.leave", next, false)["cancel"], true);
        assert!(registry.pools.is_empty());
    }
    #[test]
    fn throttle_does_not_slide_on_lookup() {
        let mut db = Registry::default();
        let mut call = |op: &str, now| {
            db.apply(
                &json!({"scope":1,"kind":"shiki","key":"shiki","op":op}),
                now,
            )
            .unwrap()
        };
        assert_eq!(call("request.get", 0)["status"], "miss");
        call("request.put", 3);
        assert_eq!(
            call("request.get", 4)["remaining"],
            policy::SHIKI_DELAY_MS - 1
        );
        assert_eq!(
            call("request.get", 3 + policy::SHIKI_DELAY_MS)["status"],
            "miss"
        );
    }
    #[test]
    fn ttl_is_the_shortest_lived_provider() {
        assert_eq!(
            limits(&json!({"kind":"cinema"})),
            Some((24, 600000, 600000))
        );
        assert_eq!(
            limits(&json!({"kind":"preview","providers":["aniliberty","anidub"]})),
            Some((12, 45000, 45000))
        );
    }
}
