use super::*;
use std::collections::BTreeSet;

fn positive(digits: &str, max_len: usize) -> Option<u32> {
    if digits.len() > max_len
        || digits.starts_with('0')
        || !digits.bytes().all(|c| c.is_ascii_digit())
    {
        return None;
    }
    digits.parse().ok()
}

fn season(base: &Url, link: ElementRef<'_>) -> Option<u32> {
    let href = link.attr("href")?;
    if href.len() > 300 {
        return None;
    }
    let url = base.join(href).ok()?;
    if url.origin() != base.origin()
        || !url.username().is_empty()
        || url.password().is_some()
        || url.query().is_some()
        || url.fragment().is_some()
    {
        return None;
    }
    positive(
        url.path()
            .strip_prefix(base.path())?
            .strip_prefix("/season-")?,
        3,
    )
}

pub(super) fn seasons(root: ElementRef<'_>, base: &str, profile: Profile) -> Vec<u32> {
    let Ok(url) = Url::parse(base) else {
        return Vec::new();
    };
    let links = if profile == Profile::Swift {
        css!("a[href]")
    } else {
        css!("a.entity-season")
    };
    let mut numbers = Vec::new();
    let mut seen = BTreeSet::new();
    for n in root.select(links).filter_map(|a| season(&url, a)) {
        if seen.insert(n) {
            numbers.push(n);
        }
    }
    if profile != Profile::Tv {
        numbers.sort_unstable();
    }
    numbers
}

fn matches(root: ElementRef<'_>, base: &Url, expected: u32) -> bool {
    let mut links = root.select(css!("a.entity-season")).peekable();
    if links.peek().is_some() && !links.any(|a| season(base, a) == Some(expected)) {
        return false;
    }
    let mut selected = root.select(css!("a.entity-season.is-selected")).peekable();
    if selected.peek().is_some() && !selected.any(|a| season(base, a) == Some(expected)) {
        return false;
    }
    root.select(css!("link[itemprop='url' i]"))
        .next()
        .is_none_or(|link| season(base, link) == Some(expected))
}

pub(super) fn episodes(root: ElementRef<'_>) -> BTreeMap<u32, String> {
    root.select(css!(".entity-episode-link[data-episode]"))
        .filter_map(|el| {
            let n = positive(el.attr("data-episode")?, 5)?;
            let name = first(el, css!(".entity-episode-name"));
            Some((
                n,
                if name.is_empty() {
                    format!("Серия {n}")
                } else {
                    name
                },
            ))
        })
        .collect()
}

pub(super) fn parse(
    op: &str,
    root: ElementRef<'_>,
    request: &Value,
    profile: Profile,
) -> Result<Value, ()> {
    if op == "zona.seasons" || profile != Profile::Tv {
        let path = request["path"].as_str().ok_or(())?;
        if !regex!(r"^/tvseries/[a-z0-9][a-z0-9-]{0,110}$").is_match(path) {
            return Err(());
        }
        let base = format!("{ORIGIN}{path}");
        if op == "zona.seasons" {
            return Ok(json!({"seasons":seasons(root, &base, profile)}));
        }
        let expected = request["season"]
            .as_u64()
            .filter(|n| (1..=999).contains(n))
            .ok_or(())?;
        if !matches(root, &Url::parse(&base).map_err(|_| ())?, expected as u32) {
            // A redirect to a different season must not populate the requested cache key.
            return Err(());
        }
    }
    let rows: Vec<_> = episodes(root)
        .into_iter()
        .map(|(number, title)| json!({ "number":number,"title":title }))
        .collect();
    Ok(json!({"episodes":rows}))
}
