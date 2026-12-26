//! Publishing and finding room codes on the Mainline DHT (BEP 44 mutable items).

use std::{
    collections::HashMap,
    rc::Rc,
    time::{Duration, SystemTime, UNIX_EPOCH},
};

use futures_util::StreamExt;
use mainline::{async_dht::AsyncDht, Dht, MutableItem};
use tokio::{
    sync::OnceCell,
    task::{spawn_blocking, spawn_local, AbortHandle},
    time::{sleep, timeout, timeout_at, Instant},
};

use crate::code::{self, RoomRecord, HOUR_MS};

const REANNOUNCE: Duration = Duration::from_secs(45 * 60);
const RETRY: Duration = Duration::from_secs(60);
const PREPUBLISH_LEAD_MS: u64 = 5 * 60 * 1000;
const OPERATION_TIMEOUT: Duration = Duration::from_secs(12);
/// After the first valid answer, how long to wait for a newer copy from another node.
const SETTLE: Duration = Duration::from_millis(500);

pub fn now_ms() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_millis() as u64
}

/// `None` joins the public DHT. Tests pass the addresses of a private one.
pub type Bootstrap = Option<Vec<String>>;

async fn connect(bootstrap: Bootstrap) -> Option<AsyncDht> {
    // Building a node resolves the bootstrap names, which can block.
    spawn_blocking(move || {
        let mut builder = Dht::builder();
        if let Some(nodes) = bootstrap {
            builder
                .bootstrap(&nodes)
                .bind_address(std::net::Ipv4Addr::LOCALHOST);
        }
        builder.build().ok().map(Dht::as_async)
    })
    .await
    .ok()?
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Status {
    Publishing,
    Published { again: bool },
    Unavailable,
}

/// When a published room next needs attention, and which hour that is for.
#[derive(Debug, PartialEq, Eq)]
pub(crate) struct Schedule {
    pub delay_ms: u64,
    pub bucket: u64,
    pub reannounce: bool,
}

/// The next hour's record goes out five minutes early, so a code never lapses at the hour.
pub(crate) fn schedule(now: u64, announced_at: u64) -> Schedule {
    let current = code::hour_bucket(now);
    let next_hour = (current + 1) * HOUR_MS;
    let early = next_hour - PREPUBLISH_LEAD_MS;
    let prepublish = if early > now { early } else { early + HOUR_MS };
    let reannounce = announced_at + REANNOUNCE.as_millis() as u64;
    if reannounce < prepublish {
        let at = reannounce.max(now);
        Schedule {
            delay_ms: at - now,
            bucket: code::hour_bucket(at),
            reannounce: true,
        }
    } else {
        Schedule {
            delay_ms: prepublish - now,
            bucket: code::hour_bucket(prepublish) + 1,
            reannounce: false,
        }
    }
}

type Describe = Rc<dyn Fn() -> RoomRecord>;
type Notify = Rc<dyn Fn(Status)>;

/// Keeps one room code findable until it is replaced or dropped.
pub struct Publisher {
    dht: Rc<OnceCell<AsyncDht>>,
    bootstrap: Bootstrap,
    task: Option<AbortHandle>,
}

impl Publisher {
    pub fn new(bootstrap: Bootstrap) -> Self {
        Self {
            dht: Rc::default(),
            bootstrap,
            task: None,
        }
    }

    /// Starts publishing `short_code`, replacing the previous code. `describe` is read again for
    /// every announcement, so later ones carry the host's current addresses.
    pub fn publish(&mut self, short_code: &str, describe: Describe, notify: Notify) {
        self.stop();
        let Some(raw) = code::normalize(short_code) else {
            notify(Status::Unavailable);
            return;
        };
        let run = Announcer {
            raw,
            dht: self.dht.clone(),
            bootstrap: self.bootstrap.clone(),
            describe,
            seq: HashMap::new(),
        };
        self.task = Some(spawn_local(run.run(notify)).abort_handle());
    }

    fn stop(&mut self) {
        if let Some(task) = self.task.take() {
            task.abort();
        }
    }
}

impl Drop for Publisher {
    fn drop(&mut self) {
        self.stop();
    }
}

struct Announcer {
    raw: String,
    dht: Rc<OnceCell<AsyncDht>>,
    bootstrap: Bootstrap,
    describe: Describe,
    seq: HashMap<u64, i64>,
}

impl Announcer {
    async fn run(mut self, notify: Notify) {
        notify(Status::Publishing);
        let mut again = false;
        loop {
            let now = now_ms();
            let bucket = code::hour_bucket(now);
            if !self.put(bucket).await {
                if !again {
                    notify(Status::Unavailable);
                }
                sleep(RETRY).await;
                continue;
            }
            if (bucket + 1) * HOUR_MS - now <= PREPUBLISH_LEAD_MS {
                self.put(bucket + 1).await;
            }
            notify(Status::Published { again });
            again = true;
            let announced_at = now_ms();
            loop {
                let next = schedule(now_ms(), announced_at);
                sleep(Duration::from_millis(next.delay_ms.max(50))).await;
                if next.reannounce {
                    break;
                }
                self.put(next.bucket).await;
            }
        }
    }

    async fn put(&mut self, bucket: u64) -> bool {
        let raw = self.raw.clone();
        let Ok(keys) = spawn_blocking(move || code::derive_keys(&raw, bucket)).await else {
            return false;
        };
        let Some(value) = code::seal(&keys, &(self.describe)()) else {
            return false;
        };
        let seq = self.seq.get(&bucket).copied().unwrap_or(0) + 1;
        let item = MutableItem::new(keys.signing, &value, seq, None);
        let bootstrap = self.bootstrap.clone();
        let stored = timeout(OPERATION_TIMEOUT, async {
            let dht = self
                .dht
                .get_or_try_init(|| async { connect(bootstrap).await.ok_or(()) })
                .await?;
            dht.put_mutable(item, None).await.map_err(|_| ())
        })
        .await;
        let ok = matches!(stored, Ok(Ok(_)));
        if ok {
            self.seq.insert(bucket, seq);
        }
        ok
    }
}

/// Looks a code up under the current hour, then the previous one to cover clock differences.
pub async fn resolve(short_code: &str, bootstrap: Bootstrap) -> Option<RoomRecord> {
    let raw = code::normalize(short_code)?;
    let dht = connect(bootstrap).await?;
    let now = code::hour_bucket(now_ms());
    for bucket in [now, now.checked_sub(1)?] {
        let raw = raw.clone();
        let keys = spawn_blocking(move || code::derive_keys(&raw, bucket))
            .await
            .ok()?;
        let mut items = dht.get_mutable(&keys.public, None, None);
        let mut deadline = Instant::now() + OPERATION_TIMEOUT;
        let mut newest: Option<(i64, RoomRecord)> = None;
        // The DHT library checks each signature against the derived key. Decrypting proves the
        // writer knew the code.
        while let Ok(Some(item)) = timeout_at(deadline, items.next()).await {
            let Some(record) = code::open(&keys, item.value()) else {
                continue;
            };
            if newest.is_none() {
                deadline = Instant::now() + SETTLE;
            }
            if newest.as_ref().is_none_or(|(seq, _)| item.seq() > *seq) {
                newest = Some((item.seq(), record));
            }
        }
        if let Some((_, record)) = newest {
            return Some(record);
        }
    }
    None
}

#[cfg(test)]
mod tests {
    use super::*;

    const MIN: u64 = 60_000;

    #[test]
    fn prepublishes_the_next_hour_five_minutes_early() {
        let hour = 480_000 * HOUR_MS;
        assert_eq!(
            schedule(hour + 20 * MIN, hour + 20 * MIN),
            Schedule {
                delay_ms: 35 * MIN,
                bucket: 480_001,
                reannounce: false
            }
        );
        // Announced right on the hour: the 45 minute repeat comes first.
        assert_eq!(
            schedule(hour, hour),
            Schedule {
                delay_ms: 45 * MIN,
                bucket: 480_000,
                reannounce: true
            }
        );
        // Inside the lead window the next early slot belongs to the following hour.
        assert_eq!(
            schedule(hour + 57 * MIN, hour + 57 * MIN),
            Schedule {
                delay_ms: 45 * MIN,
                bucket: 480_001,
                reannounce: true
            }
        );
    }
}
