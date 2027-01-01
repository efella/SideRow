//! File transfers with one guest (`siderow/files/1`).
//!
//! Movies never travel over the room connection. Each attempt opens its own endpoint that has no
//! relay at all, and only a yes from both people can replace it with one that does. The receiver
//! asks for one verified 4 MiB chunk at a time, so an interrupted transfer continues where it was.
//!
//! Everything here runs on the engine thread. Hashing and file access run on blocking threads.

use std::{
    cell::{Cell, RefCell},
    collections::{HashMap, HashSet},
    path::{Path, PathBuf},
    rc::Rc,
    sync::{
        atomic::{AtomicU64, Ordering::Relaxed},
        Arc,
    },
    time::Duration,
};

use futures_util::FutureExt;
use iroh::{
    endpoint::{
        default_relay_mode, presets, Connection, PortmapperConfig, RecvStream, SendStream, VarInt,
    },
    Endpoint, EndpointAddr, EndpointId, RelayMode, RelayUrl,
};
use serde::Deserialize;
use serde_json::{json, Map, Value};
use tokio::{
    sync::{oneshot, Mutex},
    task::{spawn_blocking, spawn_local, AbortHandle},
    time::{sleep, timeout, Instant},
};
use tokio_util::sync::CancellationToken;

use crate::{
    code::is_hex,
    disk::sha_hex,
    error::{valid, Fail, Problem, Res, BAD_METADATA},
    index::Index,
    limits::{Limiter, Scheduler, SpeedMeter},
    names::{self, PlanOptions},
    offer::{NextFile, SharedFuture, SharedOffer},
    paths::{self, Route},
    preview::Preview,
    season::{self, Episode, SeasonItem, SeasonManifest, MAX_EPISODES, MAX_TOTAL},
    storage::{self, Created, FileEntry, Manifest, Reuse, Stop, Store, StoreOptions},
};

const ALPN: &[u8] = b"siderow/files/1";
const SLICE: usize = 65_536;
const MIB: usize = 1024 * 1024;
const GIB: u64 = 1024 * 1024 * 1024;
const REPLY: Duration = Duration::from_secs(20);
const CONNECT: Duration = Duration::from_secs(12);
/// How long a direct connection may take before asking about the relay.
const DIRECT_GRACE: Duration = Duration::from_millis(2750);
/// A source file that can't be read gets one more try after this.
const READ_AGAIN: Duration = Duration::from_millis(500);
/// How often a receiver says what it has, and in how many pieces at most. That keeps the message
/// under 1 KiB.
const HAVE_EVERY: Duration = Duration::from_secs(1);
const MAX_RANGES: usize = 24;

/// Settings and limits shared by every transfer in the room.
pub struct Shared {
    pub local: Cell<bool>,
    pub relay: RefCell<String>,
    pub auto_relay: Cell<bool>,
    pub limiter: Limiter,
    pub scheduler: Scheduler,
}

pub type Emit = Rc<dyn Fn(&'static str, Value)>;
pub type Control = Box<dyn Fn(Value)>;

/// A prepared offer: what is being sent, and from where.
#[derive(Debug, Clone, Default)]
pub struct Plan {
    id: String,
    name: String,
    manifest: Vec<u8>,
    files: Vec<FileEntry>,
    paths: Vec<PathBuf>,
    subs: usize,
    size: u64,
    video_size: u64,
    episodes: Vec<Episode>,
    start: usize,
    up_next: Option<String>,
}

#[derive(Debug, Clone, Default, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct OfferCommand {
    pub paths: Option<Vec<PathBuf>>,
    pub names: Option<Vec<String>>,
    pub season: Option<Vec<SeasonItem>>,
    pub start: Option<usize>,
    pub up_next: Option<String>,
    pub local: Option<String>,
    pub sub_only: Option<bool>,
}

#[derive(Default)]
struct Job {
    sender: bool,
    sub_only: bool,
    /// The host will not hold this offer across a disconnect.
    transient: bool,
    shared: Option<Rc<SharedOffer>>,
    items: Vec<SeasonItem>,
    /// Attempts run one after another: the next waits until the last has closed its files.
    turn: Mutex<()>,
    meter: SpeedMeter,
    reported: Cell<Option<Instant>>,
    pending: RefCell<Option<(usize, oneshot::Sender<PathBuf>)>>,
    have: Have,
    s: RefCell<JobState>,
}

/// What a receiver with Early Start has told the sender about the parts it has.
#[derive(Default)]
struct Have {
    next: RefCell<Option<Value>>,
    last: RefCell<Value>,
    timer: Cell<bool>,
}

#[derive(Default)]
struct JobState {
    id: String,
    name: String,
    state: &'static str,
    route: &'static str,
    plan: Option<Rc<Plan>>,
    files: Vec<FileEntry>,
    paths: Vec<PathBuf>,
    episodes: Vec<Episode>,
    count: usize,
    start: usize,
    subs: usize,
    offer_size: u64,
    total: u64,
    /// How far episode sizes differ from the listing once their subtitles are embedded.
    adjustment: i64,
    done: u64,
    in_flight: u64,
    current: Option<usize>,
    episode_percent: u64,
    cursor: usize,
    prepared: Option<SharedFuture<NextFile>>,
    completed: HashMap<usize, (FileEntry, Vec<PathBuf>)>,
    include: bool,
    threshold: u64,
    directory: Option<PathBuf>,
    /// Unfinished files on the receiver's disk. Stopping leaves them there.
    parts: Vec<PathBuf>,
    /// The receiver has said what it has, so the app shows that.
    shown_ranges: bool,
    observed: String,
    paused: bool,
    /// Resume was pressed here since the last drop. A "paused" the partner sent before hearing of it
    /// is out of date.
    resumed: bool,
    accepted: bool,
    refreshed: bool,
    /// Direct took too long, so relay consent is being asked for.
    blocked: bool,
    allowed: bool,
    other_allowed: bool,
    attempt: Option<Rc<Attempt>>,
    preview: Option<Rc<Preview>>,
    retry: Option<AbortHandle>,
    grace: Option<AbortHandle>,
}

fn cancel_timer(timer: &mut Option<AbortHandle>) {
    if let Some(timer) = timer.take() {
        timer.abort();
    }
}

struct Attempt {
    token: String,
    relay: bool,
    cancel: CancellationToken,
    stop: Stop,
    connected: Cell<bool>,
    started: Cell<bool>,
    conn: RefCell<Option<Connection>>,
    endpoint: RefCell<Option<Endpoint>>,
    remote: RefCell<Option<oneshot::Sender<Value>>>,
}

impl Attempt {
    fn new(token: String, relay: bool) -> Rc<Self> {
        Rc::new(Self {
            token,
            relay,
            cancel: CancellationToken::new(),
            stop: Stop::default(),
            connected: Cell::default(),
            started: Cell::default(),
            conn: RefCell::default(),
            endpoint: RefCell::default(),
            remote: RefCell::default(),
        })
    }

    fn cancelled(&self) -> bool {
        self.cancel.is_cancelled()
    }

    fn alive(&self) -> Res<()> {
        self.stop.check()
    }

    fn stop(&self) {
        self.stop.set();
        self.cancel.cancel();
        self.remote.take();
        if let Some(conn) = self.conn.take() {
            conn.close(VarInt::from_u32(0), b"");
        }
        if let Some(endpoint) = self.endpoint.take() {
            spawn_local(async move { endpoint.close().await });
        }
    }

    /// Runs a network step until it finishes, fails or the attempt is stopped.
    async fn net<T, E>(&self, step: impl std::future::Future<Output = Result<T, E>>) -> Res<T> {
        tokio::select! {
            biased;
            _ = self.cancel.cancelled() => Err(Fail::Network),
            result = step => result.map_err(|_| Fail::Network),
        }
    }

    async fn timed<T, E>(
        &self,
        limit: Duration,
        step: impl std::future::Future<Output = Result<T, E>>,
    ) -> Res<T> {
        match timeout(limit, self.net(step)).await {
            Ok(result) => result,
            Err(_) => Err(Fail::Network),
        }
    }
}

impl Drop for Attempt {
    fn drop(&mut self) {
        // Stops any hashing still running on a blocking thread when the room goes away.
        self.stop.set();
    }
}

async fn send_block(a: &Attempt, send: &mut SendStream, data: &[u8]) -> Res<()> {
    a.net(send.write_all(&(data.len() as u32).to_be_bytes())).await?;
    a.net(send.write_all(data)).await
}

async fn receive_block(a: &Attempt, recv: &mut RecvStream, max: usize) -> Res<Vec<u8>> {
    let mut head = [0u8; 4];
    a.net(recv.read_exact(&mut head)).await?;
    let len = u32::from_be_bytes(head) as usize;
    valid(len > 0 && len <= max)?;
    let mut data = Vec::new();
    // Grow with what arrives, so a claimed size alone cannot reserve memory.
    while data.len() < len {
        let at = data.len();
        data.resize(len.min(at + SLICE), 0);
        a.net(recv.read_exact(&mut data[at..])).await?;
    }
    Ok(data)
}

fn parse<T: serde::de::DeserializeOwned>(raw: &[u8]) -> Res<T> {
    serde_json::from_slice(raw).map_err(|_| BAD_METADATA)
}

async fn on_disk<T: Send + 'static>(work: impl FnOnce() -> Res<T> + Send + 'static) -> Res<T> {
    spawn_blocking(work).await.map_err(|_| Fail::Network)?
}

fn text(path: &Path) -> String {
    path.to_string_lossy().into_owned()
}

fn texts(paths: &[PathBuf]) -> Vec<String> {
    paths.iter().map(|p| text(p)).collect()
}

fn created_json(created: &[Created]) -> Value {
    created.iter().map(|c| json!({"path": text(&c.path), "hash": c.hash, "size": c.size})).collect()
}

fn percent(value: Option<&Value>) -> Option<u64> {
    value.and_then(Value::as_u64).filter(|n| (1..100).contains(n))
}

/// Where to dial the other side. Its addresses are data from a peer, so everything is checked.
fn pinned_address(address: &Value, with_relay: bool, custom_relay: &str) -> Res<EndpointAddr> {
    let id = address["id"].as_str().filter(|s| is_hex(s, 64)).ok_or(BAD_METADATA)?;
    let id: EndpointId = id.parse().map_err(|_| BAD_METADATA)?;
    let addrs = address["addrs"].as_array().ok_or(BAD_METADATA)?;
    valid(addrs.len() <= 24)?;
    let mut target = EndpointAddr::new(id);
    for addr in addrs {
        let addr = addr.as_str().filter(|s| s.len() <= 100).ok_or(BAD_METADATA)?;
        if let Ok(addr) = addr.parse() {
            target = target.with_ip_addr(addr);
        }
    }
    if let Some(hint) = address["hint"].as_str().filter(|_| with_relay) {
        let url = if custom_relay.is_empty() { hint } else { custom_relay };
        if let Ok(url) = url.parse::<RelayUrl>() {
            if !custom_relay.is_empty() || default_relay_mode().relay_map().contains(&url) {
                target = target.with_relay_url(url);
            }
        }
    }
    Ok(target)
}

/// First `1.2.3.4:5` in a string, as the other side may decorate the address.
fn observed_ipv4(text: &str) -> Option<std::net::SocketAddrV4> {
    text.split(|c: char| !(c.is_ascii_digit() || c == '.' || c == ':'))
        .find_map(|part| part.parse().ok())
}

/// Keeps at most `MAX_RANGES`: the first, then the longest. The ranges are already joined.
fn shorten(mut ranges: Vec<(u64, u64)>) -> Vec<(u64, u64)> {
    if ranges.len() > MAX_RANGES {
        ranges[1..].sort_by_key(|(start, end)| std::cmp::Reverse(end - start));
        ranges.truncate(MAX_RANGES);
        ranges.sort_unstable();
    }
    ranges
}

fn cancel_reason(error: &Fail) -> Value {
    match error {
        Fail::Source { problem, file } => json!({"reason": problem.as_str(), "file": file}),
        _ => Value::Null,
    }
}

pub struct Bulk {
    peer: String,
    shared: Rc<Shared>,
    emit: Emit,
    control: Control,
    online: Cell<bool>,
    job: RefCell<Option<Rc<Job>>>,
    /// Early Start servers for season episodes. They outlive the episode's download.
    readers: RefCell<HashMap<(String, usize), Rc<Preview>>>,
    finished: RefCell<Option<(String, Rc<Preview>)>>,
}

impl Bulk {
    pub fn new(peer: String, shared: Rc<Shared>, emit: Emit, control: Control) -> Rc<Self> {
        Rc::new(Self {
            peer,
            shared,
            emit,
            control,
            online: Cell::default(),
            job: RefCell::default(),
            readers: RefCell::default(),
            finished: RefCell::default(),
        })
    }

    fn job(&self) -> Option<Rc<Job>> {
        self.job.borrow().clone()
    }

    fn is_current(&self, j: &Rc<Job>) -> bool {
        self.job.borrow().as_ref().is_some_and(|job| Rc::ptr_eq(job, j))
    }

    pub fn busy(&self) -> bool {
        self.job.borrow().is_some()
    }

    fn signal(&self, id: &str, kind: &str, extra: Value) {
        if !self.online.get() {
            return;
        }
        let mut packet = Map::new();
        packet.insert("kind".into(), kind.into());
        packet.insert("id".into(), id.into());
        if let Value::Object(extra) = extra {
            packet.extend(extra);
        }
        (self.control)(Value::Object(packet));
    }

    fn signal_job(&self, j: &Job, kind: &str, extra: Value) {
        let id = j.s.borrow().id.clone();
        self.signal(&id, kind, extra);
    }

    fn report(&self, j: &Rc<Job>, state: &'static str, detail: &str) {
        self.report_with(j, state, detail, Value::Null);
    }

    fn report_with(&self, j: &Rc<Job>, state: &'static str, detail: &str, extra: Value) {
        if !self.is_current(j) {
            return;
        }
        let event = {
            let mut s = j.s.borrow_mut();
            s.state = state;
            let live = s.attempt.as_ref().filter(|a| a.started.get() && !a.cancelled());
            let route = live.and_then(|a| a.conn.borrow().as_ref().map(paths::route_of));
            if let Some(route) = route.filter(|r| *r != Route::Connecting) {
                s.route = route.as_str();
            }
            let speed = j.meter.update(state == "moving", s.done.max(s.in_flight));
            let can_relay =
                s.blocked && !s.allowed && !s.paused && state != "idle" && !self.shared.local.get();
            let mut event = json!({
                "state": state, "detail": detail, "id": s.id, "sender": j.sender, "title": s.name,
                "subs": s.subs, "total": s.total, "done": s.done, "speed": speed,
                "canRelay": can_relay, "route": s.route, "threshold": s.threshold,
                "count": s.count, "current": s.current.map_or(-1, |c| c as i64),
                "episodePercent": s.episode_percent, "subOnly": j.sub_only,
                "fromPeerId": self.peer,
            });
            if let (Value::Object(event), Value::Object(extra)) = (&mut event, extra) {
                event.extend(extra);
            }
            event
        };
        (self.emit)("transfer", event);
    }

    /// Reports the job as moving, or paused if it has been.
    fn report_progress(&self, j: &Rc<Job>) {
        let paused = j.s.borrow().paused;
        self.report(j, if paused { "paused" } else { "moving" }, "");
    }

    fn clear(&self, j: &Rc<Job>, message: &str) {
        self.clear_with(j, message, Value::Null);
    }

    fn clear_with(&self, j: &Rc<Job>, message: &str, mut extra: Value) {
        if !self.is_current(j) {
            return;
        }
        j.pending.take();
        self.shared.scheduler.leave(&self.peer);
        let (attempt, preview, reader) = {
            let mut s = j.s.borrow_mut();
            cancel_timer(&mut s.retry);
            cancel_timer(&mut s.grace);
            let reader = s.current.filter(|_| s.count > 0).map(|c| (s.id.clone(), c));
            (s.attempt.take(), s.preview.take(), reader)
        };
        if let Some(preview) = preview {
            preview.close();
        }
        if let Some(reader) = reader.and_then(|key| self.readers.borrow_mut().remove(&key)) {
            reader.close();
        }
        if let Some(attempt) = attempt {
            attempt.stop();
        }
        self.forget_ranges(j);
        let parts = std::mem::take(&mut j.s.borrow_mut().parts);
        if !parts.is_empty() && !j.sub_only {
            if extra.is_null() {
                extra = json!({});
            }
            extra["partials"] = json!(texts(&parts));
        }
        self.report_with(j, "idle", message, extra);
        self.job.take();
    }

    fn fail(&self, j: &Rc<Job>, error: &Fail) {
        if self.is_current(j) {
            let reason = cancel_reason(error);
            self.signal_job(j, "cancel", reason.clone());
            self.clear_with(j, &error.user_text(), reason);
        }
    }

    // --- What the receiver has ------------------------------------------------------------

    /// Tells the sender which parts of the video are here, at most once a second. 1.1 ignores it.
    fn share_ranges(self: &Rc<Self>, j: &Rc<Job>, index: Option<usize>, info: &Value) {
        let Ok(ranges) = serde_json::from_value::<Vec<(u64, u64)>>(info["ranges"].clone()) else {
            return;
        };
        let mut packet = json!({"size": info["size"], "ranges": shorten(ranges)});
        if let Some(index) = index {
            packet["index"] = json!(index);
        }
        let other = |v: &Value| v["index"] != packet["index"];
        // The last word on an episode must not be lost when the next one starts.
        let waiting = j.have.next.borrow().as_ref().is_some_and(other);
        if waiting {
            self.send_ranges(j);
        }
        if *j.have.last.borrow() == packet {
            return;
        }
        j.have.next.replace(Some(packet));
        if j.have.timer.replace(true) {
            return;
        }
        self.send_ranges(j);
        let (this, job) = (Rc::downgrade(self), Rc::downgrade(j));
        spawn_local(async move {
            loop {
                sleep(HAVE_EVERY).await;
                let (Some(this), Some(job)) = (this.upgrade(), job.upgrade()) else { return };
                if !this.is_current(&job) || !this.send_ranges(&job) {
                    job.have.timer.set(false);
                    return;
                }
            }
        });
    }

    fn send_ranges(&self, j: &Job) -> bool {
        let Some(packet) = j.have.next.take().filter(|_| self.online.get()) else {
            return false;
        };
        self.signal_job(j, "have", packet.clone());
        j.have.last.replace(packet);
        true
    }

    /// Checks what the receiver says it has, and passes it on to the app.
    fn show_ranges(&self, j: &Job, msg: &Value) {
        let event = {
            let mut s = j.s.borrow_mut();
            let offset = match msg.get("index") {
                None if s.count == 0 => Some(0),
                Some(n) => n.as_u64().and_then(|n| s.episodes.get(n as usize)).map(|e| e.offset),
                None => None,
            };
            let Some(file) = offset.and_then(|f| s.files.get(f)).cloned() else { return };
            let ranges = serde_json::from_value::<Vec<(u64, u64)>>(msg["ranges"].clone());
            let Ok(ranges) = ranges else { return };
            let mut from = 0;
            let sound = ranges.len() <= MAX_RANGES
                && msg["size"] == file.size
                && ranges.iter().all(|(start, end)| {
                    let ok = *start >= from && start < end && *end <= file.size;
                    from = *end;
                    ok
                });
            if !sound || file.hash.is_none() {
                return;
            }
            s.shown_ranges = true;
            json!({"peerId": self.peer, "hash": file.hash().to_uppercase(), "size": file.size,
                "ranges": ranges})
        };
        (self.emit)("ranges", event);
    }

    fn forget_ranges(&self, j: &Job) {
        if std::mem::take(&mut j.s.borrow_mut().shown_ranges) {
            (self.emit)("ranges", json!({"peerId": self.peer}));
        }
    }

    // --- Offering -------------------------------------------------------------------------

    fn announce(&self, j: &Rc<Job>) {
        if !self.is_current(j) || !self.online.get() {
            return;
        }
        let offer = {
            let s = j.s.borrow();
            let Some(plan) = &s.plan else { return };
            let shared = j.shared.as_ref();
            let mut offer = json!({
                "transient": j.sub_only || shared.is_some_and(|o| o.group || o.temporary),
                "subOnly": j.sub_only, "name": s.name, "total": plan.size, "subs": s.subs,
                "paused": s.paused,
            });
            if s.count > 0 {
                offer["count"] = s.count.into();
                offer["start"] = s.start.into();
            }
            offer
        };
        self.signal_job(j, "offer", offer);
        let detail = if j.sub_only {
            "Sharing subtitle…"
        } else {
            "Waiting for your partner to choose a folder."
        };
        self.report(j, "offered", detail);
    }

    /// Hashes the selected files on a blocking thread while reporting how far it has got.
    async fn prepare<T: Send + 'static>(
        self: Rc<Self>,
        j: Rc<Job>,
        work: impl FnOnce(storage::Progress) -> Res<T> + Send + 'static,
    ) -> Res<T> {
        struct StopOnDrop(Stop);
        impl Drop for StopOnDrop {
            fn drop(&mut self) {
                self.0.set();
            }
        }
        let stop = StopOnDrop(Stop::default());
        let progress = Arc::new((AtomicU64::new(0), AtomicU64::new(1)));
        let mut task = spawn_blocking({
            let (stop, progress) = (stop.0.clone(), progress.clone());
            move || {
                work(&|done, size| {
                    progress.0.store(done, Relaxed);
                    progress.1.store(size.max(1), Relaxed);
                    stop.check()
                })
            }
        });
        let mut last = Instant::now();
        loop {
            tokio::select! {
                result = &mut task => return result.map_err(|_| Fail::Network)?,
                _ = sleep(Duration::from_millis(100)) => {
                    if !self.is_current(&j) && j.shared.as_ref().is_none_or(|o| o.is_empty()) {
                        return Err(Fail::Network);
                    }
                    if last.elapsed() > Duration::from_millis(400) {
                        last = Instant::now();
                        let done = progress.0.load(Relaxed) as u128 * 100;
                        let done = done / progress.1.load(Relaxed) as u128;
                        // Between episodes the room is already moving other data.
                        if j.s.borrow().state == "preparing" {
                            self.report(&j, "preparing", &format!("Preparing files… {done}%"));
                        }
                    }
                }
            }
        }
    }

    async fn make_plan(self: Rc<Self>, j: Rc<Job>, cmd: OfferCommand) -> Res<Rc<Plan>> {
        self.prepare(j, move |progress| {
            let names = cmd.names.unwrap_or_default();
            if let Some(items) = cmd.season {
                let start = cmd.start.unwrap_or(0);
                let (manifest, info, paths, bytes) =
                    season::prepare(&items, start, cmd.up_next, progress)?;
                return Ok(Plan {
                    id: sha_hex(&bytes),
                    name: info.name,
                    manifest: bytes,
                    files: info.files,
                    paths,
                    subs: info.subs,
                    size: info.size,
                    video_size: info.video_size,
                    episodes: info.episodes,
                    start,
                    up_next: manifest.up_next,
                });
            }
            let paths = cmd.paths.unwrap_or_default();
            let manifest = if cmd.sub_only == Some(true) {
                let [path] = paths.as_slice() else {
                    return Err(BAD_METADATA);
                };
                storage::prepare_subtitle(path, names.first(), progress)?
            } else {
                storage::prepare(&paths, &names, false, progress)?
            };
            let bytes = manifest.bytes();
            Ok(Plan {
                id: sha_hex(&bytes),
                name: manifest.files[0].name.clone(),
                subs: if manifest.sub_only { 1 } else { manifest.files.len() - 1 },
                size: manifest.total(),
                video_size: manifest.files[0].size,
                manifest: bytes,
                files: manifest.files,
                paths,
                ..Plan::default()
            })
        })
        .await
        .map(Rc::new)
    }

    /// Starts offering files. Does nothing if a transfer with this guest is already open.
    pub fn offer(self: &Rc<Self>, cmd: OfferCommand, shared: Option<Rc<SharedOffer>>) {
        if self.busy() || !self.online.get() || (cmd.paths.is_none() && cmd.season.is_none()) {
            return;
        }
        let sub_only = cmd.sub_only == Some(true);
        let j = Rc::new(Job {
            sender: true,
            sub_only,
            shared,
            items: cmd.season.clone().unwrap_or_default(),
            ..Job::default()
        });
        self.job.replace(Some(j.clone()));
        let detail =
            if sub_only { "Preparing subtitle…" } else { "Hashing the selected files…" };
        self.report(&j, "preparing", detail);
        let this = self.clone();
        spawn_local(async move {
            let source = cmd.local.clone().or_else(|| Some(text(cmd.paths.as_ref()?.first()?)));
            let make = this.clone().make_plan(j.clone(), cmd);
            let plan = match &j.shared {
                Some(shared) => shared.once(|| make.boxed_local()).await,
                None => make.await,
            };
            match plan {
                Ok(plan) => this.offer_ready(&j, plan, source),
                Err(error) => this.fail(&j, &error),
            }
        });
    }

    fn offer_ready(&self, j: &Rc<Job>, plan: Rc<Plan>, source: Option<String>) {
        if !self.is_current(j) {
            return;
        }
        {
            let mut s = j.s.borrow_mut();
            s.id = plan.id.clone();
            s.name = plan.name.clone();
            s.files = plan.files.clone();
            s.paths = plan.paths.clone();
            s.episodes = plan.episodes.clone();
            s.count = plan.episodes.len();
            s.start = plan.start;
            s.cursor = plan.start;
            s.subs = plan.subs;
            s.offer_size = plan.size;
            s.total = plan.size;
            s.plan = Some(plan.clone());
        }
        let first_in_group = j.shared.as_ref().is_none_or(|o| !o.announced.replace(true));
        if j.sub_only {
            self.announce(j);
        } else if !plan.episodes.is_empty() {
            self.announce(j);
            if first_in_group {
                let episodes: Vec<Value> = plan
                    .episodes
                    .iter()
                    .zip(&j.items)
                    .map(|(e, item)| {
                        let files = item.local.clone().filter(|l| !l.is_null());
                        json!({"name": e.name, "hash": e.hash, "offset": e.offset,
                            "files": files.unwrap_or_else(|| json!(texts(&item.paths)))})
                    })
                    .collect();
                let mut event = json!({"id": plan.id, "start": plan.start, "episodes": episodes});
                if let Some(up_next) = &plan.up_next {
                    event["upNext"] = json!(up_next);
                }
                (self.emit)("season", event);
            }
        } else {
            let hash = plan.files[0].hash().to_uppercase();
            (self.emit)("manifest", json!({"source": source, "hash": hash}));
            self.announce(j);
        }
    }

    // --- Connection state -----------------------------------------------------------------

    pub fn connected(&self) {
        self.online.set(true);
        if let Some(j) = self.job().filter(|j| j.sender) {
            self.announce(&j);
        }
    }

    pub fn disconnected(&self) {
        self.online.set(false);
        let Some(j) = self.job() else { return };
        if j.transient {
            self.clear(&j, "Disconnected. Ask the host to offer the file again.");
            return;
        }
        self.shared.scheduler.leave(&self.peer);
        j.have.last.take();
        let attempt = {
            let mut s = j.s.borrow_mut();
            cancel_timer(&mut s.retry);
            cancel_timer(&mut s.grace);
            s.refreshed = false;
            s.resumed = false;
            s.route = "";
            s.blocked = false;
            s.allowed = false;
            s.other_allowed = false;
            s.accepted = false;
            s.attempt.take()
        };
        if let Some(attempt) = attempt {
            attempt.stop();
        }
        self.report(&j, "waiting", "Connection lost. Verified chunks are saved.");
    }

    fn relay_allowed(&self, j: &Job) -> bool {
        let s = j.s.borrow();
        !self.shared.local.get() && s.allowed && s.other_allowed
    }

    /// Keeps dialing directly behind the prompt. Only a yes from both sides brings in the relay.
    fn probe(self: &Rc<Self>, j: &Rc<Job>, a: &Attempt) {
        if a.started.get() || a.relay || a.cancelled() || self.shared.local.get() {
            return;
        }
        let mut s = j.s.borrow_mut();
        if s.grace.is_some() || s.blocked {
            return;
        }
        let (this, job) = (self.clone(), j.clone());
        let timer = spawn_local(async move {
            sleep(DIRECT_GRACE).await;
            {
                let mut s = job.s.borrow_mut();
                s.grace = None;
                let connected = s.attempt.as_ref().is_some_and(|a| a.connected.get());
                if !this.is_current(&job) || !this.online.get() || connected {
                    return;
                }
                s.blocked = true;
            }
            this.gate(&job);
        });
        s.grace = Some(timer.abort_handle());
    }

    fn gate(self: &Rc<Self>, j: &Rc<Job>) {
        let (paused, allowed) = {
            let s = j.s.borrow();
            (s.paused, s.allowed)
        };
        if paused {
            return;
        }
        if self.shared.auto_relay.get() && !allowed {
            self.approve(j);
        } else if allowed {
            self.report(j, "waiting", "Waiting for partner approval…");
        } else {
            self.report(j, "waiting", "Trying a direct connection…");
        }
    }

    fn approve(self: &Rc<Self>, j: &Rc<Job>) {
        {
            let mut s = j.s.borrow_mut();
            if !self.online.get() || !s.blocked || s.allowed || self.shared.local.get() {
                return;
            }
            s.allowed = true;
        }
        self.signal_job(j, "consent", Value::Null);
        let both = self.relay_allowed(j);
        if j.sender && both {
            self.start_sender(j);
        } else if both {
            self.report(j, "waiting", "Connecting…");
        } else {
            self.report(j, "waiting", "Waiting for partner approval…");
        }
    }

    fn path_ready(&self, j: &Rc<Job>, a: &Attempt) -> Res<()> {
        a.alive()?;
        a.connected.set(true);
        let (was_blocked, paused) = {
            let mut s = j.s.borrow_mut();
            cancel_timer(&mut s.grace);
            (std::mem::take(&mut s.blocked), s.paused)
        };
        if was_blocked {
            let state = if paused { "paused" } else { "connecting" };
            self.report(j, state, "Connected. Checking transfer…");
        }
        Ok(())
    }

    fn retry(self: &Rc<Self>, j: &Rc<Job>, a: &Rc<Attempt>) {
        let is_live = |s: &JobState| s.attempt.as_ref().is_some_and(|x| Rc::ptr_eq(x, a));
        if !self.is_current(j) || !is_live(&j.s.borrow()) || !self.online.get() {
            return;
        }
        self.probe(j, a);
        a.stop();
        self.shared.scheduler.leave(&self.peer);
        let (paused, blocked, allowed) = {
            let mut s = j.s.borrow_mut();
            s.attempt = None;
            s.route = "";
            (s.paused, s.blocked, s.allowed)
        };
        let detail = if allowed && !self.relay_allowed(j) {
            "Waiting for partner approval…"
        } else {
            "Connection interrupted. Resuming verified chunks…"
        };
        self.report(j, if paused { "paused" } else { "waiting" }, detail);
        if j.sender && !paused {
            let (this, job) = (self.clone(), j.clone());
            let wait = Duration::from_millis(if blocked { 10_000 } else { 1500 });
            let timer = spawn_local(async move {
                sleep(wait).await;
                job.s.borrow_mut().retry = None;
                this.start_sender(&job);
            });
            let mut s = j.s.borrow_mut();
            cancel_timer(&mut s.retry);
            s.retry = Some(timer.abort_handle());
        }
    }

    fn begin_attempt(&self, j: &Rc<Job>, token: String, relay: bool) -> Rc<Attempt> {
        let a = Attempt::new(token, relay);
        let previous = {
            let mut s = j.s.borrow_mut();
            cancel_timer(&mut s.retry);
            s.attempt.replace(a.clone())
        };
        if let Some(previous) = previous {
            previous.stop();
        }
        let detail = if self.relay_allowed(j) {
            "Connecting with relay permission…"
        } else {
            "Connecting directly…"
        };
        self.report(j, "connecting", detail);
        a
    }

    fn run<F>(self: &Rc<Self>, j: Rc<Job>, a: Rc<Attempt>, step: F)
    where
        F: std::future::Future<Output = Res<()>> + 'static,
    {
        let this = self.clone();
        spawn_local(async move {
            let _turn = j.turn.lock().await;
            let result = match a.alive() {
                Ok(()) => step.await,
                Err(error) => Err(error),
            };
            if let Err(error) = result {
                let live = j.s.borrow().attempt.as_ref().is_some_and(|x| Rc::ptr_eq(x, &a));
                if !a.cancelled() && this.is_current(&j) && live {
                    if error.is_permanent() {
                        this.fail(&j, &error);
                    } else {
                        this.retry(&j, &a);
                    }
                }
            }
            a.stop();
        });
    }

    fn started(&self, j: &Rc<Job>, a: &Attempt) -> Res<()> {
        a.alive()?;
        a.started.set(true);
        {
            let mut s = j.s.borrow_mut();
            s.blocked = false;
            s.in_flight = 0;
            s.route = if a.relay { "" } else { "Direct" };
        }
        self.report_progress(j);
        Ok(())
    }

    fn progress(&self, j: &Rc<Job>, a: &Attempt, bytes: u64) {
        let recent = j.reported.get().is_some_and(|t| t.elapsed() < Duration::from_millis(600));
        if a.cancelled() || recent || j.s.borrow().paused {
            return;
        }
        j.reported.set(Some(Instant::now()));
        {
            let mut s = j.s.borrow_mut();
            s.in_flight = s.done + bytes;
        }
        self.report(j, "moving", "");
    }

    async fn wait_paused(&self, j: &Rc<Job>, a: &Attempt) -> Res<()> {
        loop {
            while j.s.borrow().paused {
                a.alive()?;
                sleep(Duration::from_millis(100)).await;
            }
            a.alive()?;
            if j.sender {
                self.take_slot(j).await;
                a.alive()?;
            }
            if !j.s.borrow().paused {
                return Ok(());
            }
        }
    }

    async fn take_slot(&self, j: &Rc<Job>) {
        let scheduler = &self.shared.scheduler;
        if scheduler.is_active(&self.peer) {
            return;
        }
        let permit = scheduler.enter(&self.peer);
        if !scheduler.is_active(&self.peer) {
            self.report(j, "queued", "Waiting for an upload slot…");
        }
        let queued = |j: &Job| j.s.borrow().state == "queued";
        if permit.await == Ok(true) && queued(j) {
            self.report(j, "moving", "");
        }
    }

    /// Opens an endpoint for this attempt and describes how to reach it.
    async fn bind(&self, a: &Attempt, observed: &str) -> Res<(Endpoint, Value)> {
        let mode = if !a.relay {
            RelayMode::Disabled
        } else {
            let custom = self.shared.relay.borrow();
            match custom.parse::<RelayUrl>() {
                Ok(url) if !custom.is_empty() => RelayMode::custom([url]),
                _ => default_relay_mode(),
            }
        };
        #[cfg_attr(not(feature = "test-hooks"), allow(unused_mut))]
        let mut builder = Endpoint::builder(presets::Minimal)
            .relay_mode(mode)
            .alpns(vec![ALPN.to_vec()])
            .portmapper_config(PortmapperConfig::Disabled)
            .transport_config(paths::transport());
        #[cfg(feature = "test-hooks")]
        if let Some(ip) = crate::room::TestHooks::from_env().interface {
            builder =
                builder.clear_ip_transports().bind_addr((ip, 0)).map_err(|_| Fail::Network)?;
        }
        let endpoint = a.net(builder.bind()).await?;
        a.endpoint.replace(Some(endpoint.clone()));
        if a.relay {
            let _ = timeout(Duration::from_secs(6), endpoint.online()).await;
        }
        a.alive()?;
        let addr = endpoint.addr();
        let mut addrs: Vec<String> = Vec::new();
        let mut port = None;
        for ip in addr.ip_addrs().take(20) {
            if ip.is_ipv4() && port.is_none() {
                port = Some(ip.port());
            }
            addrs.push(ip.to_string());
        }
        // A router that keeps port numbers makes the address the other side already sees, with
        // this socket's port, reachable too.
        if let (Some(seen), Some(port)) = (observed_ipv4(observed), port) {
            let guess = format!("{}:{port}", seen.ip());
            if !addrs.contains(&guess) {
                addrs.push(guess);
            }
        }
        let hint = addr.relay_urls().next().map(|u| u.to_string());
        Ok((
            endpoint.clone(),
            json!({"id": endpoint.id().to_string(), "addrs": addrs, "hint": hint}),
        ))
    }

    // --- Sending --------------------------------------------------------------------------

    fn start_sender(self: &Rc<Self>, j: &Rc<Job>) {
        {
            let s = j.s.borrow();
            let ready = self.is_current(j) && self.online.get() && j.sender && s.accepted;
            if !ready || s.paused {
                return;
            }
        }
        let relay = self.relay_allowed(j);
        let a = self.begin_attempt(j, hex::encode(rand::random::<[u8; 12]>()), relay);
        if relay {
            j.s.borrow_mut().blocked = false;
        }
        let (tx, rx) = oneshot::channel();
        a.remote.replace(Some(tx));
        let step = self.clone().send(j.clone(), a.clone(), rx);
        self.run(j.clone(), a, step);
    }

    async fn send(
        self: Rc<Self>,
        j: Rc<Job>,
        a: Rc<Attempt>,
        remote: oneshot::Receiver<Value>,
    ) -> Res<()> {
        let observed = j.s.borrow().observed.clone();
        let (endpoint, addr) = self.bind(&a, &observed).await?;
        let listen = json!({"token": a.token, "addr": addr, "relay": a.relay});
        self.signal_job(&j, "listen", listen);
        let remote = a.timed(Duration::from_secs(16), remote).await?;
        let target = pinned_address(&remote, a.relay, &self.shared.relay.borrow())?;
        let expected = target.id;
        self.probe(&j, &a);
        if !a.relay {
            // Dial at the same time so both routers open up. Only the receiver's connection
            // carries data, so close this one if it gets through.
            let (endpoint, cancel) = (endpoint.clone(), a.cancel.clone());
            spawn_local(async move {
                tokio::select! {
                    _ = cancel.cancelled() => {}
                    conn = endpoint.connect(target, ALPN) => {
                        if let Ok(conn) = conn {
                            conn.close(VarInt::from_u32(0), b"");
                        }
                    }
                }
            });
        }
        let conn = a
            .timed(CONNECT, async {
                loop {
                    let incoming = endpoint.accept().await.ok_or(())?;
                    let Ok(accepting) = incoming.accept() else {
                        continue;
                    };
                    let Ok(conn) = accepting.await else { continue };
                    if conn.remote_id() == expected {
                        return Ok::<_, ()>(conn);
                    }
                    conn.close(VarInt::from_u32(1), b"");
                }
            })
            .await?;
        a.conn.replace(Some(conn.clone()));
        self.path_ready(&j, &a)?;
        let (mut send, mut recv) = a.timed(REPLY, conn.accept_bi()).await?;
        let auth = timeout(REPLY, receive_block(&a, &mut recv, 1024))
            .await
            .map_err(|_| Fail::Network)??;
        let auth: Value = parse(&auth)?;
        let (id, manifest) = {
            let s = j.s.borrow();
            let plan = s.plan.as_ref().ok_or(Fail::Network)?;
            (s.id.clone(), plan.manifest.clone())
        };
        valid(auth["id"] == id.as_str() && auth["token"] == a.token.as_str())?;
        send_block(&a, &mut send, &manifest).await?;
        self.started(&j, &a)?;
        self.upload(&j, &a, &mut send, &mut recv).await
    }

    async fn upload(
        self: &Rc<Self>,
        j: &Rc<Job>,
        a: &Attempt,
        send: &mut SendStream,
        recv: &mut RecvStream,
    ) -> Res<()> {
        #[derive(Deserialize)]
        struct Ask {
            f: Option<usize>,
            i: Option<usize>,
            done: Option<u64>,
            episode: Option<usize>,
            #[serde(default)]
            finish: bool,
        }
        let mut sent = HashSet::new();
        loop {
            let ask: Ask = parse(&receive_block(a, recv, 1024).await?)?;
            a.alive()?;
            let count = j.s.borrow().count;
            if ask.finish {
                {
                    let mut s = j.s.borrow_mut();
                    valid(count == 0 || s.cursor == (s.start + count - 1) % count)?;
                    s.done = s.total;
                }
                self.shared.scheduler.leave(&self.peer);
                self.signal_job(j, "complete", Value::Null);
                self.forget_ranges(j);
                self.report(j, "sent", "Partner verified the download.");
                if self.is_current(j) {
                    self.job.take();
                }
                return Ok(());
            }
            if let Some(n) = ask.episode.filter(|_| count > 0) {
                self.wait_paused(j, a).await?;
                j.s.borrow_mut().current = Some(n);
                self.shared.scheduler.leave(&self.peer);
                let file = match self.advance(j, n).await {
                    Ok(file) => file,
                    Err(error) => {
                        self.fail(j, &error);
                        return Err(error);
                    }
                };
                a.alive()?;
                let id = j.s.borrow().id.clone();
                let hash = file.hash().to_uppercase();
                (self.emit)("episodeManifest", json!({"id": id, "index": n, "hash": hash}));
                let bytes = serde_json::to_vec(&file).expect("a manifest always serializes");
                send_block(a, send, &bytes).await?;
                continue;
            }
            let (Some(f), Some(i), Some(done)) = (ask.f, ask.i, ask.done) else {
                return Err(BAD_METADATA);
            };
            let (path, file) = {
                let mut s = j.s.borrow_mut();
                let file = s.files.get(f).cloned().ok_or(BAD_METADATA)?;
                let is_episode = s.episodes.iter().any(|e| e.offset == f);
                let wanted = s.include || if count > 0 { is_episode } else { f == 0 };
                valid(wanted && i < file.chunks().len() && done <= s.total)?;
                valid(!is_episode || f == s.episodes[s.cursor].offset)?;
                valid(sent.insert((f, i)))?;
                s.done = done;
                if count > 0 {
                    s.current = s.episodes.iter().rposition(|e| e.offset <= f);
                }
                (s.paths.get(f).cloned().ok_or(BAD_METADATA)?, file)
            };
            self.wait_paused(j, a).await?;
            let source = Arc::new((path, file));
            let read = || {
                let source = source.clone();
                on_disk(move || storage::read_source_chunk(&source.0, &source.1, i))
            };
            let data = match read().await {
                Err(Fail::Source { .. }) => {
                    sleep(READ_AGAIN).await;
                    a.alive()?;
                    read().await?
                }
                result => result?,
            };
            let mut offset = 0;
            for block in data.chunks(SLICE) {
                self.wait_paused(j, a).await?;
                let scheduler = &self.shared.scheduler;
                let gone = || !scheduler.is_active(&self.peer) || a.cancelled();
                self.shared.limiter.consume(block.len(), gone).await;
                self.wait_paused(j, a).await?;
                a.net(send.write_all(block)).await?;
                offset += block.len() as u64;
                self.progress(j, a, offset);
            }
            self.report_progress(j);
        }
    }

    /// Makes episode `n` ready to send. The receiver asks only after it has published the one
    /// before, and asking again after a reconnect returns the same prepared file.
    async fn advance(self: &Rc<Self>, j: &Rc<Job>, n: usize) -> Res<FileEntry> {
        let prepared = {
            let mut s = j.s.borrow_mut();
            valid(n < s.count)?;
            if s.cursor == n {
                s.prepared.clone().ok_or(BAD_METADATA)?
            } else {
                valid(n == (s.cursor + 1) % s.count && n != s.start)?;
                s.cursor = n;
                let next = self.clone().prepare_episode(j.clone(), n).boxed_local().shared();
                s.prepared = Some(next.clone());
                next
            }
        };
        prepared.await.map(|(_, file)| file)
    }

    async fn prepare_episode(self: Rc<Self>, j: Rc<Job>, n: usize) -> Res<NextFile> {
        let (offset, listed) = {
            let s = j.s.borrow();
            let offset = s.episodes[n].offset;
            (offset, s.files[offset].clone())
        };
        let prepare = {
            let (this, j, name) = (self.clone(), j.clone(), listed.name.clone());
            async move {
                let item = j.items.get(n).ok_or(BAD_METADATA)?;
                let source = if item.lazy == Some(true) {
                    let (tx, rx) = oneshot::channel();
                    let slot = j.shared.as_ref().map_or(&j.pending, |o| &o.pending);
                    slot.replace(Some((n, tx)));
                    let id = j.s.borrow().id.clone();
                    (this.emit)("prepareEpisode", json!({"id": id, "index": n}));
                    rx.await.map_err(|_| Fail::Network)?
                } else {
                    item.paths[0].clone()
                };
                let path = source.clone();
                let manifest = this
                    .clone()
                    .prepare(j.clone(), move |progress| {
                        storage::prepare(&[path], &[name], false, progress)
                    })
                    .await?;
                let file = manifest.files.into_iter().next().ok_or(BAD_METADATA)?;
                Ok((source, file))
            }
            .boxed_local()
        };
        let (source, file) = match &j.shared {
            Some(shared) => {
                let turn = shared.next(&self.peer, n, Box::new(move || prepare));
                turn.await.map_err(|_| Fail::Network)??
            }
            None => prepare.await?,
        };
        let mut s = j.s.borrow_mut();
        let change = file.size as i64 - listed.size as i64;
        s.total = s.total.saturating_add_signed(change);
        s.adjustment += change;
        valid(s.total <= MAX_TOTAL)?;
        s.paths[offset] = source.clone();
        s.files[offset] = file.clone();
        s.episodes[n].hash = file.hash().to_uppercase();
        Ok((source, file))
    }

    // --- Receiving ------------------------------------------------------------------------

    fn accept_offer(&self, j: &Rc<Job>) {
        let (accept, paused) = {
            let s = j.s.borrow();
            let accept = json!({"subs": s.include, "paused": s.paused, "threshold": s.threshold});
            (accept, s.paused)
        };
        self.signal_job(j, "accept", accept);
        if paused {
            self.report(j, "paused", "Transfer paused. Verified chunks are saved.");
        } else {
            self.report(j, "connecting", "Connecting directly…");
        }
    }

    async fn download(self: Rc<Self>, j: Rc<Job>, a: Rc<Attempt>, listen: Value) -> Res<()> {
        let observed = j.s.borrow().observed.clone();
        let (endpoint, addr) = self.bind(&a, &observed).await?;
        self.signal_job(&j, "dial", json!({"addr": addr, "token": a.token}));
        let target = pinned_address(&listen["addr"], a.relay, &self.shared.relay.borrow())?;
        self.probe(&j, &a);
        let conn = a.timed(CONNECT, endpoint.connect(target, ALPN)).await?;
        a.conn.replace(Some(conn.clone()));
        self.path_ready(&j, &a)?;
        let (send, recv) = a.timed(REPLY, conn.open_bi()).await?;
        let mut link = Link { bulk: self.clone(), j: j.clone(), a: a.clone(), send, recv };
        let (id, count) = {
            let s = j.s.borrow();
            (s.id.clone(), s.count)
        };
        link.ask(json!({"id": id, "token": a.token})).await?;
        let max = if count > 0 { season::MAX_MANIFEST } else { 2 * MIB };
        let raw = timeout(REPLY, receive_block(&a, &mut link.recv, max))
            .await
            .map_err(|_| Fail::Network)??;
        valid(sha_hex(&raw) == id)?;
        let mut extra = if count > 0 {
            self.receive_season(&mut link, parse(&raw)?).await?
        } else {
            self.receive_movie(&mut link, parse(&raw)?).await?
        };
        link.ask(json!({"finish": true})).await?;
        // The sender closes once it has read that. Leaving first could lose it.
        let _ = timeout(Duration::from_secs(3), conn.closed()).await;
        a.alive()?;
        if let Some(saved) = extra.as_object_mut().and_then(|e| e.remove("saved")) {
            (self.emit)("saved", saved);
        }
        let preview = j.s.borrow_mut().preview.take();
        if let Some(preview) = preview {
            // The player may still be reading from it.
            if let Some((_, old)) = self.finished.replace(Some((id, preview))) {
                old.close();
            }
        }
        let detail = if count > 0 {
            "Season verified and saved."
        } else if j.sub_only {
            "Subtitle received."
        } else {
            "Verified and saved."
        };
        self.report_with(&j, "received", detail, extra);
        if self.is_current(&j) {
            self.job.take();
        }
        Ok(())
    }

    async fn receive_movie(self: &Rc<Self>, link: &mut Link, m: Manifest) -> Res<Value> {
        let (j, a) = (link.j.clone(), link.a.clone());
        storage::validate(&m, false)?;
        let (m, directory) = {
            let mut s = j.s.borrow_mut();
            let listed = if j.sub_only { 1 } else { s.subs + 1 };
            valid(
                m.sub_only == j.sub_only
                    && m.files[0].name == s.name
                    && m.total() == s.offer_size
                    && m.files.len() == listed,
            )?;
            let mut m = m;
            if !j.sub_only && !s.include {
                m.files.truncate(1);
            }
            s.total = m.total();
            (m, s.directory.clone().ok_or(Fail::Network)?)
        };
        self.started(&j, &a)?;
        let checking = if j.sub_only { "Checking subtitle…" } else { "Checking saved chunks…" };
        self.report(&j, "checking", checking);
        let store = {
            let (m, stop, sub_only) = (m.clone(), a.stop.clone(), j.sub_only);
            on_disk(move || {
                if sub_only {
                    return Store::open_subtitle(&directory, &m, &stop);
                }
                let (reuse, plan) = (Reuse::new(), PlanOptions::default());
                let options = StoreOptions { reuse: &reuse, listing: false, plan };
                Store::open(&directory, &m, &options, &stop)
            })
            .await?
        };
        let store = OpenStore(Arc::new(store));
        j.s.borrow_mut().parts = store.0.parts();
        let mut todo = storage::order(&m);
        todo.retain(|(f, i)| !store.0.has(*f, *i));
        let left: u64 = todo.iter().map(|(f, i)| m.files[*f].chunk_size(*i)).sum();
        {
            let mut s = j.s.borrow_mut();
            s.done = s.total - left;
        }
        self.report_progress(&j);
        let mut attached = false;
        let mut ahead = Ahead::new(&m.files[0]);
        ahead.look(&store).await?;
        while !todo.is_empty() {
            self.wait_paused(&j, &a).await?;
            let threshold = j.s.borrow().threshold;
            if !attached && threshold > 0 && todo[0].0 == 0 {
                attached = true;
                self.start_early(&j, &a, &m, &store.0, threshold, ahead.is_done()).await?;
            }
            let preview = j.s.borrow().preview.clone();
            let index = ahead.chunk.filter(|_| todo[0].0 == 0);
            let wanted = index.or_else(|| preview.as_ref().and_then(|p| p.priority()));
            let next = wanted.and_then(|i| todo.iter().position(|t| *t == (0, i)));
            let (f, i) = todo.remove(next.unwrap_or(0));
            let data = link.fetch(f, i, &m.files[f]).await?;
            let length = data.len() as u64;
            store.put(f, i, data).await?;
            ahead.look(&store).await?;
            if let Some(preview) = &preview {
                ahead.tell(preview);
                preview.refresh();
            }
            j.s.borrow_mut().done += length;
            self.report_progress(&j);
        }
        self.wait_paused(&j, &a).await?;
        if !j.sub_only {
            self.report(&j, "checking", "Verifying complete files…");
        }
        let files = texts(&store.finish(false, &a).await?);
        j.s.borrow_mut().parts.clear();
        a.alive()?;
        Ok(if j.sub_only {
            json!({"files": files})
        } else {
            json!({
                "files": files, "videoHash": m.files[0].hash().to_uppercase(),
                "saved": {"files": files, "created": created_json(&store.0.created())},
            })
        })
    }

    async fn start_early(
        self: &Rc<Self>,
        j: &Rc<Job>,
        a: &Attempt,
        m: &Manifest,
        store: &Arc<Store>,
        threshold: u64,
        indexed: bool,
    ) -> Res<()> {
        let subs = {
            let (store, stop) = (store.clone(), a.stop.clone());
            texts(&on_disk(move || store.finish(true, &stop)).await?)
        };
        a.alive()?;
        let existing = j.s.borrow().preview.clone();
        let preview = match existing {
            Some(preview) => preview,
            None => {
                let preview = self.open_preview(j, &m.files[0], threshold, None, subs).await?;
                if !self.is_current(j) {
                    preview.close();
                    return Err(Fail::Network);
                }
                j.s.borrow_mut().preview = Some(preview.clone());
                preview
            }
        };
        if indexed {
            preview.set_indexed();
        }
        preview.attach(store.clone());
        Ok(())
    }

    async fn open_preview(
        self: &Rc<Self>,
        j: &Rc<Job>,
        file: &FileEntry,
        threshold: u64,
        index: Option<usize>,
        subs: Vec<String>,
    ) -> Res<Rc<Preview>> {
        let (this, job) = (Rc::downgrade(self), Rc::downgrade(j));
        let id = j.s.borrow().id.clone();
        let notify = Box::new(move |mut info: Value| {
            let (Some(this), Some(job)) = (this.upgrade(), job.upgrade()) else {
                return;
            };
            if this.is_current(&job) {
                this.share_ranges(&job, index, &info);
                info["id"] = json!(id);
                info["subs"] = json!(subs);
                if let Some(index) = index {
                    info["index"] = json!(index);
                }
                (this.emit)("preview", info);
            }
        });
        Preview::open(file.clone(), threshold, notify).await
    }

    async fn receive_season(self: &Rc<Self>, link: &mut Link, m: SeasonManifest) -> Res<Value> {
        let (j, a) = (link.j.clone(), link.a.clone());
        valid(m.incremental == 1)?;
        let info = season::summarize(&m)?;
        let (id, include, directory) = {
            let mut s = j.s.borrow_mut();
            valid(
                info.name == s.name
                    && info.size == s.offer_size
                    && info.subs == s.subs
                    && info.episodes.len() == s.count
                    && m.start == s.start,
            )?;
            s.total = if s.include { info.size } else { info.video_size };
            s.done = 0;
            (s.id.clone(), s.include, s.directory.clone().ok_or(Fail::Network)?)
        };
        self.started(&j, &a)?;
        self.report(&j, "checking", "Looking for matching local episodes and subtitles…");
        let mut event = json!({"id": id, "start": m.start, "episodes": info.episodes});
        let single = info.episodes.len() == 1;
        if let Some(up_next) = m.up_next.as_ref().filter(|h| single && season::is_quick_hash(h)) {
            event["upNext"] = json!(up_next);
        }
        (self.emit)("season", event);

        let count = m.season.len();
        let sequence: Vec<usize> = (0..count).map(|i| (m.start + i) % count).collect();
        let largest = m.season.iter().map(|e| e.files[0].size).max().unwrap_or(0);
        let groups: Vec<Manifest> = m
            .season
            .iter()
            .map(|entry| {
                let mut entry = entry.clone();
                if !include {
                    entry.files.truncate(1);
                }
                entry
            })
            .collect();
        let companions: Vec<FileEntry> =
            groups.iter().flat_map(|g| g.files[1..].iter().cloned()).collect();
        let (root, reuse) = {
            let (directory, stop) = (directory.clone(), a.stop.clone());
            on_disk(move || {
                let root = storage::managed_root(&directory)?;
                storage::require_fit(&root, largest)?;
                let reuse = season::index_local(&directory, &companions, &stop)?;
                Ok((root, Arc::new(reuse)))
            })
            .await?
        };
        let parsed: Vec<_> =
            m.season.iter().map(|e| names::parse_video_name(&e.files[0].name)).collect();
        let series = parsed.iter().map(|p| &p.series).find(|s| !s.is_empty());
        let series = series.or_else(|| parsed.iter().map(|p| &p.title).find(|t| !t.is_empty()));
        let season_number = parsed.iter().find_map(|p| p.season).unwrap_or(1);
        let plan = |n: usize| PlanOptions {
            is_season: true,
            series_hint: Some(series.cloned().unwrap_or_else(|| "Series".to_owned())),
            season_hint: Some(season_number),
            episode_index: Some(n),
            video_name: Some(groups[n].files[0].name.clone()),
        };
        let open = |n: usize, manifest: Manifest, reuse: Arc<Reuse>, listing: bool| {
            let (root, plan, stop) = (root.clone(), plan(n), a.stop.clone());
            async move {
                on_disk(move || {
                    let options = StoreOptions { reuse: &reuse, listing, plan };
                    Store::open(&root, &manifest, &options, &stop)
                })
                .await
                .map(|store| OpenStore(Arc::new(store)))
            }
        };

        // Subtitles are small, so every episode gets them before the first video.
        let mut subs: Vec<Vec<PathBuf>> = vec![vec![]; count];
        let mut created: Vec<Vec<Created>> = vec![vec![]; count];
        for &n in &sequence {
            let group = &groups[n];
            if group.files.len() == 1 {
                continue;
            }
            let store = open(n, group.clone(), reuse.clone(), true).await?;
            j.s.borrow_mut().parts = store.0.parts();
            for (f, file) in group.files.iter().enumerate().skip(1) {
                for i in 0..file.chunks().len() {
                    self.wait_paused(&j, &a).await?;
                    if !store.0.has(f, i) {
                        let data = link.fetch(info.episodes[n].offset + f, i, file).await?;
                        store.put(f, i, data).await?;
                    }
                    j.s.borrow_mut().done += file.chunk_size(i);
                }
            }
            subs[n] = store.finish(true, &a).await?;
            j.s.borrow_mut().parts.clear();
            created[n] = store.0.created();
        }

        for &n in &sequence {
            self.wait_paused(&j, &a).await?;
            j.s.borrow_mut().current = Some(n);
            let listed = &groups[n].files[0];
            let known = j.s.borrow().completed.get(&n).map(|(file, _)| file.clone());
            let already = known.is_some();
            let file = match known {
                Some(file) => file,
                None if n == m.start => listed.clone(),
                None => {
                    link.ask(json!({"episode": n})).await?;
                    parse(&receive_block(&a, &mut link.recv, 2 * MIB).await?)?
                }
            };
            let manifest = Manifest { sub_only: false, files: vec![file.clone()] };
            storage::validate(&manifest, false)?;
            valid(file.name == listed.name)?;
            {
                let mut s = j.s.borrow_mut();
                s.total = s.total.saturating_add_signed(file.size as i64 - listed.size as i64);
                valid(s.total <= MAX_TOTAL)?;
                if already {
                    s.done += file.size;
                }
            }
            if already {
                continue;
            }
            let hash = file.hash().to_uppercase();
            (self.emit)("episodeManifest", json!({"id": id, "index": n, "hash": hash}));
            let local = {
                let (directory, file, stop) = (directory.clone(), file.clone(), a.stop.clone());
                on_disk(move || season::index_local(&directory, &[file], &stop)).await?
            };
            let store = open(n, manifest.clone(), Arc::new(local), false).await?;
            j.s.borrow_mut().parts = store.0.parts();
            self.receive_episode(link, &store, &file, n, info.episodes[n].offset, &subs[n]).await?;
            let mut files = store.finish(false, &a).await?;
            j.s.borrow_mut().parts.clear();
            files.extend(subs[n].iter().cloned());
            a.alive()?;
            let mut made = store.0.created();
            made.append(&mut created[n]);
            let ready = json!({"id": id, "index": n, "files": texts(&files),
                "created": created_json(&made)});
            j.s.borrow_mut().completed.insert(n, (file, files));
            (self.emit)("episode", ready);
        }
        a.alive()?;
        let s = j.s.borrow();
        let first = s.completed.get(&m.start).map(|(_, files)| texts(files));
        Ok(json!({"files": first.unwrap_or_default()}))
    }

    async fn receive_episode(
        self: &Rc<Self>,
        link: &mut Link,
        store: &OpenStore,
        file: &FileEntry,
        n: usize,
        offset: usize,
        subs: &[PathBuf],
    ) -> Res<()> {
        let (j, a) = (link.j.clone(), link.a.clone());
        let single = Manifest { sub_only: false, files: vec![file.clone()] };
        let mut todo: Vec<usize> = storage::order(&single).into_iter().map(|(_, i)| i).collect();
        todo.retain(|i| !store.0.has(0, *i));
        let mut have = file.size - todo.iter().map(|i| file.chunk_size(*i)).sum::<u64>();
        j.s.borrow_mut().done += have;
        let mut reader: Option<Rc<Preview>> = None;
        let mut ahead = Ahead::new(file);
        ahead.look(store).await?;
        while !todo.is_empty() {
            self.wait_paused(&j, &a).await?;
            let threshold = j.s.borrow().threshold;
            if threshold > 0 && reader.is_none() {
                reader = Some(self.season_reader(&j, &a, file, n, threshold, subs).await?);
                if let Some(reader) = &reader {
                    ahead.tell(reader);
                    reader.attach(store.0.clone());
                }
            }
            let wanted = ahead.chunk.or_else(|| reader.as_ref().and_then(|r| r.priority()));
            let next = wanted.and_then(|w| todo.iter().position(|i| *i == w));
            let i = todo.remove(next.unwrap_or(0));
            let data = link.fetch(offset, i, file).await?;
            let length = data.len() as u64;
            store.put(0, i, data).await?;
            ahead.look(store).await?;
            have += length;
            {
                let mut s = j.s.borrow_mut();
                s.done += length;
                s.episode_percent = have * 100 / file.size;
            }
            self.report_progress(&j);
            if let Some(reader) = &reader {
                ahead.tell(reader);
                reader.refresh();
            }
        }
        Ok(())
    }

    async fn season_reader(
        self: &Rc<Self>,
        j: &Rc<Job>,
        a: &Attempt,
        file: &FileEntry,
        n: usize,
        threshold: u64,
        subs: &[PathBuf],
    ) -> Res<Rc<Preview>> {
        let key = (j.s.borrow().id.clone(), n);
        let existing = self.readers.borrow().get(&key).cloned();
        if let Some(reader) = existing {
            return Ok(reader);
        }
        let reader = self.open_preview(j, file, threshold, Some(n), texts(subs)).await?;
        if !self.is_current(j) || a.cancelled() {
            reader.close();
            return Err(Fail::Network);
        }
        self.readers.borrow_mut().insert(key, reader.clone());
        Ok(reader)
    }

    // --- Messages and commands ------------------------------------------------------------

    /// Handles a transfer packet that arrived over the authenticated room connection.
    pub fn message(self: &Rc<Self>, msg: &Value, observed: &str) {
        if self.on_message(msg, observed).is_err() {
            if let Some(j) = self.job() {
                self.fail(&j, &BAD_METADATA);
            }
        }
    }

    fn on_message(self: &Rc<Self>, msg: &Value, observed: &str) -> Res<()> {
        let Some(id) = msg["id"].as_str().filter(|s| is_hex(s, 64)) else {
            return Ok(());
        };
        let kind = msg["kind"].as_str().unwrap_or_default();
        if kind == "offer" {
            return self.on_offer(id, msg, observed);
        }
        let Some(j) = self.job().filter(|j| j.s.borrow().id == id) else {
            return Ok(());
        };
        let set_observed = || {
            if !observed.is_empty() {
                j.s.borrow_mut().observed = observed.to_owned();
            }
        };
        match kind {
            "busy" => self.clear(&j, "Partner is busy. Offer the movie again."),
            "cancel" => {
                let problem = msg["reason"].as_str().and_then(Problem::parse);
                // The name comes from the other person, so it has to look like one we'd accept.
                let file = msg["file"].as_str().filter(|f| names::is_plain_name(f));
                if let (Some(problem), Some(file)) = (problem.filter(|_| !j.sender), file) {
                    let error = Fail::Source { problem, file: file.to_owned() };
                    let text = format!("{} Partial files kept.", error.user_text());
                    self.clear_with(&j, &text, cancel_reason(&error));
                } else {
                    self.clear(&j, "Partner stopped the transfer. Partial files kept.");
                }
            }
            "have" if j.sender => self.show_ranges(&j, msg),
            "accept" if j.sender => {
                let paused = {
                    let mut s = j.s.borrow_mut();
                    let Some(plan) = s.plan.clone() else {
                        return Ok(());
                    };
                    s.include = !j.sub_only && msg["subs"] == true;
                    let threshold = percent(msg.get("threshold")).unwrap_or(0);
                    s.threshold = if j.sub_only { 0 } else { threshold };
                    let base = if s.include { plan.size } else { plan.video_size };
                    s.total = base.saturating_add_signed(s.adjustment);
                    s.observed = observed.to_owned();
                    s.accepted = true;
                    s.paused || (msg["paused"] == true && !s.resumed)
                };
                if !paused && msg["paused"] == true {
                    self.signal_job(&j, "pause", json!({"paused": false}));
                }
                if paused {
                    self.set_paused(&j, true);
                } else {
                    self.start_sender(&j);
                }
            }
            "listen" if !j.sender => {
                let token = msg["token"].as_str().filter(|t| t.len() == 24);
                let (Some(token), Some(relay)) = (token, msg["relay"].as_bool()) else {
                    return Ok(());
                };
                if j.s.borrow().directory.is_none() || (relay && !self.relay_allowed(&j)) {
                    return Ok(());
                }
                set_observed();
                let a = self.begin_attempt(&j, token.to_owned(), relay);
                let step = self.clone().download(j.clone(), a.clone(), msg.clone());
                self.run(j.clone(), a, step);
            }
            "dial" if j.sender => {
                let attempt = j.s.borrow().attempt.clone();
                if let Some(a) = attempt.filter(|a| msg["token"] == a.token.as_str()) {
                    if let Some(tx) = a.remote.take() {
                        let _ = tx.send(msg["addr"].clone());
                    }
                }
            }
            "pause" => {
                j.s.borrow_mut().resumed = false;
                self.set_paused(&j, msg["paused"] == true);
            }
            "early" if j.sender => {
                let state = {
                    let mut s = j.s.borrow_mut();
                    if !s.accepted || s.threshold > 0 {
                        return Ok(());
                    }
                    s.threshold = percent(msg.get("threshold")).unwrap_or(25);
                    s.state
                };
                if matches!(state, "moving" | "paused") {
                    self.report(&j, state, "");
                }
            }
            "candidate" if j.sender => {
                {
                    let mut s = j.s.borrow_mut();
                    let connected = s.attempt.as_ref().is_some_and(|a| a.connected.get());
                    if !s.accepted || s.refreshed || connected || (s.allowed && s.other_allowed) {
                        return Ok(());
                    }
                    s.refreshed = true;
                }
                set_observed();
                self.start_sender(&j);
            }
            "consent" => {
                let blocked = {
                    let mut s = j.s.borrow_mut();
                    if std::mem::replace(&mut s.other_allowed, true) {
                        return Ok(());
                    }
                    s.blocked
                };
                if j.sender && blocked && self.relay_allowed(&j) {
                    self.start_sender(&j);
                }
            }
            _ => {}
        }
        Ok(())
    }

    fn on_offer(self: &Rc<Self>, id: &str, msg: &Value, observed: &str) -> Res<()> {
        let current = self.job();
        if current.as_ref().is_some_and(|j| j.sender || j.s.borrow().id != id) {
            self.signal(id, "busy", Value::Null);
            return Ok(());
        }
        let sub_only = msg["subOnly"] == true;
        let name = msg["name"].as_str().ok_or(BAD_METADATA)?;
        let total = msg["total"].as_u64().ok_or(BAD_METADATA)?;
        let number = |name: &str| match msg.get(name) {
            None => Some(0),
            Some(v) => v.as_u64().map(|n| n as usize),
        };
        let count = number("count").ok_or(BAD_METADATA)?;
        let (subs, start) = if sub_only {
            names::check_subtitle_name(name)?;
            valid(count == 0 && total > 0 && total <= storage::MAX_SUBTITLE_SHARE)?;
            (1, 0)
        } else {
            names::check_name(name, false)?;
            let start = number("start").unwrap_or(0);
            let subs = msg["subs"].as_u64().ok_or(BAD_METADATA)? as usize;
            valid(count <= MAX_EPISODES && (count == 0 || start < count))?;
            valid(total > 0 && total <= if count > 0 { MAX_TOTAL } else { 65 * GIB })?;
            valid(subs <= if count > 0 { 1024 } else { 32 })?;
            (subs, start)
        };
        let j = current.unwrap_or_else(|| {
            let j = Rc::new(Job {
                sub_only,
                transient: sub_only || msg["transient"] == true,
                s: RefCell::new(JobState {
                    id: id.to_owned(),
                    name: name.to_owned(),
                    total,
                    offer_size: total,
                    subs,
                    count,
                    start,
                    ..JobState::default()
                }),
                ..Job::default()
            });
            self.job.replace(Some(j.clone()));
            j
        });
        let (has_folder, stale_pause) = {
            let mut s = j.s.borrow_mut();
            s.observed = observed.to_owned();
            let stale = msg["paused"] == true && s.resumed;
            s.paused |= msg["paused"] == true && !stale;
            (s.directory.is_some(), stale)
        };
        if stale_pause {
            self.signal_job(&j, "pause", json!({"paused": false}));
        }
        if has_folder {
            self.accept_offer(&j);
        } else {
            let detail = if sub_only {
                "Incoming subtitle."
            } else if count > 0 {
                "Choose a folder to check for existing episodes and receive the season."
            } else {
                "Choose a folder to receive this movie."
            };
            self.report(&j, "incoming", detail);
        }
        Ok(())
    }

    fn set_paused(self: &Rc<Self>, j: &Rc<Job>, paused: bool) {
        j.s.borrow_mut().paused = paused;
        if paused && j.sender {
            self.shared.scheduler.leave(&self.peer);
        }
        if paused {
            self.report(j, "paused", "Transfer paused. Verified chunks are saved.");
            return;
        }
        self.report(j, "moving", "");
        if j.s.borrow().blocked {
            self.gate(j);
        }
        let restart = {
            let s = j.s.borrow();
            s.attempt.is_none() || (s.blocked && s.allowed && s.other_allowed)
        };
        if j.sender && restart {
            self.start_sender(j);
        }
    }

    /// Handles a transfer command from the app. Offers go through [`Bulk::offer`].
    pub fn command(self: &Rc<Self>, cmd: &Value) {
        let action = cmd["action"].as_str().unwrap_or_default();
        let id = cmd["id"].as_str().unwrap_or_default();
        let fraction = cmd["fraction"].as_f64();
        if let Some(index) = cmd["index"].as_u64() {
            let key = (id.to_owned(), index as usize);
            if action == "release" {
                if let Some(reader) = self.readers.borrow_mut().remove(&key) {
                    reader.close();
                }
                return;
            }
            if let (Some(reader), "seek", Some(at)) =
                (self.readers.borrow().get(&key), action, fraction)
            {
                reader.seek(at);
                return;
            }
        }
        let job = self.job();
        let same = job.as_ref().is_some_and(|j| j.s.borrow().id == id);
        if action == "release" {
            if self.finished.borrow().as_ref().is_some_and(|(done, _)| done == id) {
                if let Some((_, preview)) = self.finished.take() {
                    preview.close();
                }
            }
            if let Some(j) = job.filter(|_| same) {
                let preview = {
                    let mut s = j.s.borrow_mut();
                    s.threshold = 0;
                    s.preview.take()
                };
                if let Some(preview) = preview {
                    preview.close();
                }
            }
            return;
        }
        let Some(j) = job else { return };
        match action {
            "seek" if same => {
                let preview = j.s.borrow().preview.clone();
                if let (Some(preview), Some(at)) = (preview, fraction) {
                    preview.seek(at);
                }
            }
            "prepared" if j.sender && same => {
                let index = cmd["index"].as_u64().map(|i| i as usize);
                let waiting = j.pending.borrow().as_ref().map(|(i, _)| *i);
                if let (true, Some(path)) =
                    (waiting.is_some() && waiting == index, cmd["path"].as_str())
                {
                    if let Some((_, tx)) = j.pending.take() {
                        let _ = tx.send(path.into());
                    }
                }
            }
            "early" if !j.sender && same => {
                let threshold = {
                    let mut s = j.s.borrow_mut();
                    if s.directory.is_none() || s.threshold > 0 || s.state != "moving" {
                        return;
                    }
                    // The download loop starts the player's server at the next video chunk.
                    s.threshold = percent(cmd.get("threshold")).unwrap_or(25);
                    s.threshold
                };
                self.signal_job(&j, "early", json!({"threshold": threshold}));
                self.report(&j, "moving", "");
            }
            "save" if !j.sender && same && self.online.get() => {
                {
                    let mut s = j.s.borrow_mut();
                    let Some(directory) = cmd["directory"].as_str() else {
                        return;
                    };
                    if s.directory.is_some() {
                        return;
                    }
                    s.directory = Some(directory.into());
                    s.include = cmd["include"] == true;
                    s.threshold = percent(cmd.get("threshold")).unwrap_or(0);
                }
                self.accept_offer(&j);
            }
            "cancel" => {
                self.signal_job(&j, "cancel", Value::Null);
                self.clear(&j, "Stopped. Choose the same folder next time to resume.");
            }
            "pause" => {
                let paused = cmd["paused"] == true;
                j.s.borrow_mut().resumed = !paused;
                self.signal_job(&j, "pause", json!({"paused": paused}));
                self.set_paused(&j, paused);
            }
            "policy" if self.shared.auto_relay.get() && !j.s.borrow().paused => self.approve(&j),
            "relay" if same => self.approve(&j),
            _ => {}
        }
    }

    /// Called when the room connection found a direct path. It may have revealed an address that
    /// the file connection can use, so the sender gets one fresh try.
    pub fn upgraded(&self) {
        let Some(j) = self.job().filter(|j| !j.sender) else {
            return;
        };
        let try_again = {
            let s = j.s.borrow();
            let connected = s.attempt.as_ref().is_some_and(|a| a.connected.get());
            s.directory.is_some() && !connected && !(s.allowed && s.other_allowed)
        };
        if try_again && !self.shared.local.get() {
            self.signal_job(&j, "candidate", Value::Null);
        }
    }

    pub fn cancel(&self) {
        if let Some(j) = self.job() {
            self.signal_job(&j, "cancel", Value::Null);
            self.clear(&j, "Stopped.");
        }
    }

    /// Stops an upload and waits until its source files are closed.
    pub async fn drain(&self) {
        let Some(j) = self.job().filter(|j| j.sender) else {
            return;
        };
        self.signal_job(&j, "cancel", Value::Null);
        self.clear(&j, "Stopped for replacement.");
        if let Some(plan) = j.shared.as_ref().and_then(|o| o.current_plan()) {
            let _ = plan.await;
        }
        let _ = j.turn.lock().await;
    }
}

/// The receiving end of one file connection.
struct Link {
    bulk: Rc<Bulk>,
    j: Rc<Job>,
    a: Rc<Attempt>,
    send: SendStream,
    recv: RecvStream,
}

impl Link {
    async fn ask(&mut self, request: Value) -> Res<()> {
        send_block(&self.a, &mut self.send, request.to_string().as_bytes()).await
    }

    async fn fetch(&mut self, f: usize, i: usize, file: &FileEntry) -> Res<Vec<u8>> {
        let done = self.j.s.borrow().done;
        self.ask(json!({"f": f, "i": i, "done": done})).await?;
        let mut data = vec![0u8; file.chunk_size(i) as usize];
        let mut have = 0;
        while have < data.len() {
            self.bulk.wait_paused(&self.j, &self.a).await?;
            let end = data.len().min(have + SLICE);
            self.a.net(self.recv.read_exact(&mut data[have..end])).await?;
            have = end;
            self.bulk.progress(&self.j, &self.a, have as u64);
        }
        self.a.alive()?;
        Ok(data)
    }
}

/// What to fetch ahead of the rest, so that a player can open the video.
struct Ahead {
    index: Option<Index>,
    chunk: Option<usize>,
}

impl Ahead {
    fn new(video: &FileEntry) -> Self {
        Self { index: Some(Index::new(video)), chunk: None }
    }

    fn is_done(&self) -> bool {
        self.index.as_ref().is_some_and(Index::is_done)
    }

    async fn look(&mut self, store: &OpenStore) -> Res<()> {
        let Some(mut index) = self.index.take() else { return Ok(()) };
        if !index.is_done() {
            let store = store.0.clone();
            (index, self.chunk) = on_disk(move || {
                let chunk = index.next(&store);
                Ok((index, chunk))
            })
            .await?;
        }
        self.index = Some(index);
        Ok(())
    }

    fn tell(&self, preview: &Preview) {
        if self.is_done() {
            preview.set_indexed();
        }
    }
}

/// Closes the store when the attempt ends, even though the player may still be reading from it.
struct OpenStore(Arc<Store>);

impl OpenStore {
    async fn put(&self, f: usize, i: usize, data: Vec<u8>) -> Res<()> {
        let store = self.0.clone();
        on_disk(move || store.put(f, i, &data)).await
    }

    async fn finish(&self, companions_only: bool, a: &Attempt) -> Res<Vec<PathBuf>> {
        let (store, stop) = (self.0.clone(), a.stop.clone());
        on_disk(move || store.finish(companions_only, &stop)).await
    }
}

impl Drop for OpenStore {
    fn drop(&mut self) {
        self.0.close();
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_long_list_of_ranges_keeps_the_start_and_the_longest() {
        let mut ranges: Vec<(u64, u64)> =
            (0..300).map(|n| (n * 100, n * 100 + 1 + n % 50)).collect();
        assert_eq!(shorten(ranges[..MAX_RANGES].to_vec()), ranges[..MAX_RANGES]);
        ranges[0] = (0, 1);
        let short = shorten(ranges.clone());
        assert_eq!((short.len(), short[0]), (MAX_RANGES, (0, 1)));
        assert!(short.windows(2).all(|w| w[0].1 < w[1].0));
        assert!(short[1..]
            .iter()
            .all(|(start, end)| end - start > 40 && ranges.contains(&(*start, *end))));
        let most = vec![(64 * GIB - 2, 64 * GIB - 1); MAX_RANGES];
        let packet =
            json!({"kind": "have", "id": "0".repeat(64), "size": 64 * GIB, "ranges": most});
        assert!(packet.to_string().len() < 1024);
    }
}
