//! Upload pacing and upload slots.

use std::{
    cell::{Cell, RefCell},
    collections::HashSet,
    time::Duration,
};

use indexmap::IndexMap;
use tokio::{
    sync::{oneshot, Mutex},
    time::{sleep, Instant},
};

const BYTES_PER_MBIT: f64 = 125_000.0;
const MIB: f64 = 1024.0 * 1024.0;

/// Token bucket shared by every upload in the room. The cap can change while a send is waiting.
pub struct Limiter {
    bucket: RefCell<Bucket>,
    turn: Mutex<()>,
}

struct Bucket {
    rate: f64,
    burst: f64,
    tokens: f64,
    refilled: Instant,
}

impl Bucket {
    fn refill(&mut self) {
        let now = Instant::now();
        if self.rate > 0.0 {
            let elapsed = now.duration_since(self.refilled).as_secs_f64();
            self.tokens = self.burst.min(self.tokens + elapsed * self.rate);
        }
        self.refilled = now;
    }
}

impl Default for Limiter {
    fn default() -> Self {
        Self {
            bucket: RefCell::new(Bucket {
                rate: 0.0,
                burst: 0.0,
                tokens: 0.0,
                refilled: Instant::now(),
            }),
            turn: Mutex::new(()),
        }
    }
}

fn clamp_cap(value: f64, max: f64) -> f64 {
    if value > 0.0 {
        value.clamp(0.01, max)
    } else {
        0.0
    }
}

impl Limiter {
    pub fn set_mbps(&self, mbps: f64) {
        self.set_rate(clamp_cap(mbps, 1000.0) * BYTES_PER_MBIT);
    }

    pub fn set_mibps(&self, mibps: f64) {
        self.set_rate(clamp_cap(mibps, 1024.0) * MIB);
    }

    fn set_rate(&self, rate: f64) {
        let mut b = self.bucket.borrow_mut();
        b.refill();
        b.rate = rate;
        // 100 ms of data, kept between 64 and 256 KiB so a voice call beside SideRow stays clear.
        b.burst = if rate > 0.0 {
            (rate * 0.1).clamp(65_536.0, 262_144.0)
        } else {
            0.0
        };
        b.tokens = b.tokens.min(b.burst);
    }

    pub fn rate(&self) -> f64 {
        self.bucket.borrow().rate
    }

    /// Waits until `bytes` may be sent. Waiters are served in order. Returns early when the cap is
    /// removed or `cancelled` turns true.
    pub async fn consume(&self, bytes: usize, cancelled: impl Fn() -> bool) {
        if bytes == 0 || self.rate() <= 0.0 {
            return;
        }
        let _turn = self.turn.lock().await;
        let mut remaining = bytes as f64;
        loop {
            let wait = {
                let mut b = self.bucket.borrow_mut();
                if cancelled() || b.rate <= 0.0 {
                    return;
                }
                b.refill();
                if b.tokens >= 1.0 {
                    let take = remaining.min(b.tokens);
                    b.tokens -= take;
                    remaining -= take;
                    if remaining <= 0.0 {
                        return;
                    }
                }
                ((remaining.min(b.burst) - b.tokens) * 1000.0 / b.rate)
                    .ceil()
                    .clamp(1.0, 25.0)
            };
            sleep(Duration::from_millis(wait as u64)).await;
        }
    }
}

/// Upload slots. A slot is held by a live upload, never by a paused one or by a guest that is
/// waiting for the rest of the group.
pub struct Scheduler {
    limit: usize,
    active: RefCell<HashSet<String>>,
    waiters: RefCell<IndexMap<String, Vec<oneshot::Sender<bool>>>>,
}

impl Scheduler {
    pub fn new(streams: i64) -> Self {
        let limit = if streams == 0 {
            3
        } else {
            streams.clamp(1, 15)
        };
        Self {
            limit: limit as usize,
            active: RefCell::default(),
            waiters: RefCell::default(),
        }
    }

    pub fn is_active(&self, id: &str) -> bool {
        self.active.borrow().contains(id)
    }

    /// Queues for a slot. The receiver yields `false` if the upload left the queue instead.
    pub fn enter(&self, id: &str) -> oneshot::Receiver<bool> {
        let (tx, rx) = oneshot::channel();
        if self.is_active(id) {
            let _ = tx.send(true);
        } else {
            self.waiters
                .borrow_mut()
                .entry(id.to_owned())
                .or_default()
                .push(tx);
            self.drain();
        }
        rx
    }

    pub fn leave(&self, id: &str) {
        self.active.borrow_mut().remove(id);
        let waiting = self.waiters.borrow_mut().shift_remove(id);
        for tx in waiting.into_iter().flatten() {
            let _ = tx.send(false);
        }
        self.drain();
    }

    fn drain(&self) {
        while self.active.borrow().len() < self.limit {
            let Some((id, waiting)) = self.waiters.borrow_mut().shift_remove_index(0) else {
                return;
            };
            self.active.borrow_mut().insert(id);
            for tx in waiting {
                let _ = tx.send(true);
            }
        }
    }
}

/// Speed estimate shown next to a transfer.
#[derive(Default)]
pub struct SpeedMeter {
    sample: Cell<Option<(Instant, u64)>>,
    speed: Cell<f64>,
}

impl SpeedMeter {
    pub fn update(&self, moving: bool, measured: u64) -> u64 {
        let now = Instant::now();
        match self.sample.get() {
            Some((at, done)) if moving && measured >= done => {
                let elapsed = now.duration_since(at).as_secs_f64();
                if elapsed >= 0.5 {
                    let rate = (measured - done) as f64 / elapsed;
                    let previous = self.speed.get();
                    self.speed.set(if previous > 0.0 {
                        previous * 0.65 + rate * 0.35
                    } else {
                        rate
                    });
                    self.sample.set(Some((now, measured)));
                }
            }
            _ => {
                self.sample.set(Some((now, measured)));
                self.speed.set(0.0);
            }
        }
        self.speed.get().round() as u64
    }
}
