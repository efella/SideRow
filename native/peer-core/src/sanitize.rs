//! Cleaning for everything a peer can type or send that ends up on someone else's screen.

use std::collections::{HashMap, VecDeque};

use serde_json::{json, Map, Value};
use unicode_normalization::UnicodeNormalization;
use url::Url;

pub const PLAYLIST_MAX_ITEMS: usize = 128;
pub const PLAYLIST_MAX_BYTES: usize = 20_480;
pub const URL_MAX_LENGTH: usize = 2048;
pub const REACTIONS: [&str; 6] = ["😂", "🔥", "😱", "❤️", "👏", "💀"];
const REACTION_MAX: usize = 3;
const REACTION_WINDOW_MS: u64 = 2000;
const MAX_SAFE_INTEGER: u64 = (1 << 53) - 1;

/// Unicode category Cf. Hidden and direction-changing characters can disguise a name.
fn is_format_char(c: char) -> bool {
    matches!(c as u32,
        0xAD | 0x600..=0x605 | 0x61C | 0x6DD | 0x70F | 0x890..=0x891 | 0x8E2 | 0x180E
        | 0x200B..=0x200F | 0x202A..=0x202E | 0x2060..=0x2064 | 0x2066..=0x206F | 0xFEFF
        | 0xFFF9..=0xFFFB | 0x110BD | 0x110CD | 0x13430..=0x1343F | 0x1BCA0..=0x1BCA3
        | 0x1D173..=0x1D17A | 0xE0001 | 0xE0020..=0xE007F)
}

fn clean(text: Option<&str>, max: usize) -> String {
    let kept: String = text
        .unwrap_or_default()
        .nfc()
        .filter(|c| !c.is_control() && !is_format_char(*c))
        .collect();
    kept.trim().chars().take(max).collect()
}

pub fn name(text: Option<&str>) -> String {
    clean(text, 32)
}

pub fn title(text: Option<&str>) -> String {
    clean(text, 160)
}

pub fn media_url(raw: Option<&str>) -> Option<String> {
    let text = raw?.trim();
    if text.is_empty()
        || text.encode_utf16().count() > URL_MAX_LENGTH
        || text.starts_with('-')
        || text.contains(char::is_control)
    {
        return None;
    }
    let url = Url::parse(text).ok()?;
    let ok = matches!(url.scheme(), "http" | "https")
        && url.host_str().is_some_and(|h| !h.is_empty())
        && url.username().is_empty()
        && url.password().is_none();
    ok.then(|| url.to_string())
}

fn count(value: Option<&Value>) -> u64 {
    value
        .and_then(Value::as_u64)
        .filter(|n| *n <= MAX_SAFE_INTEGER)
        .unwrap_or(0)
}

pub fn room_url(raw: &Value) -> Option<Value> {
    let raw = raw.as_object()?;
    let url = media_url(raw.get("url").and_then(Value::as_str))?;
    let mut label = title(raw.get("title").and_then(Value::as_str));
    if label.is_empty() {
        let host = Url::parse(&url).ok()?.host_str().map(str::to_owned);
        label = title(host.as_deref());
    }
    Some(json!({
        "url": url,
        "title": label,
        "durationMs": count(raw.get("durationMs")),
        "revision": count(raw.get("revision")),
    }))
}

pub fn playlist(raw: &Value) -> Option<Value> {
    let raw = raw.as_object()?;
    let source = raw.get("items")?.as_array()?;
    if source.len() > PLAYLIST_MAX_ITEMS {
        return None;
    }
    let mut items = Vec::with_capacity(source.len());
    for item in source {
        let item = item.as_object()?;
        let id: String = item
            .get("id")
            .and_then(Value::as_str)?
            .trim()
            .chars()
            .take(32)
            .collect();
        let label = title(item.get("title").and_then(Value::as_str));
        if id.is_empty() || label.is_empty() {
            return None;
        }
        let hash = item
            .get("fileHash")
            .and_then(Value::as_str)
            .filter(|h| h.len() == 64 && h.bytes().all(|b| b.is_ascii_hexdigit()))
            .unwrap_or_default()
            .to_ascii_uppercase();
        let mut clean = Map::new();
        clean.insert("id".into(), id.into());
        clean.insert("title".into(), label.into());
        clean.insert("durationMs".into(), count(item.get("durationMs")).into());
        clean.insert("fileHash".into(), hash.into());
        clean.insert("size".into(), count(item.get("size")).into());
        match item.get("url") {
            None | Some(Value::Null) => {}
            Some(Value::String(s)) if s.is_empty() => {}
            // One bad link rejects the whole list, so a peer never sees a silently edited one.
            Some(other) => {
                clean.insert("url".into(), media_url(other.as_str())?.into());
            }
        }
        items.push(Value::Object(clean));
    }
    let active = raw
        .get("activeIndex")
        .and_then(Value::as_i64)
        .filter(|i| (0..items.len() as i64).contains(i))
        .unwrap_or(-1);
    let clean =
        json!({"revision": count(raw.get("revision")), "activeIndex": active, "items": items});
    (clean.to_string().len() <= PLAYLIST_MAX_BYTES).then_some(clean)
}

#[derive(Default)]
pub struct ReactionLimiter(HashMap<String, VecDeque<u64>>);

impl ReactionLimiter {
    pub fn allow(&mut self, peer: &str, now: u64) -> bool {
        let times = self.0.entry(peer.to_owned()).or_default();
        while times
            .front()
            .is_some_and(|at| now.saturating_sub(*at) >= REACTION_WINDOW_MS)
        {
            times.pop_front();
        }
        if times.len() >= REACTION_MAX {
            return false;
        }
        times.push_back(now);
        true
    }

    pub fn forget(&mut self, peer: &str) {
        self.0.remove(peer);
    }
}
