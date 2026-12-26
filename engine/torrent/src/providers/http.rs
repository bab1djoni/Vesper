use super::Error;
use reqwest::{Client, Url};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

#[cfg(test)]
type Mock = Box<dyn Fn(&str, Option<&str>) -> Result<String, Error> + Send + Sync>;

pub(super) struct Http {
    client: Client,
    #[cfg(test)]
    mock: Option<Mock>,
}

pub(super) fn https(raw: &str) -> bool {
    if !raw.starts_with("https://")
        || raw.len() > 8192
        || raw
            .chars()
            .any(|c| c.is_control() || c.is_whitespace() || matches!(c, '#' | '\\'))
    {
        return false;
    }
    let authority = raw[8..].split(['/', '?']).next().unwrap_or("");
    !authority.contains('@')
        && Url::parse(raw).is_ok_and(|url| url.port().is_none() && url.domain().is_some())
}

impl Http {
    pub(super) fn new(agent: &str) -> Result<Self, Error> {
        if agent.len() > 512 || !agent.is_ascii() || agent.bytes().any(|c| c.is_ascii_control()) {
            return Err(Error::Invalid);
        }
        let client = Client::builder()
            .https_only(true)
            .redirect(reqwest::redirect::Policy::none())
            .connect_timeout(Duration::from_secs(4))
            .timeout(Duration::from_secs(11))
            .user_agent(if agent.is_empty() {
                "Vesper/2.5.10"
            } else {
                agent
            })
            .build()
            .map_err(|_| Error::Network)?;
        Ok(Self {
            client,
            #[cfg(test)]
            mock: None,
        })
    }

    #[cfg(test)]
    pub(super) fn mock(
        f: impl Fn(&str, Option<&str>) -> Result<String, Error> + Send + Sync + 'static,
    ) -> Self {
        Self {
            mock: Some(Box::new(f)),
            ..Self::new("").unwrap()
        }
    }

    pub(super) async fn get(&self, url: &str, limit: usize) -> Result<String, Error> {
        self.request(url, None, limit).await
    }
    pub(super) async fn post(&self, url: &str, form: &str, limit: usize) -> Result<String, Error> {
        self.request(url, Some(form), limit).await
    }
    async fn request(&self, url: &str, form: Option<&str>, limit: usize) -> Result<String, Error> {
        if !https(url) || form.is_some_and(|s| s.len() > 8192) {
            return Err(Error::Invalid);
        }
        #[cfg(test)]
        if let Some(mock) = &self.mock {
            let text = mock(url, form)?;
            return if text.len() <= limit {
                Ok(text)
            } else {
                Err(Error::Invalid)
            };
        }
        let mut req = if let Some(form) = form {
            self.client
                .post(url)
                .header(
                    "Content-Type",
                    "application/x-www-form-urlencoded; charset=UTF-8",
                )
                .body(form.to_owned())
        } else {
            self.client.get(url)
        };
        if url.starts_with("https://animego.me/player/") {
            req = req.header("X-Requested-With", "XMLHttpRequest");
        }
        if url.starts_with("https://aniboom.one/embed/") {
            req = req.header("Referer", "https://animego.me/");
        }
        if url.starts_with("https://apirn1.mzona.net/") {
            req = req.header("Accept", "application/json");
        }
        if url.starts_with("https://apirn1.mzona.net/getVideoSources?") {
            let now = SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .map_err(|_| Error::Invalid)?;
            req = req
                .header("X-Zona-App-Version", "1080")
                .header("X-Zona-Ts", now.as_secs());
        }
        let response = req.send().await.map_err(|_| Error::Network)?;
        match response.status().as_u16() {
            200 => {}
            451 => return Err(Error::Legal),
            code => return Err(Error::Status(code)),
        }
        let bytes = crate::catalog::read_body(response, limit)
            .await
            .map_err(|_| Error::Network)?;
        String::from_utf8(bytes).map_err(|_| Error::Invalid)
    }

    // Only the first MP4 box header is needed to validate a direct publication.
    pub(super) async fn probe(&self, url: &str, expected: Option<u64>) -> Result<bool, Error> {
        if !https(url) {
            return Ok(false);
        }
        #[cfg(test)]
        if let Some(mock) = &self.mock {
            return Ok(mock(url, Some("bytes=0-15"))? == "mp4");
        }
        let response = self
            .client
            .get(url)
            .header("Range", "bytes=0-15")
            .header("Accept-Encoding", "identity")
            .send()
            .await
            .map_err(|_| Error::Network)?;
        if !response.status().is_success() {
            return Err(Error::Status(response.status().as_u16()));
        }
        let headers = response.headers();
        let header = |name: &str| {
            headers
                .get(name)
                .and_then(|v| v.to_str().ok())
                .unwrap_or("")
        };
        let size = header("content-range")
            .strip_prefix("bytes 0-15/")
            .and_then(|v| v.parse::<u64>().ok())
            .unwrap_or(0);
        if response.status() != 206
            || response.content_length() != Some(16)
            || !(17..=64 << 30).contains(&size)
            || expected.is_some_and(|v| v != size)
            || !header("content-type")
                .split(';')
                .next()
                .unwrap_or("")
                .trim()
                .eq_ignore_ascii_case("video/mp4")
        {
            return Ok(false);
        }
        let bytes = crate::catalog::read_body(response, 16)
            .await
            .map_err(|_| Error::Network)?;
        if bytes.len() != 16 || !matches!(&bytes[4..8], b"ftyp" | b"styp") {
            return Ok(false);
        }
        let length = u32::from_be_bytes(bytes[..4].try_into().unwrap()) as u64;
        let (length, min) = if length == 1 {
            (u64::from_be_bytes(bytes[8..].try_into().unwrap()), 16)
        } else {
            (length, 8)
        };
        Ok((min..=size.min(1024 * 1024)).contains(&length))
    }
}
