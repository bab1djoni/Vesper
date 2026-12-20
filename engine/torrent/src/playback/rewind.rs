//! A rewind playlist references opaque local segments, never signed URLs.
//! Both HTTP transports validate every resolved address before opening a bridge.
pub(crate) fn rewrite(text: &str) -> Result<(String, Vec<&str>), &'static str> {
    let mut list = String::new();
    let mut urls = Vec::new();
    let mut end = false;
    for (i, line) in text
        .trim_start_matches('\u{feff}')
        .lines()
        .map(str::trim)
        .enumerate()
    {
        if (i == 0 && line != "#EXTM3U")
            || line.starts_with("#EXT-X-KEY")
            || line.starts_with("#EXT-X-BYTERANGE")
            || line.starts_with("#EXT-X-STREAM-INF")
            || line.contains("URI=")
            || line.contains('\r')
        {
            return Err("playlist");
        }
        if line == "#EXT-X-ENDLIST" {
            end = true
        }
        if line.is_empty() || line.starts_with('#') {
            list.push_str(line)
        } else {
            if urls.len() >= 30000 {
                return Err("size");
            }
            list.push_str(&format!("{}.ts", urls.len()));
            urls.push(line);
        }
        list.push('\n');
    }
    if !end || urls.is_empty() {
        return Err("playlist");
    }
    Ok((list, urls))
}
