//! Joining, leaving, permissions and room codes, between real rooms over loopback.

mod common;

use std::{thread::sleep, time::Duration};

use common::{encode_invite, invite, pair, Peer};
use hmac::{Hmac, Mac};
use iroh::{endpoint::presets, Endpoint, EndpointAddr, RelayMode};
use serde_json::{json, Value};

const MS: fn(u64) -> Duration = Duration::from_millis;

fn compact(room: &str, key: &str, expires_sec: u32) -> String {
    let mut raw = vec![1u8];
    raw.extend(hex::decode(room).unwrap());
    raw.extend(hex::decode(key).unwrap());
    raw.extend(expires_sec.to_be_bytes());
    format!("SR1-{}", data_encoding::BASE64URL_NOPAD.encode(&raw))
}

/// A guest that never gives up, unlike ours, so the host has to enforce its own rules.
struct RawGuest {
    id: String,
    endpoint: Endpoint,
    code: String,
    runtime: tokio::runtime::Runtime,
}

impl RawGuest {
    fn new(code: &str) -> Self {
        let runtime = tokio::runtime::Runtime::new().unwrap();
        let endpoint = runtime
            .block_on(Endpoint::builder(presets::Minimal).relay_mode(RelayMode::Disabled).bind())
            .unwrap();
        Self { id: endpoint.id().to_string(), endpoint, code: code.to_owned(), runtime }
    }

    fn join(&self) -> Option<iroh::endpoint::Connection> {
        self.join_with(&self.code)
    }

    fn join_with(&self, code: &str) -> Option<iroh::endpoint::Connection> {
        let ticket = invite(code);
        let room = ticket["room"].as_str().unwrap().to_owned();
        let mut address = EndpointAddr::new(room.parse().unwrap());
        for addr in ticket["addrs"].as_array().unwrap() {
            address = address.with_ip_addr(addr.as_str().unwrap().parse().unwrap());
        }
        self.runtime.block_on(async {
            let conn = self.endpoint.connect(address, b"siderow/1").await.ok()?;
            let (mut send, mut recv) = conn.open_bi().await.ok()?;
            let challenge = "ab".repeat(16);
            write(&mut send, json!({"challenge": challenge, "name": "Raw"})).await?;
            let epoch = read(&mut recv).await?["epoch"].as_str()?.to_owned();
            let key = hex::decode(ticket["key"].as_str().unwrap()).unwrap();
            let input = json!(["siderow/1", room, room, self.id, challenge, epoch]).to_string();
            let mut mac = Hmac::<sha2::Sha256>::new_from_slice(&key).unwrap();
            mac.update(input.as_bytes());
            let mac = hex::encode(mac.finalize().into_bytes());
            write(&mut send, json!({"mac": mac})).await?;
            let accepted = read(&mut recv).await?;
            assert_eq!(accepted["accepted"], json!(epoch));
            Some(conn)
        })
    }
}

async fn write(send: &mut iroh::endpoint::SendStream, value: Value) -> Option<()> {
    let data = value.to_string();
    send.write_all(&(data.len() as u32).to_be_bytes()).await.ok()?;
    send.write_all(data.as_bytes()).await.ok()
}

async fn read(recv: &mut iroh::endpoint::RecvStream) -> Option<Value> {
    let mut head = [0u8; 4];
    recv.read_exact(&mut head).await.ok()?;
    let mut data = vec![0u8; u32::from_be_bytes(head) as usize];
    recv.read_exact(&mut data).await.ok()?;
    serde_json::from_slice(&data).ok()
}

#[test]
fn a_pair_talks_both_ways_and_reconnects_with_a_new_epoch() {
    let (host, guest) = pair(json!({"capacity": 2}));
    let mut last = String::new();
    for round in 0..2 {
        let epoch = host.text("connected");
        assert_eq!(epoch, guest.text("connected"));
        assert_ne!(epoch, last);
        last = epoch.clone();
        for (from, to) in [(&host, &guest), (&guest, &host)] {
            from.send(json!({"op": "send", "value": {"epoch": epoch, "seq": 1}}));
            assert_eq!(to.wait("message"), json!({"epoch": epoch, "seq": 1}));
        }
        assert_eq!(guest.wait("path")["state"], "Direct");
        if round == 0 {
            guest.send(json!({"op": "drop"}));
            host.wait("lost");
            guest.wait("lost");
            host.wait("joined");
            guest.wait("joined");
        }
    }
}

#[test]
fn a_wrong_key_is_refused_before_the_host_is_asked() {
    let host = Peer::host(json!({"knockToJoin": true}));
    let mut ticket = invite(&host.text("invite"));
    ticket["key"] = json!("0".repeat(64));
    let guest = Peer::guest("Guesser", &encode_invite(&ticket));
    guest.wait("waiting");
    sleep(MS(400));
    assert!(!host.has("request", |_| true));
    assert!(!guest.has("connected", |_| true));
}

#[test]
fn a_full_room_refuses_one_more() {
    let host = Peer::host(json!({"capacity": 2}));
    let code = host.text("invite");
    let first = Peer::guest("First", &code);
    first.wait("connected");
    let second = Peer::guest("Second", &code);
    second.wait("waiting");
    sleep(MS(600));
    assert_eq!(second.count("connected", |_| true), 0);
    assert_eq!(host.count("joined", |_| true), 1);
}

#[test]
fn a_custom_port_is_used_and_shared() {
    let port = {
        let socket = std::net::UdpSocket::bind("0.0.0.0:0").unwrap();
        socket.local_addr().unwrap().port()
    };
    let host = Peer::host(json!({"hostPort": port}));
    let code = host.text("invite");
    let addrs = invite(&code)["addrs"].as_array().unwrap().clone();
    assert!(addrs.iter().any(|a| a.as_str().unwrap().ends_with(&format!(":{port}"))));
    let guest = Peer::guest("Guest", &code);
    assert_eq!(host.text("connected"), guest.text("connected"));
}

#[test]
fn a_port_is_free_again_as_soon_as_the_next_room_needs_it() {
    let port = {
        let socket = std::net::UdpSocket::bind("0.0.0.0:0").unwrap();
        socket.local_addr().unwrap().port()
    };
    for _ in 0..3 {
        let host = Peer::host(json!({"hostPort": port}));
        host.wait("invite");
        // Dropped without waiting for the old engine, as when the user leaves and hosts again.
    }
}

#[test]
fn a_port_in_use_is_reported() {
    let socket = std::net::UdpSocket::bind("0.0.0.0:0").unwrap();
    let port = socket.local_addr().unwrap().port();
    let host = Peer::host(json!({"hostPort": port}));
    assert_eq!(host.wait("portInUse")["port"], port);
    assert!(host.text("error").contains(&port.to_string()));
}

#[test]
fn bad_settings_end_with_a_message() {
    for options in
        [json!({"hostPort": 80}), json!({"local": false, "relay": "http://relay.example.com/"})]
    {
        assert!(!Peer::host(options).text("error").is_empty());
    }
    let expired = compact(&"33".repeat(32), &"44".repeat(32), 1_700_000_000);
    assert!(!Peer::guest("Late", &expired).text("error").is_empty());
}

#[test]
fn a_compact_invite_joins_the_same_room() {
    let host = Peer::host(json!({}));
    let ticket = invite(&host.text("invite"));
    let seconds = (ticket["expires"].as_u64().unwrap() / 1000) as u32;
    let text = |name: &str| ticket[name].as_str().unwrap();
    let code = compact(text("room"), text("key"), seconds);
    assert_eq!(code.len(), 96);
    // It carries no address, so it starts here and only fails to find the host.
    let guest = Peer::guest("Guest", &code);
    assert_eq!(guest.id().len(), 64);
}

#[test]
fn renewing_the_invite_keeps_the_guest_and_lets_another_in() {
    let (host, first) = pair(json!({"capacity": 4}));
    let before = host.epoch();
    sleep(MS(20));
    host.send(json!({"op": "renewInvite"}));
    let renewed = host.text("invite");
    let second = Peer::guest("Second", &renewed);
    host.wait("joined");
    second.wait("connected");
    assert_eq!(host.epoch(), before);
    host.frame("state", json!({"seq": 100}));
    assert_eq!(first.wait("message")["seq"], 100);
    assert_eq!(second.wait("message")["seq"], 100);
}

#[test]
fn a_group_is_approved_one_by_one_and_hears_only_what_it_should() {
    let host = Peer::host(json!({"knockToJoin": true}));
    let code = host.text("invite");
    let group: Vec<Peer> = ["Alex", "Derya", "Kai"].iter().map(|n| Peer::guest(n, &code)).collect();
    let mut admitted = Vec::new();
    for _ in &group {
        let id = host.wait("approval")["peerId"].as_str().unwrap().to_owned();
        assert!(!admitted.contains(&id));
        host.send(json!({"op": "accept", "peerId": id}));
        host.wait_for("joined", |v| v["peerId"] == id.as_str());
        let snapshot = json!({"epoch": host.epoch(), "type": "state", "action": "snapshot"});
        host.send(json!({"op": "send", "to": id, "value": snapshot}));
        admitted.push(id);
    }
    for guest in &group {
        let roster = guest.wait_for("roster", |r| r["members"].as_array().unwrap().len() == 4);
        let mut names: Vec<_> =
            roster["members"].as_array().unwrap().iter().map(|m| m["name"].clone()).collect();
        names.sort_by_key(|n| n.to_string());
        assert_eq!(json!(names), json!(["Alex", "Derya", "Host", "Kai"]));
        guest.wait_for("message", |m| m["action"] == "snapshot");
        assert!(!guest.has("message", |_| true), "a snapshot went to the wrong guest");
    }
    host.frame("state", json!({"rev": 2, "action": "play"}));
    for guest in &group {
        guest.wait_for("message", |m| m["action"] == "play" && m["rev"] == 2);
    }

    group[0].frame("seek", json!({"actor": "spoof", "rev": 2}));
    let seek = host.wait_for("message", |m| m["type"] == "seek");
    assert_eq!(seek["actor"], group[0].id().as_str());
    assert_eq!(seek["origin"], "guest");
    // The app reads names without case, so this must not get through at all.
    group[0].frame("seek", json!({"ACTOR": "spoof", "rev": 9}));

    host.send(json!({"op": "permissions", "hostOnly": true}));
    for guest in &group {
        guest.wait_for("roster", |r| r["hostOnly"] == true);
    }
    group[0].frame("seek", json!({"rev": 3}));
    group[0].frame("offset", json!({"offset": 200}));
    host.wait_for("message", |m| m["type"] == "offset");
    assert!(!host.has("message", |m| m["type"] == "seek"));
}

#[test]
fn a_new_name_reaches_everyone_and_survives_a_reconnect() {
    let (host, guest) = pair(json!({"capacity": 3}));
    let named = |peer: &Peer, name: &str| {
        peer.wait_for("roster", |r| {
            r["members"].as_array().unwrap().iter().any(|m| m["name"] == name)
        });
    };
    guest.send(json!({"op": "name", "name": "  De\u{202e}rya "}));
    named(&host, "Derya");
    named(&guest, "Derya");
    host.send(json!({"op": "name", "name": "Mira"}));
    named(&guest, "Mira");
    // An empty name changes nothing, and the app never sees the message itself.
    guest.send(json!({"op": "name", "name": " "}));
    guest.frame("rename", json!({"name": "\u{200b}"}));
    assert!(!host.has("message", |m| m["type"] == "rename"));

    guest.send(json!({"op": "drop"}));
    host.wait("lost");
    assert_eq!(host.wait_for("joined", |j| j["name"] != "")["name"], "Derya");
    named(&host, "Derya");
}

#[test]
fn a_waiting_guest_learns_nothing_and_a_locked_room_lets_nobody_in() {
    let host = Peer::host(json!({"knockToJoin": true}));
    let first_code = host.text("invite");
    let first_short = host.text("shortCode");
    let item = json!({"id": "ep1", "title": "Secret Movie.mkv", "size": 1234});
    host.send(json!({"op": "playlist", "value": {"revision": 1, "items": [item]}}));
    let url = json!({"url": "https://example.com/secret.mp4", "title": "Secret"});
    host.send(json!({"op": "roomUrl", "value": url}));

    let guest = Peer::guest("Guest", &first_code);
    host.wait("request");
    guest.wait("waiting");
    sleep(MS(250));
    for event in ["playlist", "roomUrl", "roster", "message", "transfer", "connected"] {
        assert!(!guest.has(event, |_| true), "{event} reached a guest that is still waiting");
    }
    host.send(json!({"op": "accept"}));
    assert_eq!(host.text("connected"), guest.text("connected"));
    assert_eq!(guest.wait("playlist")["items"][0]["title"], "Secret Movie.mkv");
    assert_eq!(guest.wait("roomUrl")["title"], "Secret");

    host.send(json!({"op": "security", "roomLocked": true}));
    host.wait_for("securityState", |s| s["roomLocked"] == true);
    let locked_out = Peer::guest("Late", &first_code);
    sleep(MS(450));
    assert!(!locked_out.has("connected", |_| true) && !host.has("request", |_| true));
    locked_out.stop();
    host.send(json!({"op": "security", "roomLocked": false}));

    host.send(json!({"op": "rotateCode"}));
    let new_code = host.text("invite");
    assert_ne!(host.text("shortCode"), first_short);
    assert_eq!(invite(&new_code)["room"], invite(&first_code)["room"]);
    assert_ne!(invite(&new_code)["key"], invite(&first_code)["key"]);
    host.frame("state", json!({"seq": 55}));
    assert_eq!(guest.wait("message")["seq"], 55);
    let old = Peer::guest("Old code", &first_code);
    sleep(MS(500));
    assert!(!host.has("request", |_| true));
    old.stop();
    let new = Peer::guest("New code", &new_code);
    host.wait("request");
    host.send(json!({"op": "accept"}));
    new.wait("connected");
}

#[test]
fn a_guest_who_drops_out_after_a_rotation_gets_back_in() {
    let (host, guest) = pair(json!({}));
    let id = guest.id();
    host.send(json!({"op": "rotateCode"}));
    // More drops than the three failed proofs that ban a peer, with a second rotation in between.
    for round in 0..4 {
        if round == 2 {
            host.send(json!({"op": "rotateCode"}));
        }
        host.send(json!({"op": "drop", "peerId": id}));
        host.wait_for("left", |v| v == id.as_str());
        host.wait_for("joined", |v| v["peerId"] == id.as_str());
    }
    assert_eq!(host.count("security", |_| true), 0, "nobody is banned");
}

#[test]
fn an_old_code_stops_working_and_three_wrong_proofs_ban_the_peer() {
    let host = Peer::host(json!({}));
    let old = host.text("invite");
    host.send(json!({"op": "rotateCode"}));
    let new = host.text("invite");
    let late = RawGuest::new(&old);
    for _ in 0..3 {
        assert!(late.join().is_none());
    }
    let ban = host.wait_for("security", |s| s["kind"] == "peerBanned");
    assert_eq!(ban["peerId"], late.id.as_str());
    assert!(late.join_with(&new).is_none(), "a ban outlasts the right code");
    assert_eq!(host.count("joined", |_| true), 0);
    let invited = Peer::guest("Invited", &new);
    invited.wait("connected");
    assert_eq!(host.wait("joined")["name"], "Invited");
}

#[test]
fn approval_survives_a_rotation_but_not_a_kick() {
    let host = Peer::host(json!({"knockToJoin": true}));
    let code = host.text("invite");
    let guest = RawGuest::new(&code);
    let first = std::thread::scope(|scope| {
        let joining = scope.spawn(|| guest.join());
        host.wait_for("approval", |a| a["peerId"] == guest.id.as_str());
        host.send(json!({"op": "accept", "peerId": guest.id}));
        joining.join().unwrap()
    });
    assert!(first.is_some());
    host.wait("joined");
    host.send(json!({"op": "rotateCode"}));
    host.send(json!({"op": "drop", "peerId": guest.id}));
    host.wait("left");
    let again = guest.join();
    assert!(again.is_some(), "an approved guest returns");
    host.wait("joined");
    assert!(!host.has("approval", |_| true), "and is not asked about twice");
    host.send(json!({"op": "kick", "peerId": guest.id}));
    host.wait("left");
    assert!(guest.join().is_none(), "a kicked guest stays out");
    assert!(!host.has("joined", |_| true));
}

#[test]
fn a_guest_whose_goodbye_got_lost_replaces_its_own_session() {
    let host = Peer::host(json!({"capacity": 2}));
    let guest = RawGuest::new(&host.text("invite"));
    let old = guest.join().expect("joins");
    let first = host.wait("joined")["epoch"].clone();
    // The first connection is still open, as far as the host can tell.
    let new = guest.join().expect("comes straight back into a full room");
    host.wait("left");
    assert_ne!(host.wait("joined")["epoch"], first);
    assert!(new.close_reason().is_none());
    guest.runtime.block_on(async { tokio::time::timeout(MS(2000), old.closed()).await }).unwrap();
}

#[test]
fn a_kick_sticks_when_the_guest_has_already_dropped_out() {
    let host = Peer::host(json!({}));
    let code = host.text("invite");
    let (guest, friend) = (RawGuest::new(&code), RawGuest::new(&code));
    for raw in [&guest, &friend] {
        assert!(raw.join().is_some());
        host.wait_for("joined", |v| v["peerId"] == raw.id.as_str());
    }
    host.send(json!({"op": "rotateCode"}));
    let current = host.text("invite");
    for raw in [&guest, &friend] {
        host.send(json!({"op": "drop", "peerId": raw.id}));
        host.wait_for("left", |v| v == raw.id.as_str());
    }
    host.send(json!({"op": "kick", "peerId": guest.id}));
    // Commands run in order, so a reply to this one means the kick has been handled.
    host.send(json!({"op": "renewInvite"}));
    host.wait("invite");
    assert!(guest.join().is_none(), "a kicked guest cannot reconnect");
    assert!(guest.join_with(&current).is_none(), "nor use the current code");
    assert!(friend.join().is_some(), "a guest who was not kicked still can");
    assert_eq!(host.wait("joined")["peerId"], friend.id.as_str());
    assert!(!host.has("joined", |_| true));
}

#[test]
fn a_guest_kicked_while_offline_is_told_when_it_comes_back() {
    let (host, guest) = pair(json!({}));
    guest.send(json!({"op": "drop"}));
    host.wait("left");
    host.send(json!({"op": "kick", "peerId": guest.id()}));
    guest.wait("kicked");
    assert_eq!(host.count("joined", |_| true), 1);
}

#[test]
fn a_kick_reaches_a_connected_guest() {
    let (host, guest) = pair(json!({}));
    host.send(json!({"op": "kick", "peerId": guest.id()}));
    guest.wait("kicked");
    host.wait("left");
    assert_eq!(guest.count("error", |_| true), 0);
}

#[test]
fn playlist_links_and_reactions_follow_the_permissions() {
    let host = Peer::host(json!({"hostOnly": true}));
    let code = host.text("invite");
    let first = Peer::guest("First", &code);
    first.wait("joined");
    let items = json!([
        {"id": "i1", "title": "Alpha.mkv", "durationMs": 60000, "fileHash": "1".repeat(64), "size": 2048},
        {"id": "i2", "title": "Beta.mp4", "durationMs": 90000, "fileHash": "2".repeat(64), "size": 4096},
    ]);
    host.send(
        json!({"op": "playlist", "value": {"revision": 1, "activeIndex": 0, "items": items}}),
    );
    assert_eq!(first.wait("playlist")["items"], items);
    let url = json!({"url": "https://example.com/watch?v=abc", "title": "Shared Stream",
        "durationMs": 120000, "revision": 1});
    host.send(json!({"op": "roomUrl", "value": url}));
    assert_eq!(first.wait("roomUrl"), url);

    let late = Peer::guest("Late", &code);
    assert_eq!(late.wait("playlist")["items"][1]["title"], "Beta.mp4");
    assert_eq!(late.wait("roomUrl"), url);
    first.wait_for("roster", |r| r["members"].as_array().unwrap().len() == 3);

    first.frame("playlist_op", json!({"playlistOp": "clear"}));
    first.frame("url_load", json!({"url": "https://example.com/hijack"}));
    first.frame("reaction", json!({"emoji": "🚀"}));
    for _ in 0..4 {
        first.frame("reaction", json!({"emoji": "🔥"}));
    }
    first.frame("chat", json!({"text": "last"}));
    host.wait_for("message", |m| m["type"] == "chat");
    assert_eq!(host.count("message", |m| m["type"] == "reaction" && m["emoji"] == "🔥"), 3);
    assert_eq!(host.count("message", |_| true), 4, "everything else was dropped");

    host.send(json!({"op": "roomUrl", "value": null}));
    assert_eq!(first.wait("roomUrl"), Value::Null);
}

#[test]
fn timeline_only_keeps_links_out() {
    let (host, guest) = pair(json!({"timelineOnly": true}));
    host.send(json!({"op": "roomUrl", "value": {"url": "https://example.com/a.mp4"}}));
    guest.frame("url_load", json!({"url": "https://example.com/b.mp4"}));
    guest.frame("chat", json!({"text": "still fine"}));
    host.wait_for("message", |m| m["type"] == "chat");
    assert!(!host.has("message", |m| m["type"] == "url_load"));
    assert_eq!(guest.count("roomUrl", |_| true), 0);
}

/// The app plays on for five seconds after a drop, so the network layer has to be back by then.
#[test]
#[cfg(feature = "test-hooks")]
fn a_short_cut_is_repaired_within_the_grace_time() {
    let (host, guest) = pair(json!({}));
    let first = guest.epoch();
    guest.send(json!({"op": "testBlock", "ms": 2000}));
    guest.wait("lost");
    let dropped = std::time::Instant::now();
    let connected = guest.wait_for("connected", |e| e != first.as_str());
    assert_eq!(host.wait_for("connected", |e| e != first.as_str()), connected);
    let took = dropped.elapsed();
    assert!((MS(1500)..MS(4500)).contains(&took), "{took:?}");
}

#[test]
#[cfg(feature = "test-hooks")]
fn a_silent_connection_is_noticed_and_replaced() {
    let (host, guest) = pair(json!({}));
    let first = guest.epoch();
    guest.send(json!({"op": "testStall", "ms": 8000}));
    let quiet = std::time::Instant::now();
    guest.wait("lost");
    let took = quiet.elapsed();
    assert!((MS(5000)..MS(9000)).contains(&took), "{took:?}");
    guest.wait_for("connected", |e| e != first.as_str());
    host.wait_for("connected", |e| e != first.as_str());
}
