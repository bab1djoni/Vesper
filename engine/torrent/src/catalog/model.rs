use serde::{Deserialize, Serialize};

#[derive(Clone, Debug, Default, Deserialize, Serialize)]
#[serde(default)]
pub struct Query {
    pub title: String,
    pub original: String,
    pub year: i32,
    pub season: i32,
    pub episode: i32,
    pub chiq: bool,
    pub anime: bool,
    pub shiki: i32,
    pub liberty: i32,
}

#[derive(Clone, Debug, Default, Deserialize, Serialize, PartialEq, Eq)]
#[serde(default)]
pub struct Release {
    pub id: String,
    pub title: String,
    pub provider: String,
    pub audio: String,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub studios: Vec<String>,
    pub codec: String,
    pub height: i32,
    pub bytes: i64,
    pub seeds: i32,
    pub key: String,
    pub span: [i32; 4],
    #[serde(skip)]
    pub no_russian_audio: bool,
}
