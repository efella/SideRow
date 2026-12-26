//! Codes, invites, limits and the host's join protections, without a network.

use std::time::{Duration, Instant};

use serde_json::json;
use siderow_peer::{
    code::{self, RoomRecord, HOUR_MS},
    gate::{SecurityGate, FLOOD_COOLDOWN_MS},
    invite::{self, Invite},
    limits::{Limiter, Scheduler},
    sanitize,
};

const NOW: u64 = 1_780_000_000_000;

fn compact(room: &str, key: &str, expires_sec: u64, relay: &str, http: bool) -> Vec<u8> {
    let mut raw = vec![1u8 | if relay.is_empty() { 0 } else { 8 } | if http { 16 } else { 0 }];
    raw.extend(hex::decode(room).unwrap());
    raw.extend(hex::decode(key).unwrap());
    raw.extend((expires_sec as u32).to_be_bytes());
    if !relay.is_empty() {
        raw.push(relay.len() as u8);
        raw.extend(relay.as_bytes());
    }
    raw
}

fn sr1(raw: &[u8]) -> String {
    format!("SR1-{}", data_encoding::BASE64URL_NOPAD.encode(raw))
}

#[test]
fn room_codes_forgive_how_they_are_typed() {
    for _ in 0..200 {
        let made = code::generate();
        assert_eq!(made.len(), 14);
        let raw = code::normalize(&made.to_lowercase().replace('-', "  ")).unwrap();
        assert_eq!(code::format(&raw), made);
        assert!(raw.bytes().all(|b| code::ALPHABET.contains(&b)));
    }
    assert_eq!(code::normalize(" iloo-abcd-efgh ").unwrap(), "1100ABCDEFGH");
    for bad in
        ["", "1234-5678-901", "1234-5678-9012-3", "UUUU-UUUU-UUUU", "SR1-abc", "ŞŞŞŞ-1234-5678"]
    {
        assert_eq!(code::normalize(bad), None, "{bad}");
    }
}

#[test]
fn a_record_opens_only_with_its_code_and_hour_and_stays_small() {
    let bucket = code::hour_bucket(NOW);
    let keys = code::derive_keys("1100ABCDEFGH", bucket);
    let addrs = ["203.0.113.10:4433", "192.168.1.25:4433", "10.0.0.5:4433", "172.16.0.9:4433"];
    let record = RoomRecord::new(
        "ab".repeat(32),
        "https://relay.example.com/".into(),
        addrs.map(str::to_owned).to_vec(),
        "cd".repeat(32),
    );
    let wire = code::seal(&keys, &record).unwrap();
    assert!(wire.len() < 400, "{} bytes", wire.len());
    assert_eq!(code::open(&keys, &wire).unwrap(), record);
    assert!(code::open(&code::derive_keys("1100ABCDEFGJ", bucket), &wire).is_none());
    assert!(code::open(&code::derive_keys("1100ABCDEFGH", bucket + 1), &wire).is_none());
    for i in [0, 5, 20, wire.len() - 1] {
        let mut changed = wire.clone();
        changed[i] ^= 1;
        assert!(code::open(&keys, &changed).is_none(), "byte {i}");
    }
    assert!(code::open(&keys, &wire[..30]).is_none());
    assert_eq!(code::hour_bucket(HOUR_MS * 5 + 1), 5);
}

#[test]
fn both_invite_forms_describe_the_same_room() {
    let (room, key) = ("ab".repeat(32), "cd".repeat(32));
    let expires = (NOW / 1000 + 3600) * 1000;
    let secret = hex::decode(&key).unwrap();
    let full = invite::encode(&room, &secret, expires, &["10.0.0.1:5".into()], None, "");
    let expected = Invite {
        room: room.clone(),
        key: key.clone(),
        expires,
        addrs: vec!["10.0.0.1:5".into()],
        relay: String::new(),
        hint: None,
    };
    assert_eq!(invite::parse(&full, NOW), Some(expected.clone()));
    let short =
        |relay, http| invite::parse(&sr1(&compact(&room, &key, expires / 1000, relay, http)), NOW);
    let bare = Invite { addrs: vec![], ..expected };
    assert_eq!(short("", false), Some(bare.clone()));
    for (relay, http, url) in [
        ("r.example.com", false, "https://r.example.com/"),
        ("127.0.0.1:3340", true, "http://127.0.0.1:3340/"),
    ] {
        let relayed = Invite { relay: url.into(), hint: Some(url.into()), ..bare.clone() };
        assert_eq!(short(relay, http), Some(relayed));
    }
    assert_eq!(short("example.com", true), None, "plain HTTP leaves this computer");
}

#[test]
fn broken_invites_are_refused() {
    let (room, key, later) = ("ab".repeat(32), "cd".repeat(32), NOW / 1000 + 3600);
    let good = compact(&room, &key, later, "", false);
    assert!(invite::parse(&sr1(&good), NOW).is_some());
    assert!(invite::parse(&sr1(&good), (later + 1) * 1000).is_none(), "expired");
    let mut flags = good.clone();
    flags[0] = 0x21;
    let mut long = good.clone();
    long.push(0);
    for raw in [&flags, &long, &good[..68].to_vec()] {
        assert!(invite::parse(&sr1(raw), NOW).is_none());
    }
    let text = sr1(&good);
    for bad in [
        text.replace("SR1-", "WT1-"),
        text.replace("SR1-", "sr1-"),
        format!("{text}="),
        "SR1-".into(),
        "SR1-!!!!".into(),
        format!("SR1-{}", "A".repeat(3000)),
    ] {
        assert!(invite::parse(&bad, NOW).is_none(), "{bad}");
    }
    let mixed = format!("failed with {text} and {text}.");
    assert_eq!(invite::redact(&mixed), "failed with SR1-[redacted] and SR1-[redacted].");
}

#[test]
fn relay_addresses_must_be_encrypted_or_on_this_computer() {
    let parse = invite::parse_relay_url;
    assert_eq!(parse("  ").as_deref(), Some(""));
    assert_eq!(parse("https://relay.example.com").as_deref(), Some("https://relay.example.com/"));
    assert_eq!(parse("http://localhost:3340").as_deref(), Some("http://localhost:3340/"));
    for bad in [
        "http://relay.example.com",
        "https://me:pw@relay.example.com",
        "ftp://127.0.0.1",
        "https://relay.example.com/#x",
        "relay",
    ] {
        assert_eq!(parse(bad), None, "{bad}");
    }
}

#[test]
fn three_strikes_ban_a_peer_and_a_flood_pauses_new_joins() {
    let mut gate = SecurityGate::default();
    let t = 1_000_000;
    assert!(!gate.record_failure("bad", t, false).banned);
    assert!(!gate.record_failure("bad", t + 100, false).banned);
    assert!(gate.record_failure("bad", t + 200, false).banned);
    assert!(gate.is_banned("bad") && !gate.can_accept("bad", t + 500));
    for i in 0..4 {
        assert!(!gate.record_failure(&format!("other{i}"), t + 1000, false).circuit_breaker);
    }
    let last = gate.record_failure("other4", t + 1400, false);
    assert!(last.circuit_breaker);
    assert_eq!(last.cooldown_until, t + 1400 + FLOOD_COOLDOWN_MS);
    assert!(!gate.can_accept("innocent", t + 5000));
    assert!(gate.can_accept("innocent", last.cooldown_until));
    gate.room_locked = true;
    assert!(!gate.can_accept("innocent", last.cooldown_until));
    gate.room_locked = false;

    let mut gate = SecurityGate::default();
    for i in 0..20 {
        assert!(!gate.record_failure(&format!("guest{i}"), t, true).circuit_breaker);
    }
    for i in 0..20 {
        let slow = gate.record_failure(&format!("slow{i}"), t + i * 10_000, false);
        assert!(!slow.circuit_breaker, "failures spread over time are not a flood");
    }
    gate.record_failure("twice", t, false);
    gate.record_failure("twice", t, false);
    gate.reset_failures("twice");
    assert!(!gate.record_failure("twice", t, false).banned, "a valid proof clears the strikes");
}

#[test]
fn an_upload_cap_holds_and_can_be_lifted_midway() {
    let runtime = tokio::runtime::Builder::new_current_thread().enable_time().build().unwrap();
    runtime.block_on(async {
        let limiter = Limiter::default();
        limiter.set_mbps(10.0);
        let send = |n: usize| {
            let limiter = &limiter;
            async move {
                let start = Instant::now();
                for _ in 0..n {
                    limiter.consume(65_536, || false).await;
                }
                start.elapsed().as_secs_f64()
            }
        };
        // The bucket starts empty, so 7 pieces of 64 KiB at 1.25 MB/s need about 367 ms.
        let paced = send(7).await;
        assert!((0.17..1.5).contains(&paced), "{paced} s");
        let ((), lifted) = tokio::join!(
            async {
                tokio::time::sleep(Duration::from_millis(100)).await;
                limiter.set_mbps(0.0);
            },
            send(200)
        );
        assert!(lifted < 1.0, "{lifted} s");
    });
}

#[test]
fn upload_slots_go_round_in_order() {
    let slots = Scheduler::new(2);
    let ready = |mut r: tokio::sync::oneshot::Receiver<bool>| r.try_recv().ok();
    assert_eq!(ready(slots.enter("a")), Some(true));
    assert_eq!(ready(slots.enter("b")), Some(true));
    let (mut c, mut d) = (slots.enter("c"), slots.enter("d"));
    assert!(c.try_recv().is_err());
    slots.leave("c");
    assert_eq!(c.try_recv(), Ok(false), "leaving the queue is not getting a slot");
    slots.leave("a");
    assert_eq!(d.try_recv(), Ok(true));
}

#[test]
fn shared_lists_links_and_names_are_cleaned() {
    assert_eq!(sanitize::name(Some("  A\u{202e}lex\n ")), "Alex");
    assert_eq!(sanitize::name(Some(&"ş".repeat(50))).chars().count(), 32);
    for bad in [
        "file:///c:/a.mkv",
        "javascript:alert(1)",
        "https://me:pw@example.com/",
        "-x",
        "",
        "https://exa\nmple.com/",
    ] {
        assert_eq!(sanitize::media_url(Some(bad)), None, "{bad}");
    }
    let link =
        sanitize::room_url(&json!({"url": "https://example.com/a", "durationMs": -5})).unwrap();
    assert_eq!((&link["title"], &link["durationMs"]), (&json!("example.com"), &json!(0)));
    let item =
        |id: usize| json!({"id": format!("i{id}"), "title": "A", "fileHash": "ab".repeat(32)});
    let list = sanitize::playlist(&json!({"items": [item(1)], "activeIndex": 4, "revision": 2}));
    let list = list.unwrap();
    assert_eq!(list["activeIndex"], -1);
    assert_eq!(list["items"][0]["fileHash"], "AB".repeat(32).as_str());
    let many: Vec<_> = (0..129).map(item).collect();
    assert_eq!(sanitize::playlist(&json!({"items": many})), None);
    let bad = json!({"id": "x", "title": "A", "url": "file:///etc/passwd"});
    assert_eq!(sanitize::playlist(&json!({"items": [item(1), bad]})), None);
}
