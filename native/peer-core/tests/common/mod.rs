//! Runs real rooms inside the test process, over loopback.
#![allow(dead_code)]

use std::{
    path::{Path, PathBuf},
    sync::{Arc, Condvar, Mutex},
    thread,
    time::{Duration, Instant},
};

use serde_json::{json, Value};
use siderow_peer::engine::Engine;

pub const WAIT: Duration = Duration::from_secs(20);

#[derive(Default)]
struct Log {
    events: Vec<(String, Value)>,
    /// Everything that happened, including what `wait` has already taken.
    history: Vec<(String, Value)>,
    epoch: Option<String>,
}

pub struct Peer {
    name: String,
    engine: Arc<Mutex<Option<Engine>>>,
    log: Arc<(Mutex<Log>, Condvar)>,
}

impl Peer {
    /// Starts a room without internet access unless `options` says otherwise.
    pub fn start(name: &str, options: Value) -> Self {
        let log = Arc::new((Mutex::new(Log::default()), Condvar::new()));
        let sink = {
            let log = log.clone();
            Arc::new(move |line: &str| {
                let mut event: Value = serde_json::from_str(line).unwrap();
                let name = event["event"].as_str().unwrap().to_owned();
                let value = event["value"].take();
                let mut state = log.0.lock().unwrap();
                match name.as_str() {
                    "connected" => state.epoch = value.as_str().map(str::to_owned),
                    "lost" => state.epoch = None,
                    // The app pings constantly, so a room with silent peers is not realistic.
                    "message" if value["type"] == "ping" => return,
                    _ => {}
                }
                state.events.push((name.clone(), value.clone()));
                state.history.push((name, value));
                log.1.notify_all();
            })
        };
        let engine = Arc::new(Mutex::new(Some(Engine::start(sink).unwrap())));
        let mut command = json!({"op": "start", "local": true, "name": name, "streams": 2});
        for (key, value) in options.as_object().unwrap() {
            command[key] = value.clone();
        }
        let peer = Self { name: name.to_owned(), engine: engine.clone(), log: log.clone() };
        peer.send(command);
        let (engine, log) = (Arc::downgrade(&engine), Arc::downgrade(&log));
        thread::spawn(move || loop {
            thread::sleep(Duration::from_millis(500));
            let (Some(engine), Some(log)) = (engine.upgrade(), log.upgrade()) else {
                return;
            };
            let epoch = log.0.lock().unwrap().epoch.clone();
            let engine = engine.lock().unwrap();
            if let (Some(epoch), Some(engine)) = (epoch, engine.as_ref()) {
                let ping = json!({"op": "send", "value": {"epoch": epoch, "type": "ping"}});
                engine.send(ping.to_string());
            }
        });
        peer
    }

    pub fn host(options: Value) -> Self {
        let mut all = json!({"host": true, "knockToJoin": false});
        for (key, value) in options.as_object().unwrap() {
            all[key] = value.clone();
        }
        Self::start("Host", all)
    }

    pub fn guest(name: &str, code: &str) -> Self {
        Self::start(name, json!({"code": code}))
    }

    pub fn send(&self, command: Value) {
        if let Some(engine) = self.engine.lock().unwrap().as_ref() {
            engine.send(command.to_string());
        }
    }

    pub fn transfer(&self, action: &str, mut command: Value) {
        command["op"] = json!("transfer");
        command["action"] = json!(action);
        self.send(command);
    }

    /// Sends a sync message the way the app does.
    pub fn frame(&self, kind: &str, mut value: Value) {
        value["epoch"] = json!(self.epoch());
        value["type"] = json!(kind);
        self.send(json!({"op": "send", "value": value}));
    }

    pub fn epoch(&self) -> String {
        self.log.0.lock().unwrap().epoch.clone().expect("connected")
    }

    pub fn wait_within(
        &self,
        limit: Duration,
        event: &str,
        test: impl Fn(&Value) -> bool,
    ) -> Value {
        let until = Instant::now() + limit;
        let mut log = self.log.0.lock().unwrap();
        loop {
            let found = log.events.iter().position(|(n, v)| n == event && test(v));
            if let Some(at) = found {
                return log.events.remove(at).1;
            }
            let left = until.saturating_duration_since(Instant::now());
            if left.is_zero() {
                let seen: Vec<String> =
                    log.history.iter().rev().take(12).map(|(n, v)| format!("{n} {v}")).collect();
                panic!("{} waited for {event}. Latest first:\n{}", self.name, seen.join("\n"));
            }
            log = self.log.1.wait_timeout(log, left).unwrap().0;
        }
    }

    pub fn wait_for(&self, event: &str, test: impl Fn(&Value) -> bool) -> Value {
        self.wait_within(WAIT, event, test)
    }

    pub fn wait(&self, event: &str) -> Value {
        self.wait_for(event, |_| true)
    }

    pub fn text(&self, event: &str) -> String {
        self.wait(event).as_str().unwrap().to_owned()
    }

    pub fn state(&self, state: &str) -> Value {
        self.wait_for("transfer", |t| t["state"] == state)
    }

    /// Whether an event is in the log and has not been taken by `wait`.
    pub fn has(&self, event: &str, test: impl Fn(&Value) -> bool) -> bool {
        self.log.0.lock().unwrap().events.iter().any(|(n, v)| n == event && test(v))
    }

    pub fn count(&self, event: &str, test: impl Fn(&Value) -> bool) -> usize {
        let log = self.log.0.lock().unwrap();
        log.history.iter().filter(|(n, v)| n == event && test(v)).count()
    }

    pub fn id(&self) -> String {
        let find = |log: &Log| {
            let own = log.history.iter().find(|(n, _)| n == "self");
            own.map(|(_, v)| v.as_str().unwrap().to_owned())
        };
        let mut log = self.log.0.lock().unwrap();
        loop {
            if let Some(id) = find(&log) {
                return id;
            }
            log = self.log.1.wait_timeout(log, WAIT).unwrap().0;
        }
    }

    pub fn stop(&self) {
        if let Some(engine) = self.engine.lock().unwrap().take() {
            engine.stop(Duration::from_secs(5));
        }
    }
}

impl Drop for Peer {
    fn drop(&mut self) {
        if let Some(engine) = self.engine.lock().unwrap().take() {
            engine.stop(Duration::from_millis(50));
        }
    }
}

/// A host and one guest that are already connected.
pub fn pair(host: Value) -> (Peer, Peer) {
    let host = Peer::host(host);
    let guest = Peer::guest("Guest", &host.text("invite"));
    host.wait("joined");
    guest.wait("joined");
    (host, guest)
}

pub fn invite(code: &str) -> Value {
    let raw = data_encoding::BASE64URL_NOPAD.decode(&code.as_bytes()[4..]).unwrap();
    serde_json::from_slice(&raw).unwrap()
}

pub fn encode_invite(invite: &Value) -> String {
    let text = invite.to_string();
    format!("SR1-{}", data_encoding::BASE64URL_NOPAD.encode(text.as_bytes()))
}

pub fn bytes(length: usize) -> Vec<u8> {
    use rand::RngCore;
    let mut data = vec![0u8; length];
    rand::rng().fill_bytes(&mut data);
    data
}

pub fn write(path: PathBuf, data: impl AsRef<[u8]>) -> PathBuf {
    std::fs::create_dir_all(path.parent().unwrap()).unwrap();
    std::fs::write(&path, data).unwrap();
    path
}

pub fn first_file(value: &Value) -> PathBuf {
    value["files"][0].as_str().unwrap().into()
}

pub fn same(a: &Path, b: &[u8]) -> bool {
    std::fs::read(a).unwrap() == b
}

/// A relay on this computer, kept running until dropped.
pub struct Relay {
    pub url: String,
    _runtime: tokio::runtime::Runtime,
    _server: iroh_relay::server::Server,
}

impl Relay {
    pub fn start() -> Self {
        use iroh_relay::server::{RelayConfig, Server, ServerConfig};
        let runtime = tokio::runtime::Runtime::new().unwrap();
        let server = runtime
            .block_on(async {
                let mut config = ServerConfig::default();
                config.relay = Some(RelayConfig::new(([127, 0, 0, 1], 0)));
                Server::spawn(config).await
            })
            .unwrap();
        Self {
            url: format!("http://{}/", server.http_addr().unwrap()),
            _runtime: runtime,
            _server: server,
        }
    }
}

/// An MP4 with its index, `moov`, behind the video. Returns where the index starts.
pub fn mp4_with_index_last(video: usize, index: usize) -> (Vec<u8>, usize) {
    let atom = |kind: &[u8; 4], content: &[u8]| {
        [&(content.len() as u32 + 8).to_be_bytes()[..], kind, content].concat()
    };
    let start = [atom(b"ftyp", &[1; 24]), atom(b"mdat", &bytes(video))].concat();
    let at = start.len();
    (([start, atom(b"moov", &bytes(index))].concat()), at)
}

/// An MKV with its index, `Cues`, behind `video` bytes and in front of `rest` bytes. Returns
/// where the index starts.
pub fn mkv_with_index_at(video: usize, rest: usize) -> (Vec<u8>, usize) {
    let part = |id: &[u8], content: &[u8]| {
        [id, &(content.len() as u64 | 1 << 56).to_be_bytes(), content].concat()
    };
    let seek_head = |position: u64| {
        let id = part(&[0x53, 0xAB], &[0x1C, 0x53, 0xBB, 0x6B]);
        let position = part(&[0x53, 0xAC], &position.to_be_bytes());
        part(&[0x11, 0x4D, 0x9B, 0x74], &part(&[0x4D, 0xBB], &[id, position].concat()))
    };
    let cluster = part(&[0x1F, 0x43, 0xB6, 0x75], &bytes(video));
    let at = seek_head(0).len() + cluster.len();
    let mut segment = [seek_head(at as u64), cluster].concat();
    segment.extend(part(&[0x1C, 0x53, 0xBB, 0x6B], &bytes(2000)));
    if rest > 0 {
        segment.extend(part(&[0xEC], &vec![0; rest]));
    }
    let header = part(&[0x1A, 0x45, 0xDF, 0xA3], &[0; 20]);
    let start = header.len() + 12;
    ([header, part(&[0x18, 0x53, 0x80, 0x67], &segment)].concat(), start + at)
}
