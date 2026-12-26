//! Direct and relayed connections, against a relay that runs in this process.
#![cfg(feature = "test-hooks")]

mod common;

use std::{thread::sleep, time::Duration};

use common::{bytes, first_file, same, write, Peer, Relay};
use serde_json::{json, Value};

fn relayed(relay: &Relay, host_test: Value, guest_test: Value) -> (Peer, Peer) {
    let options = json!({"local": false, "relay": relay.url, "test": host_test});
    let host = Peer::host(options);
    let code = host.text("invite");
    let guest = Peer::start("Guest", json!({"local": false, "code": code, "test": guest_test}));
    host.wait("joined");
    guest.wait("joined");
    (host, guest)
}

/// Codes would otherwise be published on the public DHT.
fn hooks(mut hooks: Value) -> Value {
    hooks["bootstrap"] = json!(["127.0.0.1:1"]);
    hooks
}

fn state_of(path: &Value) -> &str {
    path["state"].as_str().unwrap()
}

#[test]
fn the_pill_settles_on_direct_with_the_relay_still_open() {
    let relay = Relay::start();
    let (host, guest) = relayed(&relay, hooks(json!({})), hooks(json!({"hideAddresses": true})));
    for peer in [&host, &guest] {
        peer.wait_for("path", |p| state_of(p) == "Direct");
    }
    let changes = [&host, &guest].map(|p| p.count("path", |_| true));
    // The relay connection stays open as a backup, and must not pull the pill back.
    sleep(Duration::from_secs(4));
    assert_eq!([&host, &guest].map(|p| p.count("path", |_| true)), changes, "the pill flickered");
}

#[test]
fn a_relay_only_room_says_relay_and_files_still_find_their_own_direct_path() {
    let relay = Relay::start();
    let only = hooks(json!({"relayOnly": true}));
    let (host, guest) = relayed(&relay, only.clone(), only);
    for peer in [&host, &guest] {
        peer.wait_for("path", |p| state_of(p) == "Relay");
        assert_eq!(peer.count("path", |p| state_of(p) == "Direct"), 0);
    }
    let dir = tempfile::tempdir().unwrap();
    let data = bytes(300_000);
    let video = write(dir.path().join("src/movie.mkv"), &data);
    host.transfer("offer", json!({"paths": [video]}));
    let offer = guest.state("incoming");
    guest.transfer("save", json!({"id": offer["id"], "directory": dir.path()}));
    // Files travel on their own endpoint, which ignores the room's test hook and finds a direct
    // path on this computer, so the relay is never needed or asked for.
    assert!(same(&first_file(&guest.state("received")), &data));
    assert_eq!(guest.count("transfer", |t| t["route"] == "Relay"), 0);
}

#[test]
fn a_connection_that_starts_on_the_relay_reports_the_moment_it_turns_direct() {
    use iroh::{endpoint::presets, Endpoint, EndpointAddr, RelayMode, RelayUrl};
    use siderow_peer::paths::{watch, Route};
    let relay = Relay::start();
    let url: RelayUrl = relay.url.parse().unwrap();
    let seen = tokio::runtime::Runtime::new().unwrap().block_on(async {
        let bind = || {
            Endpoint::builder(presets::Minimal)
                .relay_mode(RelayMode::custom([url.clone()]))
                .alpns(vec![b"test".to_vec()])
                .bind()
        };
        let (a, b) = (bind().await.unwrap(), bind().await.unwrap());
        a.online().await;
        // Only the relay is known, so the first packets have to go through it.
        let address = EndpointAddr::new(a.id()).with_relay_url(url.clone());
        let (near, far) = tokio::join!(b.connect(address, b"test"), async {
            a.accept().await.unwrap().accept().unwrap().await
        });
        let (near, _far) = (near.unwrap(), far.unwrap());
        let seen = std::sync::Mutex::new(Vec::new());
        let changes = watch(near.clone(), |route| seen.lock().unwrap().push(route));
        let _ = tokio::time::timeout(Duration::from_secs(4), changes).await;
        let relayed = near.paths().iter().filter(|p| p.is_relay()).count();
        assert_eq!(relayed, 1, "the relay path is still open");
        seen.into_inner().unwrap()
    });
    assert_eq!(seen, [Route::Relay, Route::Direct]);
}
