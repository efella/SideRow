//! One room, from the first command to the last guest leaving (`siderow/1`).
//!
//! Room state belongs to a single engine thread. Tasks on that thread interleave only at
//! `.await`, so no borrow of the state may be held across one.

use std::{
    cell::{Cell, OnceCell, RefCell},
    collections::{HashMap, HashSet},
    net::SocketAddr,
    num::NonZeroU16,
    rc::{Rc, Weak},
    time::Duration,
};

use futures_util::FutureExt;
use hmac::{Hmac, Mac};
use indexmap::IndexMap;
use iroh::{
    endpoint::{
        default_relay_mode, presets, ConnectError, ConnectingError, Connection, ConnectionError,
        PortmapperConfig, RecvStream, SendStream, VarInt,
    },
    Endpoint, EndpointAddr, EndpointId, RelayMode, RelayUrl,
};
use serde::Deserialize;
use serde_json::{json, Map, Value};
use sha2::Sha256;
use tokio::{
    sync::{mpsc, oneshot, Notify},
    task::{spawn_local, AbortHandle},
    time::{sleep, timeout, Instant},
};

use crate::{
    bulk::{self, Bulk, OfferCommand},
    code::{self, is_hex, RoomRecord, HOUR_MS},
    discovery::{self, now_ms, Bootstrap, Publisher, Status},
    error::{valid, Fail, Res},
    gate::{SecurityGate, MAX_FAILED_PROOFS, MAX_PENDING_KNOCKS},
    invite::{self, Invite},
    limits::{Limiter, Scheduler},
    offer::SharedOffer,
    paths::{self, Route},
    router,
    sanitize::{self, ReactionLimiter},
};

const ALPN: &[u8] = b"siderow/1";
const MAX_PACKET: usize = 24_576;
const MAX_MESSAGES_PER_SECOND: u32 = 80;
const INVITE_LIFE_MS: u64 = 600_000;
/// Closes a connection because the host removed that guest. Versions before 1.1 ignore it.
const REMOVED: u32 = 0x4b49;
/// Playback commands that **Host only** keeps for the host.
const CONTROLS: [&str; 13] = [
    "play",
    "pause",
    "seek",
    "step",
    "rate",
    "switch",
    "select",
    "advance",
    "nextrequest",
    "cancelnext",
    "playlist",
    "playlist_op",
    "url_load",
];

pub type Emit = Rc<dyn Fn(&str, Value)>;

/// The app's `start` command. Unknown fields are ignored and missing ones get defaults.
#[derive(Debug, Clone, Default, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct StartCommand {
    host: bool,
    code: Option<String>,
    relay: Option<String>,
    local: bool,
    auto_allow_relay_transfers: bool,
    name: Option<String>,
    capacity: Option<f64>,
    streams: Option<f64>,
    host_only: bool,
    knock_to_join: Option<bool>,
    timeline_only: bool,
    upload_limit_mbps: Option<f64>,
    host_port: Option<u32>,
    port_mapping: bool,
    room_locked: bool,
    #[cfg(feature = "test-hooks")]
    #[serde(default = "TestHooks::from_env")]
    test: TestHooks,
}

/// Ways for the network tests to force a situation that is hard to produce on demand.
#[cfg(feature = "test-hooks")]
#[derive(Debug, Clone, Default, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct TestHooks {
    /// DHT nodes to use instead of the public ones.
    bootstrap: Option<Vec<String>>,
    /// Never use a direct path.
    relay_only: bool,
    /// Dial through the relay first, so a direct path has to be found while connected.
    hide_addresses: bool,
    /// Use only the network interface with this address. Two computers that also share a VPN would
    /// otherwise connect through it, and the test would say nothing about their real networks.
    pub interface: Option<std::net::Ipv4Addr>,
}

#[cfg(feature = "test-hooks")]
impl TestHooks {
    /// For tests that drive the whole app, which has no way to pass these itself.
    pub fn from_env() -> Self {
        std::env::var("SIDEROW_TEST_HOOKS")
            .ok()
            .and_then(|text| serde_json::from_str(&text).ok())
            .unwrap_or_default()
    }
}

impl StartCommand {
    fn bootstrap(&self) -> Bootstrap {
        #[cfg(feature = "test-hooks")]
        return self.test.bootstrap.clone();
        #[cfg(not(feature = "test-hooks"))]
        None
    }
}

struct Session {
    remote: String,
    name: RefCell<String>,
    epoch: String,
    conn: Connection,
    out: mpsc::UnboundedSender<Vec<u8>>,
    route: Cell<Route>,
    writer: AbortHandle,
}

impl Session {
    fn queue(&self, message: Value) {
        let data = message.to_string().into_bytes();
        if data.len() > MAX_PACKET || self.out.send(data).is_err() {
            self.close();
        }
    }

    fn close(&self) {
        self.conn.close(VarInt::from_u32(0), b"");
    }
}

impl Drop for Session {
    fn drop(&mut self) {
        self.writer.abort();
    }
}

struct Link {
    bulk: Rc<Bulk>,
    progress: Cell<u64>,
    offer: RefCell<Option<Rc<SharedOffer>>>,
}

struct Pending {
    name: String,
    decision: Option<oneshot::Sender<bool>>,
}

#[derive(Default)]
struct State {
    /// The epoch the app uses. It stays the same while at least one session is open.
    epoch: String,
    /// The room's host. Guests refuse to talk to anyone else.
    room: String,
    secret: Vec<u8>,
    expires: u64,
    short_code: String,
    host_only: bool,
    timeline_only: bool,
    playlist: Option<Value>,
    room_url: Option<Value>,
    stats: Map<String, Value>,
    gate: SecurityGate,
    reactions: ReactionLimiter,
    sessions: IndexMap<String, Rc<Session>>,
    /// Admitted guests and the room key each one proved, so a new code does not lock them out.
    approved: HashMap<String, Vec<u8>>,
    removed: HashSet<String>,
    pending: IndexMap<String, Pending>,
    links: HashMap<String, Rc<Link>>,
    batch: Option<Rc<SharedOffer>>,
    publisher: Option<Publisher>,
    invite_timer: Option<AbortHandle>,
    /// Set by the guest once it has been let in: from then on it always reconnects.
    pinned: bool,
    kicked: bool,
    last_path: Value,
}

pub struct Room {
    this: Weak<Room>,
    host: bool,
    local: bool,
    capacity: usize,
    name: RefCell<String>,
    options: StartCommand,
    relay: RefCell<String>,
    endpoint: OnceCell<Endpoint>,
    mapper: RefCell<Option<portmapper::Client>>,
    port_opened: Notify,
    router_task: RefCell<Option<AbortHandle>>,
    shared: Rc<bulk::Shared>,
    s: RefCell<State>,
    emit: Emit,
    /// Fires when the room cannot continue and the engine should shut down.
    pub ended: Notify,
    #[cfg(feature = "test-hooks")]
    blocked_until: Cell<Option<Instant>>,
    #[cfg(feature = "test-hooks")]
    stalled_until: Cell<Option<Instant>>,
}

fn nonce() -> String {
    hex::encode(rand::random::<[u8; 16]>())
}

fn proof(key: &[u8], room: &str, parts: [&str; 4]) -> Hmac<Sha256> {
    let [host, guest, challenge, epoch] = parts;
    let input = json!(["siderow/1", room, host, guest, challenge, epoch]).to_string();
    let mut mac = Hmac::<Sha256>::new_from_slice(key).expect("HMAC takes any key length");
    mac.update(input.as_bytes());
    mac
}

async fn read(recv: &mut RecvStream) -> Res<Value> {
    let mut head = [0u8; 4];
    recv.read_exact(&mut head).await.map_err(|_| Fail::Network)?;
    let size = u32::from_be_bytes(head) as usize;
    valid(size > 0 && size <= MAX_PACKET)?;
    let mut data = vec![0u8; size];
    recv.read_exact(&mut data).await.map_err(|_| Fail::Network)?;
    serde_json::from_slice(&data).map_err(|_| Fail::Network)
}

async fn write(send: &mut SendStream, data: &[u8]) -> Res<()> {
    valid(data.len() <= MAX_PACKET)?;
    let packet = [&(data.len() as u32).to_be_bytes()[..], data].concat();
    send.write_all(&packet).await.map_err(|_| Fail::Network)
}

async fn within<T>(limit: Duration, step: impl std::future::Future<Output = Res<T>>) -> Res<T> {
    timeout(limit, step).await.map_err(|_| Fail::Network)?
}

fn is_present(value: Option<&Value>) -> bool {
    !matches!(value, None | Some(Value::Null | Value::Bool(false)))
}

struct Authenticated {
    remote: String,
    name: String,
    epoch: String,
    key: Vec<u8>,
    send: SendStream,
    recv: RecvStream,
}

impl Room {
    pub fn new(options: StartCommand, emit: Emit) -> Rc<Self> {
        let host = options.host;
        let mut name = sanitize::name(options.name.as_deref());
        if name.is_empty() {
            name = if host { "Host" } else { "Guest" }.to_owned();
        }
        let capacity = options.capacity.map_or(8, |c| c as i64);
        let shared = Rc::new(bulk::Shared {
            local: Cell::new(options.local),
            relay: RefCell::default(),
            auto_relay: Cell::new(options.auto_allow_relay_transfers),
            limiter: Limiter::default(),
            scheduler: Scheduler::new(options.streams.unwrap_or(0.0) as i64),
        });
        shared.limiter.set_mbps(options.upload_limit_mbps.unwrap_or(0.0));
        let mut state = State {
            host_only: options.host_only,
            timeline_only: options.timeline_only,
            ..State::default()
        };
        state.gate.room_locked = options.room_locked;
        state.gate.knock_to_join = options.knock_to_join != Some(false);
        Rc::new_cyclic(|this| Self {
            this: this.clone(),
            host,
            local: options.local,
            capacity: if capacity == 0 { 8 } else { capacity.clamp(2, 16) as usize },
            name: name.into(),
            relay: RefCell::default(),
            endpoint: OnceCell::new(),
            mapper: RefCell::default(),
            port_opened: Notify::new(),
            router_task: RefCell::default(),
            shared,
            s: RefCell::new(state),
            emit,
            ended: Notify::new(),
            options,
            #[cfg(feature = "test-hooks")]
            blocked_until: Cell::default(),
            #[cfg(feature = "test-hooks")]
            stalled_until: Cell::default(),
        })
    }

    fn emit(&self, event: &str, value: Value) {
        (self.emit)(event, value);
    }

    fn spawn(
        &self,
        task: impl FnOnce(Rc<Self>) -> futures_util::future::LocalBoxFuture<'static, ()>,
    ) -> AbortHandle {
        let this = self.this.upgrade().expect("a room method runs on a live room");
        spawn_local(task(this)).abort_handle()
    }

    fn fatal(&self, message: &str) {
        self.emit("error", json!(invite::redact(message)));
        self.ended.notify_one();
    }

    // --- Starting -------------------------------------------------------------------------

    pub async fn run(self: Rc<Self>) {
        if self.open().await.is_err() {
            self.fatal("Room unavailable. Check invite, connection and HTTPS relay.");
        }
    }

    async fn open(self: &Rc<Self>) -> Res<()> {
        const BAD: Fail = Fail::Network;
        let mut relay = String::new();
        if !self.local {
            relay = invite::parse_relay_url(self.options.relay.as_deref().unwrap_or_default())
                .ok_or(BAD)?;
        }
        let port = match self.options.host_port.unwrap_or(0) {
            0 => 0,
            _ if !self.host => 0,
            port @ 1024..=65535 => port as u16,
            _ => return Err(BAD),
        };
        let invite = if self.host { None } else { Some(self.find_room().await?) };
        if let Some(invite) = invite.as_ref().filter(|_| !self.local && relay.is_empty()) {
            relay = invite::parse_relay_url(&invite.relay).ok_or(BAD)?;
        }
        self.relay.replace(relay.clone());
        self.shared.relay.replace(relay.clone());

        let endpoint = match self.bind(port, &relay).await {
            Ok(endpoint) => endpoint,
            Err(_) if port > 0 => {
                self.emit("portInUse", json!({"port": port}));
                self.fatal(&format!(
                    "UDP port {port} is already in use. Choose another port in Preferences → Network or retry with an automatic port."
                ));
                return Ok(());
            }
            Err(error) => return Err(error),
        };
        let me = endpoint.id().to_string();
        let _ = self.endpoint.set(endpoint.clone());
        self.emit("self", json!(me));
        if self.maps_port() {
            let endpoint = endpoint.clone();
            let task =
                self.spawn(|this| Box::pin(async move { this.open_router_port(&endpoint).await }));
            self.router_task.replace(Some(task));
        }

        let Some(invite) = invite else {
            self.host_room(&endpoint, me).await;
            return Ok(());
        };
        {
            let mut s = self.s.borrow_mut();
            s.room = invite.room.clone();
            s.secret = hex::decode(&invite.key).map_err(|_| BAD)?;
            s.expires = invite.expires;
        }
        let id: EndpointId = invite.room.parse().map_err(|_| BAD)?;
        let mut address = EndpointAddr::new(id);
        if !self.hide_addresses() {
            for addr in &invite.addrs {
                address = address.with_ip_addr(addr.parse().map_err(|_| BAD)?);
            }
        }
        if !self.local {
            let hint =
                if relay.is_empty() { invite.hint.unwrap_or_default() } else { relay.clone() };
            if let Ok(url) = hint.parse::<RelayUrl>() {
                // An invite may only point at the public relays, unless the user chose a relay.
                if !relay.is_empty() || default_relay_mode().relay_map().contains(&url) {
                    address = address.with_relay_url(url);
                }
            }
        }
        self.dial(&endpoint, address).await;
        Ok(())
    }

    fn hide_addresses(&self) -> bool {
        #[cfg(feature = "test-hooks")]
        return self.options.test.hide_addresses || self.options.test.relay_only;
        #[cfg(not(feature = "test-hooks"))]
        false
    }

    async fn find_room(&self) -> Res<Invite> {
        let text = self.options.code.as_deref().unwrap_or_default();
        if code::normalize(text).is_none() {
            return invite::parse(text, now_ms()).ok_or(Fail::Network);
        }
        self.emit("resolving", json!(text));
        let found = discovery::resolve(text, self.options.bootstrap()).await;
        let record = found.ok_or(Fail::Network)?;
        Ok(Invite {
            room: record.node_id,
            key: record.secret,
            expires: now_ms() + HOUR_MS,
            addrs: record.addrs,
            hint: (!record.relay.is_empty()).then(|| record.relay.clone()),
            relay: record.relay,
        })
    }

    async fn bind(&self, port: u16, relay: &str) -> Res<Endpoint> {
        let mut builder = if self.local {
            Endpoint::builder(presets::Minimal).relay_mode(RelayMode::Disabled)
        } else if let (false, Ok(url)) = (relay.is_empty(), relay.parse::<RelayUrl>()) {
            Endpoint::builder(presets::Minimal).relay_mode(RelayMode::custom([url]))
        } else {
            Endpoint::builder(presets::N0)
        };
        // Left on, iroh would map a port on every router. That is for the user to choose.
        builder = builder
            .alpns(vec![ALPN.to_vec()])
            .portmapper_config(PortmapperConfig::Disabled)
            .transport_config(paths::transport());
        if port > 0 {
            let addr = SocketAddr::from(([0, 0, 0, 0], port));
            builder = builder.bind_addr(addr).map_err(|_| Fail::Network)?;
        }
        #[cfg(feature = "test-hooks")]
        if self.options.test.relay_only {
            builder = builder.clear_ip_transports();
        }
        #[cfg(feature = "test-hooks")]
        if let Some(ip) = self.options.test.interface {
            builder =
                builder.clear_ip_transports().bind_addr((ip, port)).map_err(|_| Fail::Network)?;
        }
        builder.bind().await.map_err(|_| Fail::Network)
    }

    async fn host_room(self: &Rc<Self>, endpoint: &Endpoint, me: String) {
        if !self.local {
            let _ = timeout(Duration::from_secs(4), async {
                let mapped = async {
                    // With the setting on, the first invite waits for the mapped address.
                    if self.maps_port() {
                        let _ =
                            timeout(Duration::from_millis(2500), self.port_opened.notified()).await;
                    }
                };
                tokio::join!(endpoint.online(), mapped)
            })
            .await;
        }
        {
            let mut s = self.s.borrow_mut();
            s.secret = rand::random::<[u8; 32]>().to_vec();
            s.short_code = code::generate();
            s.room = me;
        }
        let reachable = self.share_invite();
        self.emit_security();
        if !self.local && !reachable {
            self.emit("offline", json!(""));
        }
        self.publish_code();
        self.listen(endpoint).await;
    }

    /// Only for a host who turned the setting on.
    fn maps_port(&self) -> bool {
        self.host && !self.local && self.options.port_mapping
    }

    /// Opens this room's port on the router if that can help a direct connection, and keeps the
    /// address up to date. The room works without it.
    async fn open_router_port(&self, endpoint: &Endpoint) {
        let port = endpoint.bound_sockets().iter().find(|a| a.is_ipv4()).map_or(0, |a| a.port());
        let Some(port) = NonZeroU16::new(port) else { return };
        // In a task of its own, so leaving the room right away still lets it clean up.
        if !tokio::spawn(router::is_reachable()).await.unwrap_or(false) {
            self.port_opened.notify_one();
            return;
        }
        let client = router::map(port);
        let mut external = client.watch_external_address();
        self.mapper.replace(Some(client));
        let mut current: Option<SocketAddr> = None;
        while external.changed().await.is_ok() {
            let next = external.borrow_and_update().map(SocketAddr::from);
            if next == current {
                continue;
            }
            if let Some(old) = current {
                endpoint.remove_external_addr(&old).await;
            }
            if let Some(new) = next {
                endpoint.add_external_addr(new).await;
            }
            current = next;
            self.port_opened.notify_one();
        }
    }

    fn direct_addresses(&self, limit: usize) -> Vec<String> {
        let Some(endpoint) = self.endpoint.get() else {
            return vec![];
        };
        let mut addrs: Vec<String> = endpoint.addr().ip_addrs().map(|a| a.to_string()).collect();
        let mapped = self.mapper.borrow();
        if let Some(mapped) = mapped.as_ref().and_then(|m| *m.watch_external_address().borrow()) {
            let mapped = mapped.to_string();
            addrs.retain(|a| *a != mapped);
            addrs.insert(0, mapped);
        }
        addrs.truncate(limit);
        addrs
    }

    fn relay_hint(&self) -> String {
        let own = self.endpoint.get().and_then(|e| {
            let addr = e.addr();
            let url = addr.relay_urls().next().map(|u| u.to_string());
            url
        });
        own.unwrap_or_else(|| self.relay.borrow().clone())
    }

    /// Emits a fresh invite. Returns whether the room can be reached through a relay.
    fn share_invite(&self) -> bool {
        if self.endpoint.get().is_none() {
            return false;
        }
        let hint = self.relay_hint();
        let addrs = self.direct_addresses(10);
        let (text, short_code) = {
            let mut s = self.s.borrow_mut();
            s.expires = now_ms() + INVITE_LIFE_MS;
            let hint = Some(hint.as_str()).filter(|h| !h.is_empty());
            let relay = self.relay.borrow();
            let text = invite::encode(&s.room, &s.secret, s.expires, &addrs, hint, &relay);
            (text, s.short_code.clone())
        };
        self.emit("invite", json!(text));
        if !short_code.is_empty() {
            self.emit("shortCode", json!(short_code));
        }
        let timer = self.spawn(|this| {
            async move {
                sleep(Duration::from_millis(INVITE_LIFE_MS)).await;
                let unused = {
                    let s = this.s.borrow();
                    s.approved.is_empty() && this.local && now_ms() >= s.expires
                };
                if unused {
                    this.fatal("Invite expired. Create a fresh room.");
                }
            }
            .boxed_local()
        });
        if let Some(old) = self.s.borrow_mut().invite_timer.replace(timer) {
            old.abort();
        }
        !hint.is_empty()
    }

    fn publish_code(&self) {
        if self.local {
            self.emit("dhtStatus", json!("unavailable"));
            return;
        }
        let weak = self.this.clone();
        let describe = Rc::new({
            let (weak, room, secret) = {
                let s = self.s.borrow();
                (weak.clone(), s.room.clone(), hex::encode(&s.secret))
            };
            move || {
                let (relay, addrs) = weak.upgrade().map_or_else(Default::default, |this| {
                    let relay = this.relay.borrow().clone();
                    let relay = if relay.is_empty() { this.relay_hint() } else { relay };
                    (relay, this.direct_addresses(4))
                });
                RoomRecord::new(room.clone(), relay, addrs, secret.clone())
            }
        });
        let notify = Rc::new(move |status: Status| {
            let Some(this) = weak.upgrade() else { return };
            let (name, again) = match status {
                Status::Publishing => ("publishing", false),
                Status::Published { again } => ("published", again),
                Status::Unavailable => ("unavailable", false),
            };
            if name == "published" {
                this.s.borrow_mut().expires = now_ms() + HOUR_MS;
            }
            this.emit("dhtStatus", json!(name));
            if again {
                this.emit_security();
            }
        });
        // Taken out while publishing, because `publish` reports its first status right away.
        let publisher = self.s.borrow_mut().publisher.take();
        let mut publisher = publisher.unwrap_or_else(|| Publisher::new(self.options.bootstrap()));
        let short_code = self.s.borrow().short_code.clone();
        publisher.publish(&short_code, describe, notify);
        self.s.borrow_mut().publisher = Some(publisher);
    }

    // --- Reporting ------------------------------------------------------------------------

    fn emit_security(&self) {
        if self.host {
            let snapshot = self.s.borrow().gate.snapshot(now_ms());
            self.emit("securityState", snapshot);
        }
    }

    fn sessions(&self) -> Vec<Rc<Session>> {
        self.s.borrow().sessions.values().cloned().collect()
    }

    fn broadcast(&self, field: &str, value: &Value) {
        for session in self.sessions() {
            session.queue(json!({"epoch": session.epoch, field: value}));
        }
    }

    fn roster(&self) {
        if !self.host || self.endpoint.get().is_none() {
            return;
        }
        let value = {
            let s = self.s.borrow();
            let member = |id: &str, name: &str, role: &str, progress: Option<u64>| {
                let mut m = json!({
                    "ready": false, "matchTier": "Waiting", "rttMs": 0, "offsetMs": 0,
                    "transferProgress": 0, "peerId": id, "name": name, "role": role,
                });
                let fields = m.as_object_mut().expect("built as an object");
                if let Some(stats) = s.stats.get(id).and_then(Value::as_object) {
                    fields.extend(stats.clone());
                }
                if let Some(progress) = progress {
                    fields.insert("transferProgress".into(), progress.into());
                }
                m
            };
            let mut members = vec![member(&s.room, &self.name.borrow(), "host", None)];
            members.extend(s.sessions.values().map(|session| {
                let progress = s.links.get(&session.remote).map_or(0, |l| l.progress.get());
                member(&session.remote, &session.name.borrow(), "guest", Some(progress))
            }));
            json!({
                "members": members, "hostOnly": s.host_only, "timelineOnly": s.timeline_only,
                "roomLocked": s.gate.room_locked, "knockToJoin": s.gate.knock_to_join,
            })
        };
        self.emit("roster", value.clone());
        self.broadcast("roster", &value);
    }

    fn report_paths(&self) {
        let value = {
            let mut s = self.s.borrow_mut();
            if s.sessions.is_empty() {
                s.last_path = Value::Null;
                return;
            }
            let state = paths::combine(s.sessions.values().map(|x| x.route.get()));
            let peers: Map<String, Value> = s
                .sessions
                .values()
                .map(|x| (x.remote.clone(), x.route.get().as_str().into()))
                .collect();
            let value = json!({"state": state, "peers": peers});
            if s.last_path == value {
                return;
            }
            s.last_path = value.clone();
            value
        };
        self.emit("path", value);
    }

    fn route_changed(&self, remote: &str, route: Route) {
        let link = {
            let s = self.s.borrow();
            let Some(session) = s.sessions.get(remote) else {
                return;
            };
            let before = session.route.replace(route);
            let found_direct = route == Route::Direct && before != Route::Direct;
            found_direct.then(|| s.links.get(remote).cloned()).flatten()
        };
        self.report_paths();
        if let Some(link) = link {
            link.bulk.upgraded();
        }
    }

    fn prompt(&self) {
        let first = {
            let s = self.s.borrow();
            let count = s.pending.len();
            s.pending.first().map(|(id, p)| (id.clone(), p.name.clone(), count))
        };
        let Some((id, name, count)) = first else {
            self.emit("dismiss", json!(""));
            return;
        };
        self.emit("approval", json!({"peerId": id, "name": name, "pendingCount": count}));
        self.emit("request", json!(id[..10]));
    }

    // --- Transfers ------------------------------------------------------------------------

    fn link(&self, id: &str) -> Rc<Link> {
        if let Some(link) = self.s.borrow().links.get(id) {
            return link.clone();
        }
        let (weak, peer) = (self.this.clone(), id.to_owned());
        let emit = Rc::new(move |event: &'static str, value: Value| {
            if let Some(this) = weak.upgrade() {
                this.transfer_event(&peer, event, value);
            }
        });
        let (weak, peer) = (self.this.clone(), id.to_owned());
        let control = Box::new(move |packet: Value| {
            let session = weak.upgrade().and_then(|t| t.s.borrow().sessions.get(&peer).cloned());
            let Some(session) = session else { return };
            let mut message = json!({"epoch": session.epoch, "bulk": packet});
            if let Some(observed) = paths::observed_address(&session.conn) {
                message["observed"] = json!(observed);
            }
            session.queue(message);
        });
        let link = Rc::new(Link {
            bulk: Bulk::new(id.to_owned(), self.shared.clone(), emit, control),
            progress: Cell::default(),
            offer: RefCell::default(),
        });
        self.s.borrow_mut().links.insert(id.to_owned(), link.clone());
        link
    }

    fn transfer_event(&self, id: &str, event: &'static str, mut value: Value) {
        if event != "transfer" {
            self.emit(event, value);
            return;
        }
        let Some(link) = self.s.borrow().links.get(id).cloned() else {
            self.emit(event, value);
            return;
        };
        let number = |name: &str| value[name].as_u64().unwrap_or(0);
        let done = (number("done") * 100).checked_div(number("total")).unwrap_or(0);
        link.progress.set(done.min(100));
        let offer = link.offer.borrow().clone();
        if let Some(offer) = offer.filter(|_| value["sender"] == true) {
            offer.status.borrow_mut().insert(id.to_owned(), value.clone());
            if value["state"] == "idle" || value["state"] == "sent" {
                link.offer.take();
                offer.release(id);
                if offer.is_empty() {
                    offer.pending.take();
                    let mut s = self.s.borrow_mut();
                    if s.batch.as_ref().is_some_and(|b| Rc::ptr_eq(b, &offer)) {
                        s.batch = None;
                    }
                }
            }
            if !offer.is_empty() {
                let Some(combined) = offer.aggregate() else {
                    return;
                };
                value = combined;
            }
        }
        self.emit(event, value);
    }

    fn set_upload_limit(&self, cmd: &Value) {
        let positive = |name: &str| cmd[name].as_f64().filter(|n| *n > 0.0);
        if let Some(mbps) = positive("capMbps") {
            self.shared.limiter.set_mbps(mbps);
        } else if let Some(mibps) = positive("cap") {
            self.shared.limiter.set_mibps(mibps);
        } else if cmd.get("capMbps").is_some() || cmd.get("cap").is_some() {
            self.shared.limiter.set_mbps(0.0);
        }
    }

    fn transfer(&self, cmd: &Value) {
        let action = cmd["action"].as_str().unwrap_or_default();
        match action {
            "policy" => self.shared.auto_relay.set(cmd["autoAllowRelayTransfers"] == true),
            "limit" => self.set_upload_limit(cmd),
            "prepared" => {
                let batch = self.s.borrow().batch.clone();
                let waiting = batch.as_ref().and_then(|b| {
                    let index = b.pending.borrow().as_ref().map(|(i, _)| *i as u64)?;
                    (cmd["index"].as_u64() == Some(index)).then(|| b.pending.take()).flatten()
                });
                if let (Some((_, tx)), Some(path)) = (waiting, cmd["path"].as_str()) {
                    let _ = tx.send(path.into());
                    return;
                }
            }
            "offer" if self.host => return self.offer_to_guests(cmd),
            _ => {}
        }
        let only = cmd["peerId"].as_str().filter(|id| !id.is_empty());
        let links: Vec<Rc<Link>> = {
            let s = self.s.borrow();
            let wanted = |id: &str| only.is_none_or(|only| only == id);
            s.links.iter().filter(|(id, _)| wanted(id)).map(|(_, l)| l.clone()).collect()
        };
        for link in links {
            if action != "offer" {
                link.bulk.command(cmd);
            } else if let Ok(offer) = serde_json::from_value::<OfferCommand>(cmd.clone()) {
                link.bulk.offer(offer, None);
            }
        }
    }

    fn offer_to_guests(&self, cmd: &Value) {
        if self.s.borrow().batch.is_some() {
            return;
        }
        self.set_upload_limit(cmd);
        let targets = cmd["targets"].as_array();
        let connected: Vec<String> = self.s.borrow().sessions.keys().cloned().collect();
        let ids: Vec<String> = connected
            .into_iter()
            .filter(|id| targets.is_none_or(|t| t.iter().any(|x| x == id.as_str())))
            .filter(|id| !self.link(id).bulk.busy())
            .collect();
        let offer = serde_json::from_value::<OfferCommand>(cmd.clone());
        let (Ok(offer), false) = (offer, ids.is_empty()) else {
            self.emit("transfer", json!({"state": "idle", "detail": "No available recipients."}));
            return;
        };
        let weak = self.this.clone();
        let on_release = Box::new(move |id: &str| {
            if let Some(this) = weak.upgrade() {
                this.emit("releaseConsumer", json!(id));
            }
        });
        let batch = SharedOffer::new(ids.clone(), cmd["temporary"] == true, on_release);
        self.s.borrow_mut().batch = Some(batch.clone());
        self.emit("consumers", json!(ids));
        for id in ids {
            let link = self.link(&id);
            link.offer.replace(Some(batch.clone()));
            link.bulk.offer(offer.clone(), Some(batch.clone()));
        }
    }

    // --- Connections ----------------------------------------------------------------------

    fn is_blocked(&self, remote: &str) -> bool {
        let s = self.s.borrow();
        s.removed.contains(remote) || s.gate.is_banned(remote)
    }

    async fn authenticate(&self, conn: &Connection) -> Res<Authenticated> {
        let remote = conn.remote_id().to_string();
        let endpoint = self.endpoint.get().ok_or(Fail::Network)?;
        let me = endpoint.id().to_string();
        if !self.host {
            let (room, key) = {
                let s = self.s.borrow();
                (s.room.clone(), s.secret.clone())
            };
            valid(remote == room)?;
            let (mut send, mut recv) = conn.open_bi().await.map_err(|_| Fail::Network)?;
            let challenge = nonce();
            let hello = json!({"challenge": challenge, "name": *self.name.borrow()}).to_string();
            write(&mut send, hello.as_bytes()).await?;
            let reply = read(&mut recv).await?;
            let epoch = reply["epoch"].as_str().filter(|e| is_hex(e, 32)).ok_or(Fail::Network)?;
            let mac = proof(&key, &room, [&remote, &me, &challenge, epoch]);
            let mac = hex::encode(mac.finalize().into_bytes());
            write(&mut send, json!({"mac": mac}).to_string().as_bytes()).await?;
            let (epoch, name) = (epoch.to_owned(), String::new());
            return Ok(Authenticated { remote, name, epoch, key, send, recv });
        }
        valid(!self.is_blocked(&remote) && self.s.borrow().gate.can_accept(&remote, now_ms()))?;
        let (mut send, mut recv) = conn.accept_bi().await.map_err(|_| Fail::Network)?;
        let checked = async {
            let hello = read(&mut recv).await?;
            let mut name = sanitize::name(hello["name"].as_str());
            if name.is_empty() {
                name = "Guest".to_owned();
            }
            let challenge =
                hello["challenge"].as_str().filter(|c| is_hex(c, 32)).ok_or(Fail::Network)?;
            let epoch = nonce();
            write(&mut send, json!({"epoch": epoch}).to_string().as_bytes()).await?;
            let answer = read(&mut recv).await?;
            let mac = answer["mac"].as_str().filter(|m| m.len() == 64).ok_or(Fail::Network)?;
            let mac = hex::decode(mac).map_err(|_| Fail::Network)?;
            let (room, key) = {
                let s = self.s.borrow();
                (s.room.clone(), s.approved.get(&remote).unwrap_or(&s.secret).clone())
            };
            proof(&key, &room, [&me, &remote, challenge, &epoch])
                .verify_slice(&mac)
                .map_err(|_| Fail::Network)?;
            Ok::<_, Fail>((name, epoch, key))
        }
        .await;
        match checked {
            Ok((name, epoch, key)) => {
                self.s.borrow_mut().gate.reset_failures(&remote);
                Ok(Authenticated { remote, name, epoch, key, send, recv })
            }
            Err(error) => {
                self.count_failure(&remote);
                Err(error)
            }
        }
    }

    fn count_failure(&self, remote: &str) {
        let outcome = {
            let mut s = self.s.borrow_mut();
            let known = s.approved.contains_key(remote);
            s.gate.record_failure(remote, now_ms(), known)
        };
        if outcome.banned {
            debug_assert!(outcome.peer_failures >= MAX_FAILED_PROOFS);
            self.emit("security", json!({"kind": "peerBanned", "peerId": remote}));
            self.emit_security();
        }
        if outcome.circuit_breaker {
            let seconds = crate::gate::FLOOD_COOLDOWN_MS / 1000;
            self.emit(
                "security",
                json!({"kind": "circuitBreaker", "cooldownSeconds": seconds,
                    "until": outcome.cooldown_until}),
            );
            self.emit_security();
        }
    }

    /// Host only: decides whether a guest that proved the room key may enter.
    async fn admit(&self, conn: &Connection, auth: &Authenticated) -> Res<()> {
        let remote = &auth.remote;
        let stale = {
            let s = self.s.borrow();
            valid(!s.pending.contains_key(remote))?;
            valid(!s.removed.contains(remote) && s.gate.can_accept(remote, now_ms()))?;
            s.sessions.get(remote).cloned()
        };
        // The guest proved who it is, so an open session of its own is one whose network died
        // before it could say goodbye. Waiting for that to time out would keep the guest outside.
        if let Some(stale) = stale {
            stale.close();
            self.close_session(&stale);
        }
        {
            let s = self.s.borrow();
            valid(s.sessions.len() + s.pending.len() < self.capacity - 1)?;
            if s.approved.contains_key(remote) {
                return Ok(());
            }
            valid(now_ms() < s.expires)?;
        }
        if self.s.borrow().gate.knock_to_join {
            let (tx, rx) = oneshot::channel();
            let first = {
                let mut s = self.s.borrow_mut();
                valid(s.pending.len() < MAX_PENDING_KNOCKS)?;
                let entry = Pending { name: auth.name.clone(), decision: Some(tx) };
                s.pending.insert(remote.clone(), entry);
                s.pending.len() == 1
            };
            if first {
                self.prompt();
            }
            let accepted = tokio::select! {
                decision = rx => decision == Ok(true),
                _ = conn.closed() => false,
                _ = sleep(Duration::from_secs(60)) => false,
            };
            let was_first = {
                let mut s = self.s.borrow_mut();
                s.pending.shift_remove_full(remote).is_some_and(|(at, ..)| at == 0)
            };
            if was_first {
                self.prompt();
            }
            valid(accepted && now_ms() < self.s.borrow().expires && !self.is_blocked(remote))?;
        }
        self.s.borrow_mut().approved.insert(remote.clone(), auth.key.clone());
        Ok(())
    }

    fn open_session(
        &self,
        conn: &Connection,
        remote: String,
        name: String,
        epoch: String,
        mut send: SendStream,
    ) -> Rc<Session> {
        let (out, mut queue) = mpsc::unbounded_channel::<Vec<u8>>();
        let writer = {
            let conn = conn.clone();
            #[cfg(feature = "test-hooks")]
            let weak = self.this.clone();
            spawn_local(async move {
                while let Some(data) = queue.recv().await {
                    #[cfg(feature = "test-hooks")]
                    Self::wait_stall(&weak).await;
                    if write(&mut send, &data).await.is_err() {
                        conn.close(VarInt::from_u32(0), b"");
                        return;
                    }
                }
            })
        };
        Rc::new(Session {
            remote,
            name: name.into(),
            epoch,
            conn: conn.clone(),
            out,
            route: Cell::new(paths::route_of(conn)),
            writer: writer.abort_handle(),
        })
    }

    /// Runs one connection from handshake to close.
    async fn serve(&self, conn: Connection) -> Res<()> {
        let mut session = None;
        let result = std::panic::AssertUnwindSafe(self.talk(&conn, &mut session))
            .catch_unwind()
            .await
            .unwrap_or(Err(Fail::Network));
        let code = if self.host {
            let removed = self.s.borrow().removed.contains(&conn.remote_id().to_string());
            if removed {
                REMOVED
            } else {
                0
            }
        } else {
            // Read before closing, which replaces the reason with our own.
            self.check_removed(conn.close_reason().as_ref());
            0
        };
        conn.close(VarInt::from_u32(code), b"");
        if let Some(session) = session {
            self.close_session(&session);
        }
        result
    }

    fn close_session(&self, session: &Rc<Session>) {
        let id = &session.remote;
        let link = {
            let mut s = self.s.borrow_mut();
            if !s.sessions.get(id).is_some_and(|x| Rc::ptr_eq(x, session)) {
                return;
            }
            s.sessions.shift_remove(id);
            s.stats.shift_remove(id);
            s.reactions.forget(id);
            s.links.get(id).cloned()
        };
        if let Some(link) = link {
            let ends = link.offer.borrow().as_ref().is_some_and(|o| o.temporary || o.group);
            if ends || self.is_blocked(id) {
                link.bulk.cancel();
            }
            link.bulk.disconnected();
            if !link.bulk.busy() {
                self.s.borrow_mut().links.remove(id);
            }
        }
        self.emit("left", json!(id));
        self.roster();
        let empty = {
            let mut s = self.s.borrow_mut();
            let empty = s.sessions.is_empty();
            if empty {
                s.epoch.clear();
            }
            empty
        };
        self.report_paths();
        if empty {
            self.emit("lost", json!(""));
        }
    }

    async fn talk(&self, conn: &Connection, slot: &mut Option<Rc<Session>>) -> Res<()> {
        let mut auth = within(Duration::from_secs(10), self.authenticate(conn)).await?;
        let remote = auth.remote.clone();
        if self.host {
            self.admit(conn, &auth).await?;
        } else {
            let me = self.endpoint.get().map(|e| e.id().to_string()).unwrap_or_default();
            self.emit("waiting", json!(me[..10]));
            let welcome = within(Duration::from_secs(65), read(&mut auth.recv)).await?;
            valid(welcome["accepted"] == auth.epoch.as_str())?;
            auth.name = sanitize::name(welcome["name"].as_str());
            if auth.name.is_empty() {
                auth.name = "Host".to_owned();
            }
        }
        let Authenticated { name, epoch, send, mut recv, .. } = auth;
        let session = {
            let blocked = self.is_blocked(&remote);
            let session = self.open_session(conn, remote.clone(), name, epoch, send);
            let mut s = self.s.borrow_mut();
            let room_left = !self.host || s.sessions.len() < self.capacity - 1;
            valid(!blocked && room_left && !s.sessions.contains_key(&remote))?;
            s.sessions.insert(remote.clone(), session.clone());
            s.pinned |= !self.host;
            session
        };
        *slot = Some(session.clone());
        if self.host {
            session.queue(json!({"accepted": session.epoch, "name": *self.name.borrow()}));
        }
        let first = {
            let mut s = self.s.borrow_mut();
            let first = s.epoch.is_empty();
            if first {
                s.epoch = session.epoch.clone();
            }
            first
        };
        if first {
            self.emit("connected", json!(session.epoch));
        }
        self.link(&remote).bulk.connected();
        self.roster();
        if self.host {
            let (playlist, url) = {
                let s = self.s.borrow();
                (s.playlist.clone(), s.room_url.clone().filter(|_| !s.timeline_only))
            };
            if let Some(playlist) = playlist {
                session.queue(json!({"epoch": session.epoch, "playlist": playlist}));
            }
            if let Some(url) = url {
                session.queue(json!({"epoch": session.epoch, "roomUrl": url}));
            }
        }
        self.emit(
            "joined",
            json!({"peerId": remote, "name": *session.name.borrow(), "epoch": session.epoch}),
        );
        self.report_paths();
        let watch = paths::watch(conn.clone(), |route| self.route_changed(&remote, route));
        let listen = self.receive(&session, &mut recv);
        tokio::pin!(watch, listen);
        tokio::select! {
            result = &mut listen => result,
            // The path list ends with the connection. Reading then reports the reason.
            _ = &mut watch => listen.await,
        }
    }

    async fn receive(&self, session: &Rc<Session>, recv: &mut RecvStream) -> Res<()> {
        let (mut count, mut since) = (0, Instant::now());
        loop {
            #[cfg(feature = "test-hooks")]
            Self::wait_stall(&self.this).await;
            let message = within(Duration::from_secs(6), read(recv)).await?;
            if since.elapsed() >= Duration::from_secs(1) {
                (count, since) = (0, Instant::now());
            }
            count += 1;
            valid(count <= MAX_MESSAGES_PER_SECOND)?;
            valid(message["epoch"] == session.epoch.as_str() && !self.is_blocked(&session.remote))?;
            let Value::Object(message) = message else {
                return Err(Fail::Network);
            };
            if self.on_message(session, message) {
                self.s.borrow_mut().kicked = true;
                return Ok(());
            }
        }
    }

    /// Handles one packet. Returns true when the host has removed this guest.
    fn on_message(&self, session: &Rc<Session>, mut message: Map<String, Value>) -> bool {
        if is_present(message.get("roster")) {
            if !self.host {
                self.emit("roster", message["roster"].take());
            }
            return false;
        }
        if is_present(message.get("playlist")) {
            if let Some(list) = sanitize::playlist(&message["playlist"]).filter(|_| !self.host) {
                self.emit("playlist", list);
            }
            return false;
        }
        if let Some(url) = message.get("roomUrl") {
            if !self.host {
                if url.is_null() {
                    self.emit("roomUrl", Value::Null);
                } else if let Some(url) = sanitize::room_url(url) {
                    self.emit("roomUrl", url);
                }
            }
            return false;
        }
        if is_present(message.get("kicked")) && !self.host {
            return true;
        }
        if let Some(packet) = message.get("bulk").filter(|b| is_present(Some(b))) {
            let busy = self.host && packet["kind"] == "offer" && {
                let s = self.s.borrow();
                s.batch.is_some() || (s.sessions.len() > 1 && packet["subOnly"] != true)
            };
            if busy {
                let reply = json!({"kind": "busy", "id": packet["id"]});
                session.queue(json!({"epoch": session.epoch, "bulk": reply}));
            } else {
                let observed = message.get("observed").and_then(Value::as_str).unwrap_or_default();
                self.link(&session.remote).bulk.message(packet, observed);
            }
            return false;
        }
        // The desktop reads property names case-insensitively, so a guest could spoof the fields
        // added below with another spelling.
        const OWNED: [&str; 5] = ["fromId", "actor", "origin", "type", "epoch"];
        let spoofed =
            |key: &String| OWNED.iter().any(|name| key.eq_ignore_ascii_case(name) && key != name);
        if self.host && message.keys().any(spoofed) {
            return false;
        }
        let kind = message.get("type").and_then(Value::as_str).unwrap_or_default().to_owned();
        if kind == "rename" {
            // 1.0 hosts drop this message, so there the new name waits for the next join.
            let name = sanitize::name(message.get("name").and_then(Value::as_str));
            if self.host && !name.is_empty() && *session.name.borrow() != name {
                session.name.replace(name);
                self.roster();
            }
            return false;
        }
        if kind == "reaction" {
            let emoji = message.get("emoji").and_then(Value::as_str).unwrap_or_default();
            let known = sanitize::REACTIONS.contains(&emoji);
            if !known || !self.s.borrow_mut().reactions.allow(&session.remote, now_ms()) {
                return false;
            }
        }
        let epoch = {
            let s = self.s.borrow();
            let refused = (s.host_only && CONTROLS.contains(&kind.as_str()))
                || (s.timeline_only && kind == "url_load");
            if self.host && refused {
                return false;
            }
            s.epoch.clone()
        };
        message.insert("epoch".into(), epoch.into());
        if is_present(message.get("type")) {
            message.insert("fromId".into(), session.remote.clone().into());
            if self.host {
                message.insert("origin".into(), "guest".into());
                message.insert("actor".into(), session.remote.clone().into());
            }
        }
        self.emit("message", Value::Object(message));
        false
    }

    async fn listen(self: &Rc<Self>, endpoint: &Endpoint) {
        let in_flight = Rc::new(());
        while let Some(incoming) = endpoint.accept().await {
            // Connections count until they end, so strangers cannot pile up handshakes.
            if Rc::strong_count(&in_flight) > self.capacity + 4 || self.is_offline() {
                incoming.refuse();
                continue;
            }
            let (this, slot) = (self.clone(), in_flight.clone());
            spawn_local(async move {
                let _slot = slot;
                let Ok(accepting) = incoming.accept() else {
                    return;
                };
                if let Ok(Ok(conn)) = timeout(Duration::from_secs(10), accepting).await {
                    let _ = this.serve(conn).await;
                }
            });
        }
    }

    async fn dial(&self, endpoint: &Endpoint, address: EndpointAddr) {
        let mut attempts = 0;
        loop {
            let (pinned, expired) = {
                let s = self.s.borrow();
                (s.pinned, now_ms() >= s.expires)
            };
            if !pinned && expired {
                return self.fatal("Invite expired. Ask for a new code.");
            }
            let served = if self.is_offline() {
                Err(Fail::Network)
            } else {
                self.dial_once(endpoint, address.clone(), pinned).await
            };
            if self.s.borrow().kicked {
                self.emit("kicked", json!(""));
                self.ended.notify_one();
                return;
            }
            if served.is_err() && !self.s.borrow().pinned {
                attempts += 1;
                if attempts >= 3 {
                    return self.fatal("Could not join. Check the invite and relay settings.");
                }
            }
            sleep(Duration::from_millis(5000.min(750 * (attempts + 1)))).await;
        }
    }

    /// A guest that was offline while it was removed learns about it from how it is turned away.
    fn check_removed(&self, reason: Option<&ConnectionError>) {
        if let Some(ConnectionError::ApplicationClosed(close)) = reason {
            if close.error_code == VarInt::from_u32(REMOVED) {
                self.s.borrow_mut().kicked = true;
            }
        }
    }

    async fn dial_once(&self, endpoint: &Endpoint, address: EndpointAddr, known: bool) -> Res<()> {
        let connect = endpoint.connect(address, ALPN);
        // After a drop, a fresh try beats waiting out the back-off of one that began offline.
        let limit = Duration::from_secs(if known { 8 } else { 45 });
        let conn = match timeout(limit, connect).await.map_err(|_| Fail::Network)? {
            Ok(conn) => conn,
            Err(error) => {
                let reason = match &error {
                    ConnectError::Connection { source, .. } => Some(source),
                    ConnectError::Connecting {
                        source: ConnectingError::ConnectionError { source, .. },
                        ..
                    } => Some(source),
                    _ => None,
                };
                self.check_removed(reason);
                return Err(Fail::Network);
            }
        };
        self.serve(conn).await
    }

    // --- Commands -------------------------------------------------------------------------

    pub fn command(&self, cmd: &Value) {
        let op = cmd["op"].as_str().unwrap_or_default();
        match op {
            "accept" | "decline" => {
                let decision = {
                    let mut s = self.s.borrow_mut();
                    let wanted = cmd["peerId"].as_str().filter(|id| !id.is_empty());
                    s.pending
                        .first_mut()
                        .filter(|(id, _)| wanted.is_none_or(|w| w == id.as_str()))
                        .and_then(|(_, p)| p.decision.take())
                };
                if let Some(decision) = decision {
                    let _ = decision.send(op == "accept");
                }
            }
            "send" => self.send(cmd),
            "transfer" => self.transfer(cmd),
            "name" => self.rename(cmd["name"].as_str()),
            "drop" => {
                let only = cmd["peerId"].as_str().filter(|id| !id.is_empty());
                for session in self.sessions() {
                    if only.is_none_or(|id| id == session.remote) {
                        session.close();
                    }
                }
            }
            #[cfg(feature = "test-hooks")]
            "testBlock" | "testStall" => self.simulate_outage(cmd, op == "testBlock"),
            _ if self.host => self.host_command(op, cmd),
            _ => {}
        }
    }

    fn rename(&self, text: Option<&str>) {
        let name = sanitize::name(text);
        if name.is_empty() || *self.name.borrow() == name {
            return;
        }
        self.name.replace(name.clone());
        self.roster();
        if !self.host {
            for session in self.sessions() {
                session.queue(json!({"epoch": session.epoch, "type": "rename", "name": name}));
            }
        }
    }

    fn send(&self, cmd: &Value) {
        let Some(value) = cmd["value"].as_object() else {
            return;
        };
        {
            let s = self.s.borrow();
            if s.epoch.is_empty() || value.get("epoch").and_then(Value::as_str) != Some(&s.epoch) {
                return;
            }
        }
        let to = cmd["to"].as_str().filter(|id| !id.is_empty());
        for session in self.sessions() {
            if to.is_none_or(|id| id == session.remote) {
                let mut value = value.clone();
                value.insert("epoch".into(), session.epoch.clone().into());
                session.queue(Value::Object(value));
            }
        }
    }

    fn host_command(&self, op: &str, cmd: &Value) {
        let flag = |name: &str| cmd.get(name).and_then(Value::as_bool);
        match op {
            "quiesce" => {
                let links: Vec<_> = self.s.borrow().links.values().cloned().collect();
                self.spawn(|this| {
                    async move {
                        for link in &links {
                            link.bulk.drain().await;
                        }
                        this.emit("quiesced", json!(""));
                    }
                    .boxed_local()
                });
            }
            "kick" => self.kick(cmd["peerId"].as_str().unwrap_or_default()),
            "permissions" | "timelineOnly" => {
                {
                    let mut s = self.s.borrow_mut();
                    if op == "permissions" {
                        s.host_only = flag("hostOnly") == Some(true);
                    }
                    if op == "timelineOnly" || flag("timelineOnly").is_some() {
                        s.timeline_only = flag("timelineOnly") == Some(true);
                    }
                }
                self.roster();
            }
            "security" => {
                {
                    let gate = &mut self.s.borrow_mut().gate;
                    gate.room_locked = flag("roomLocked").unwrap_or(gate.room_locked);
                    gate.knock_to_join = flag("knockToJoin").unwrap_or(gate.knock_to_join);
                }
                self.emit_security();
                self.roster();
            }
            "rotateCode" => {
                if self.s.borrow().short_code.is_empty() {
                    return;
                }
                {
                    let mut s = self.s.borrow_mut();
                    s.secret = rand::random::<[u8; 32]>().to_vec();
                    s.short_code = code::generate();
                }
                self.share_invite();
                if !self.local {
                    self.publish_code();
                }
                self.emit_security();
            }
            "playlist" => {
                if let Some(list) = sanitize::playlist(&cmd["value"]) {
                    self.s.borrow_mut().playlist = Some(list.clone());
                    self.broadcast("playlist", &list);
                }
            }
            "roomUrl" if !self.s.borrow().timeline_only => {
                let url = sanitize::room_url(&cmd["value"]);
                if url.is_some() || cmd["value"].is_null() {
                    self.s.borrow_mut().room_url = url.clone();
                    self.broadcast("roomUrl", &url.unwrap_or(Value::Null));
                }
            }
            "renewInvite" if !self.s.borrow().short_code.is_empty() => {
                self.share_invite();
            }
            "stats" => {
                if let Some(stats) = cmd["stats"].as_object() {
                    self.s.borrow_mut().stats = stats.clone();
                }
                self.roster();
            }
            _ => {}
        }
    }

    fn kick(&self, id: &str) {
        if !is_hex(id, 64) || id == self.s.borrow().room {
            return;
        }
        // Block first: the guest may have dropped out just before the kick and be on its way back.
        let (session, link, decision) = {
            let mut s = self.s.borrow_mut();
            s.removed.insert(id.to_owned());
            s.approved.remove(id);
            let decision = s.pending.get_mut(id).and_then(|p| p.decision.take());
            (s.sessions.get(id).cloned(), s.links.get(id).cloned(), decision)
        };
        if let Some(decision) = decision {
            let _ = decision.send(false);
        }
        if let Some(link) = &link {
            link.bulk.cancel();
        }
        let Some(session) = session else {
            self.s.borrow_mut().links.remove(id);
            return;
        };
        session.queue(json!({"epoch": session.epoch, "kicked": true}));
        spawn_local(async move {
            sleep(Duration::from_millis(80)).await;
            session.conn.close(VarInt::from_u32(REMOVED), b"");
        });
    }

    /// Emits the roster on a slow beat, so guests see each other's status change.
    pub async fn beat(&self) {
        loop {
            sleep(Duration::from_millis(1500)).await;
            if !self.s.borrow().sessions.is_empty() {
                self.roster();
            }
        }
    }

    /// Leaves the room and gives everything back, telling the other side right away.
    pub async fn shut_down(&self) {
        let (links, publisher) = {
            let mut s = self.s.borrow_mut();
            (std::mem::take(&mut s.links), s.publisher.take())
        };
        drop(publisher);
        for link in links.values() {
            link.bulk.disconnected();
        }
        for session in self.sessions() {
            session.close();
        }
        if let Some(task) = self.router_task.take() {
            task.abort();
        }
        // Kept until the end of this function: its task takes the port back.
        let mapper = self.mapper.take();
        if let Some(mapper) = &mapper {
            mapper.deactivate();
        }
        if let Some(endpoint) = self.endpoint.get() {
            let _ = timeout(Duration::from_secs(3), endpoint.close()).await;
        }
    }

    // --- Fault injection ------------------------------------------------------------------

    #[cfg(not(feature = "test-hooks"))]
    fn is_offline(&self) -> bool {
        false
    }

    #[cfg(feature = "test-hooks")]
    fn is_offline(&self) -> bool {
        self.blocked_until.get().is_some_and(|t| Instant::now() < t)
    }

    /// `testBlock` cuts every connection and refuses new ones for a while. `testStall` keeps them
    /// open but silent, as a network that drops packets does.
    #[cfg(feature = "test-hooks")]
    fn simulate_outage(&self, cmd: &Value, cut: bool) {
        let until = Instant::now() + Duration::from_millis(cmd["ms"].as_u64().unwrap_or(0));
        if cut {
            self.blocked_until.set(Some(until));
            for session in self.sessions() {
                session.close();
            }
        } else {
            self.stalled_until.set(Some(until));
        }
    }

    #[cfg(feature = "test-hooks")]
    async fn wait_stall(room: &Weak<Self>) {
        if let Some(until) = room.upgrade().and_then(|r| r.stalled_until.get()) {
            tokio::time::sleep_until(until).await;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_room_proof_matches_version_1_0() {
        let golden: Value = serde_json::from_str(include_str!("../tests/golden.json")).unwrap();
        let text = |name: &str| golden["proof"][name].as_str().unwrap();
        let key = hex::decode(text("key")).unwrap();
        let room = text("room");
        let mac = proof(&key, room, [room, text("guest"), text("challenge"), text("epoch")]);
        assert_eq!(hex::encode(mac.finalize().into_bytes()), text("mac"));
    }
}
