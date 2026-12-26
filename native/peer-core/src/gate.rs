//! Join protections that run on the host: per-peer strikes and the flood breaker.

use std::collections::{HashMap, HashSet, VecDeque};

use serde_json::{json, Value};

pub const MAX_FAILED_PROOFS: u32 = 3;
pub const FLOOD_THRESHOLD: usize = 8;
pub const FLOOD_WINDOW_MS: u64 = 60_000;
pub const FLOOD_COOLDOWN_MS: u64 = 120_000;
pub const MAX_PENDING_KNOCKS: usize = 10;

#[derive(Default)]
pub struct SecurityGate {
    pub room_locked: bool,
    pub knock_to_join: bool,
    failures: HashMap<String, u32>,
    banned: HashSet<String>,
    unknown_failures: VecDeque<u64>,
    cooldown_until: u64,
}

#[derive(Debug, Default, PartialEq, Eq)]
pub struct FailureOutcome {
    pub peer_failures: u32,
    pub banned: bool,
    pub circuit_breaker: bool,
    pub cooldown_until: u64,
}

impl SecurityGate {
    pub fn is_banned(&self, peer: &str) -> bool {
        self.banned.contains(peer)
    }

    pub fn in_cooldown(&self, now: u64) -> bool {
        now < self.cooldown_until
    }

    pub fn can_accept(&self, peer: &str, now: u64) -> bool {
        !self.is_banned(peer) && !self.room_locked && !self.in_cooldown(now)
    }

    /// Counts a failed room proof. Known guests can still be banned, but never trip the breaker.
    pub fn record_failure(&mut self, peer: &str, now: u64, known: bool) -> FailureOutcome {
        let count = self.failures.entry(peer.to_owned()).or_default();
        *count += 1;
        let peer_failures = *count;
        let banned = peer_failures >= MAX_FAILED_PROOFS && self.banned.insert(peer.to_owned());

        let mut circuit_breaker = false;
        if !known {
            while self
                .unknown_failures
                .front()
                .is_some_and(|at| now.saturating_sub(*at) >= FLOOD_WINDOW_MS)
            {
                self.unknown_failures.pop_front();
            }
            self.unknown_failures.push_back(now);
            if self.unknown_failures.len() >= FLOOD_THRESHOLD && now >= self.cooldown_until {
                self.cooldown_until = now + FLOOD_COOLDOWN_MS;
                circuit_breaker = true;
            }
        }
        FailureOutcome {
            peer_failures,
            banned,
            circuit_breaker,
            cooldown_until: self.cooldown_until,
        }
    }

    pub fn reset_failures(&mut self, peer: &str) {
        self.failures.remove(peer);
    }

    pub fn snapshot(&self, now: u64) -> Value {
        let active = self.in_cooldown(now);
        json!({
            "roomLocked": self.room_locked,
            "knockToJoin": self.knock_to_join,
            "cooldownActive": active,
            "cooldownUntil": if active { self.cooldown_until } else { 0 },
            "bannedCount": self.banned.len(),
        })
    }
}
