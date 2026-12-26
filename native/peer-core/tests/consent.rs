//! When a file transfer may use the relay. The sender is played by the test, which decides when a
//! direct connection becomes possible.

mod common;

use std::{
    cell::{Cell, RefCell},
    rc::Rc,
    time::Duration,
};

use common::Relay;
use iroh::{endpoint::presets, Endpoint, RelayMode, RelayUrl, SecretKey};
use serde_json::{json, Value};
use siderow_peer::{
    bulk::{Bulk, Shared},
    disk::sha_hex,
    limits::{Limiter, Scheduler},
    offer::SharedOffer,
};
use tokio::{
    task::LocalSet,
    time::{sleep, timeout, Instant},
};

const ALPN: &[u8] = b"siderow/files/1";

struct Receiver {
    bulk: Rc<Bulk>,
    shared: Rc<Shared>,
    events: Rc<RefCell<Vec<Value>>>,
    packets: Rc<RefCell<Vec<Value>>>,
    key: SecretKey,
    port: u16,
    manifest: Vec<u8>,
    id: String,
    started: Instant,
    dir: tempfile::TempDir,
}

impl Receiver {
    /// A receiver that has accepted an offer and is dialing a sender that is not there yet.
    fn new(local: bool, auto_relay: bool, relay: &str) -> Self {
        let (events, packets) =
            (Rc::<RefCell<Vec<Value>>>::default(), Rc::<RefCell<Vec<_>>>::default());
        let shared = Rc::new(Shared {
            local: Cell::new(local),
            relay: RefCell::new(relay.to_owned()),
            auto_relay: Cell::new(auto_relay),
            limiter: Limiter::default(),
            scheduler: Scheduler::new(2),
        });
        let bulk = Bulk::new(
            "peer".into(),
            shared.clone(),
            Rc::new({
                let events = events.clone();
                move |event: &'static str, value| {
                    if event == "transfer" {
                        events.borrow_mut().push(value);
                    }
                }
            }),
            Box::new({
                let packets = packets.clone();
                move |packet| packets.borrow_mut().push(packet)
            }),
        );
        let hash = sha_hex(b"x");
        let file = json!({"name": "movie.mkv", "size": 1, "hash": hash, "chunks": [hash]});
        let manifest = json!({"files": [file]}).to_string().into_bytes();
        let id = sha_hex(&manifest);
        let port = std::net::UdpSocket::bind("127.0.0.1:0").unwrap().local_addr().unwrap().port();
        let receiver = Self {
            bulk,
            shared,
            events,
            packets,
            key: SecretKey::generate(),
            port,
            manifest,
            id: id.clone(),
            started: Instant::now(),
            dir: tempfile::tempdir().unwrap(),
        };
        receiver.bulk.connected();
        receiver.message(json!({"kind": "offer", "name": "movie.mkv", "total": 1, "subs": 0}));
        receiver.command(json!({"action": "save", "directory": receiver.dir.path()}));
        receiver.listen(false);
        receiver
    }

    fn message(&self, mut packet: Value) {
        packet["id"] = json!(self.id);
        self.bulk.message(&packet, "");
    }

    fn command(&self, mut command: Value) {
        command["id"] = json!(self.id);
        self.bulk.command(&command);
    }

    fn listen(&self, relay: bool) {
        let addr = json!({"id": self.key.public().to_string(),
            "addrs": [format!("127.0.0.1:{}", self.port)], "hint": *self.shared.relay.borrow()});
        self.message(
            json!({"kind": "listen", "token": "a".repeat(24), "relay": relay, "addr": addr}),
        );
    }

    /// Lets the sender appear, and waits until the receiver reports that data can move.
    async fn sender_appears(&self, relay: Option<&str>) -> Value {
        let mode = relay.map_or(RelayMode::Disabled, |url| {
            RelayMode::custom([url.parse::<RelayUrl>().unwrap()])
        });
        let mut builder = Endpoint::builder(presets::Minimal)
            .secret_key(self.key.clone())
            .relay_mode(mode)
            .alpns(vec![ALPN.to_vec()]);
        builder = if relay.is_some() {
            builder.clear_ip_transports()
        } else {
            builder.bind_addr(("127.0.0.1", self.port)).unwrap()
        };
        let endpoint = builder.bind().await.unwrap();
        let manifest = self.manifest.clone();
        let serve = async {
            let conn = endpoint.accept().await.unwrap().accept().unwrap().await.unwrap();
            let (mut send, mut recv) = conn.accept_bi().await.unwrap();
            let mut head = [0u8; 4];
            recv.read_exact(&mut head).await.unwrap();
            send.write_all(&(manifest.len() as u32).to_be_bytes()).await.unwrap();
            send.write_all(&manifest).await.unwrap();
            conn.closed().await;
        };
        let moving = async {
            loop {
                let found = self.find(|e| e["state"] == "moving");
                if let Some(event) = found {
                    return event;
                }
                sleep(Duration::from_millis(5)).await;
            }
        };
        timeout(Duration::from_secs(10), async {
            tokio::select! { event = moving => event, _ = serve => panic!("the sender stopped") }
        })
        .await
        .expect("the transfer starts")
    }

    fn find(&self, test: impl Fn(&Value) -> bool) -> Option<Value> {
        self.events.borrow().iter().find(|e| test(e)).cloned()
    }

    fn prompted(&self) -> bool {
        self.find(|e| e["canRelay"] == true).is_some()
    }

    fn consents(&self) -> usize {
        self.packets.borrow().iter().filter(|p| p["kind"] == "consent").count()
    }

    async fn at(&self, ms: u64) {
        tokio::time::sleep_until(self.started + Duration::from_millis(ms)).await;
    }
}

fn run<F: std::future::Future<Output = ()>>(test: F) {
    let runtime =
        tokio::runtime::Builder::new_multi_thread().worker_threads(2).enable_all().build();
    LocalSet::new().block_on(&runtime.unwrap(), test);
}

#[test]
fn a_direct_connection_within_the_grace_time_never_prompts() {
    run(async {
        let r = Receiver::new(false, false, "");
        // Early enough for the dial's one second retry to find it.
        r.at(600).await;
        let moving = r.sender_appears(None).await;
        assert_eq!((&moving["route"], &moving["canRelay"]), (&json!("Direct"), &json!(false)));
        r.at(3600).await;
        assert!(!r.prompted());
    });
}

#[test]
fn the_prompt_opens_after_2750_ms_and_a_late_direct_connection_dismisses_it() {
    run(async {
        let r = Receiver::new(false, false, "");
        r.at(2500).await;
        assert!(!r.prompted());
        r.at(3100).await;
        assert!(r.prompted());
        let moving = r.sender_appears(None).await;
        assert_eq!((&moving["route"], &moving["canRelay"]), (&json!("Direct"), &json!(false)));
        assert_eq!(r.consents(), 0);
    });
}

#[test]
fn always_allow_skips_the_prompt_but_still_needs_the_other_side() {
    let relay = Relay::start();
    run(async {
        let r = Receiver::new(false, true, &relay.url);
        r.at(3100).await;
        assert!(!r.prompted());
        assert_eq!(r.consents(), 1);
        let dials =
            |r: &Receiver| r.packets.borrow().iter().filter(|p| p["kind"] == "dial").count();
        let before = dials(&r);
        r.listen(true);
        sleep(Duration::from_millis(300)).await;
        assert_eq!(dials(&r), before, "no relay before the other side agrees");
        r.message(json!({"kind": "consent"}));
        r.listen(true);
        let moving = r.sender_appears(Some(&relay.url)).await;
        assert_eq!(dials(&r), before + 1);
        assert_eq!(moving["canRelay"], false);
        let relayed = r.find(|e| e["route"] == "Relay");
        assert!(relayed.is_some() || moving["route"] == "Direct");
    });
}

#[test]
fn always_allow_applies_to_an_open_prompt_once() {
    run(async {
        let r = Receiver::new(false, false, "");
        r.at(3100).await;
        assert!(r.prompted());
        r.shared.auto_relay.set(true);
        r.command(json!({"action": "policy"}));
        r.command(json!({"action": "policy"}));
        assert_eq!(r.consents(), 1);
        assert_eq!(r.events.borrow().last().unwrap()["canRelay"], false);
    });
}

#[test]
fn allowing_one_transfer_changes_no_setting_and_keeps_trying_directly() {
    run(async {
        let r = Receiver::new(false, false, "");
        r.at(3100).await;
        r.command(json!({"action": "relay"}));
        assert_eq!(r.consents(), 1);
        assert_eq!(r.events.borrow().last().unwrap()["canRelay"], false);
        assert!(!r.shared.auto_relay.get());
        assert_eq!(r.sender_appears(None).await["route"], "Direct");
    });
}

#[test]
fn a_local_only_room_never_offers_the_relay() {
    run(async {
        let r = Receiver::new(true, true, "");
        r.at(3300).await;
        assert!(!r.prompted());
        assert_eq!(r.consents(), 0);
    });
}

#[test]
fn a_disconnect_stops_the_clock_before_it_can_agree_to_the_relay() {
    run(async {
        let r = Receiver::new(false, true, "");
        r.at(2300).await;
        r.bulk.disconnected();
        r.at(3300).await;
        assert!(!r.prompted());
        assert_eq!(r.consents(), 0);
    });
}

#[test]
fn a_group_prompt_counts_only_the_bytes_that_need_the_relay() {
    let ids = ["a", "b", "c"].map(str::to_owned).to_vec();
    let offer = SharedOffer::new(ids, false, Box::new(|_| {}));
    for (id, route) in [("a", "Direct"), ("b", "Relay"), ("c", "")] {
        let waiting = route.is_empty();
        let state = if waiting { "waiting" } else { "moving" };
        let status = json!({"route": route, "total": 100, "done": 20, "speed": 0, "state": state,
            "canRelay": waiting});
        offer.status.borrow_mut().insert(id.to_owned(), status);
    }
    let total = offer.aggregate().unwrap();
    assert_eq!(total["relayBytes"], 80);
    assert_eq!(total["route"], "Direct + Relay");
}
