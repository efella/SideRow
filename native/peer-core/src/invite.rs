//! `SR1-` invites: the JSON form a host shares and the compact binary form Discord carries.

use data_encoding::BASE64URL_NOPAD;
use serde_json::{json, Value};
use url::{Host, Url};

use crate::code::is_hex;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Invite {
    pub room: String,
    pub key: String,
    pub expires: u64,
    pub addrs: Vec<String>,
    pub relay: String,
    pub hint: Option<String>,
}

/// Accepts HTTPS relays, and plain HTTP only on this computer. Empty input means "no relay".
pub fn parse_relay_url(raw: &str) -> Option<String> {
    let raw = raw.trim();
    if raw.is_empty() {
        return Some(String::new());
    }
    let url = Url::parse(raw).ok()?;
    let loopback = match url.host()? {
        Host::Domain(name) => name == "localhost",
        Host::Ipv4(ip) => ip == std::net::Ipv4Addr::LOCALHOST,
        Host::Ipv6(ip) => ip.is_loopback(),
    };
    let allowed = (url.scheme() == "https" || (url.scheme() == "http" && loopback))
        && url.username().is_empty()
        && url.password().is_none()
        && url.fragment().is_none();
    allowed.then(|| url.to_string())
}

pub fn encode(
    room: &str,
    secret: &[u8],
    expires: u64,
    addrs: &[String],
    hint: Option<&str>,
    relay: &str,
) -> String {
    let mut invite = json!({
        "room": room, "key": hex::encode(secret), "expires": expires, "addrs": addrs, "hint": hint,
    });
    if !relay.is_empty() {
        invite["relay"] = json!(relay);
    }
    format!(
        "SR1-{}",
        BASE64URL_NOPAD.encode(invite.to_string().as_bytes())
    )
}

pub fn parse(raw: &str, now_ms: u64) -> Option<Invite> {
    let body = raw.strip_prefix("SR1-")?;
    if raw.len() <= 128 {
        // Strict decoding also rejects non-canonical spellings of the same bytes.
        parse_compact(&BASE64URL_NOPAD.decode(body.as_bytes()).ok()?, now_ms)
    } else if raw.len() <= 2048 {
        parse_json(body, now_ms)
    } else {
        None
    }
}

fn parse_json(body: &str, now_ms: u64) -> Option<Invite> {
    let bytes = BASE64URL_NOPAD
        .decode(body.trim_end_matches('=').as_bytes())
        .ok()?;
    let v: Value = serde_json::from_slice(&bytes).ok()?;
    let text = |name: &str| v.get(name).and_then(Value::as_str);
    let (room, key) = (text("room")?, text("key")?);
    let expires = v.get("expires")?.as_u64()?;
    let addrs = v.get("addrs")?.as_array()?;
    if !is_hex(room, 64) || !is_hex(key, 64) || expires <= now_ms || addrs.len() > 10 {
        return None;
    }
    Some(Invite {
        room: room.to_owned(),
        key: key.to_owned(),
        expires,
        addrs: addrs
            .iter()
            .map(|a| a.as_str().map(str::to_owned))
            .collect::<Option<_>>()?,
        relay: text("relay").unwrap_or_default().to_owned(),
        hint: text("hint").map(str::to_owned),
    })
}

fn parse_compact(buf: &[u8], now_ms: u64) -> Option<Invite> {
    const BASE: usize = 69;
    if !(BASE..=93).contains(&buf.len()) {
        return None;
    }
    let flags = buf[0];
    let custom_relay = flags & 0x08 != 0;
    let http = flags & 0x10 != 0;
    if flags & 0x07 != 1 || flags & 0xe0 != 0 || (http && !custom_relay) {
        return None;
    }
    let expires = u32::from_be_bytes(buf[65..69].try_into().ok()?) as u64 * 1000;
    if expires <= now_ms {
        return None;
    }
    let relay = if custom_relay {
        let len = *buf.get(BASE)? as usize;
        if !(1..=23).contains(&len) || buf.len() != BASE + 1 + len {
            return None;
        }
        let host = std::str::from_utf8(&buf[BASE + 1..]).ok()?;
        if host.contains("://") {
            return None;
        }
        let url = parse_relay_url(&format!("http{}://{host}", if http { "" } else { "s" }))?;
        (url.starts_with("http://") == http).then_some(url)?
    } else if buf.len() == BASE {
        String::new()
    } else {
        return None;
    };
    Some(Invite {
        room: hex::encode(&buf[1..33]),
        key: hex::encode(&buf[33..65]),
        expires,
        addrs: vec![],
        hint: (!relay.is_empty()).then(|| relay.clone()),
        relay,
    })
}

/// Invites carry the room key, so they must never reach an error message.
pub fn redact(text: &str) -> String {
    let mut out = String::with_capacity(text.len());
    let mut rest = text;
    while let Some(at) = rest.find("SR1-") {
        let (before, tail) = rest.split_at(at);
        let body = &tail[4..];
        let len = body
            .find(|c: char| !(c.is_ascii_alphanumeric() || c == '_' || c == '-'))
            .unwrap_or(body.len());
        out.push_str(before);
        out.push_str(if len > 0 { "SR1-[redacted]" } else { "SR1-" });
        rest = &body[len..];
    }
    out.push_str(rest);
    out
}
