//! 12-character room codes and the encrypted record they point at on the Mainline DHT.
//!
//! A code and the current UTC hour derive an Ed25519 key (where the record lives) and an AES key
//! (what it is encrypted with), so a record is useless to anyone without the code.

use aes_gcm::{
    aead::{Aead, KeyInit, Payload as AeadPayload},
    Aes256Gcm, Nonce,
};
use mainline::SigningKey;
use rand::Rng;
use serde::{Deserialize, Serialize};

pub const ALPHABET: &[u8; 32] = b"0123456789ABCDEFGHJKMNPQRSTVWXYZ";
pub const CODE_LENGTH: usize = 12;
pub const HOUR_MS: u64 = 3_600_000;
pub const MAX_RECORD_BYTES: usize = 900;
const RECORD_VERSION: u8 = 1;

/// Returns the 12 significant characters, or `None` if this is not a room code.
pub fn normalize(input: &str) -> Option<String> {
    let mut raw = String::with_capacity(CODE_LENGTH);
    for c in input.trim().chars() {
        if c == '-' || c.is_whitespace() {
            continue;
        }
        let c = match c.to_ascii_uppercase() {
            'I' | 'L' => '1',
            'O' => '0',
            other => other,
        };
        if !c.is_ascii() || !ALPHABET.contains(&(c as u8)) || raw.len() == CODE_LENGTH {
            return None;
        }
        raw.push(c);
    }
    (raw.len() == CODE_LENGTH).then_some(raw)
}

pub fn format(raw: &str) -> String {
    format!("{}-{}-{}", &raw[..4], &raw[4..8], &raw[8..12])
}

pub fn generate() -> String {
    let mut rng = rand::rng();
    let raw: String = (0..CODE_LENGTH)
        .map(|_| ALPHABET[rng.random_range(0..ALPHABET.len())] as char)
        .collect();
    format(&raw)
}

pub fn hour_bucket(now_ms: u64) -> u64 {
    now_ms / HOUR_MS
}

pub struct RecordKeys {
    pub signing: SigningKey,
    pub public: [u8; 32],
    cipher_key: [u8; 32],
    salt: String,
}

/// Memory-hard on purpose: about 32 MiB and 50 to 100 ms, so run it off the engine thread.
pub fn derive_keys(raw: &str, bucket: u64) -> RecordKeys {
    let salt = format!("siderow:dht:v1:{bucket}");
    let params = scrypt::Params::new(15, 8, 1, 64).expect("constant scrypt parameters");
    let mut out = [0u8; 64];
    scrypt::scrypt(raw.as_bytes(), salt.as_bytes(), &params, &mut out)
        .expect("constant output length");
    let (seed, key) = out.split_at(32);
    let signing = SigningKey::from_bytes(seed.try_into().expect("32 bytes"));
    RecordKeys {
        public: signing.verifying_key().to_bytes(),
        signing,
        cipher_key: key.try_into().expect("32 bytes"),
        salt,
    }
}

/// How to reach and authenticate to a room. Field names are the wire format.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct RoomRecord {
    v: u8,
    #[serde(rename = "n")]
    pub node_id: String,
    #[serde(rename = "r", default)]
    pub relay: String,
    #[serde(rename = "a", default)]
    pub addrs: Vec<String>,
    #[serde(rename = "s")]
    pub secret: String,
}

pub fn is_hex(s: &str, len: usize) -> bool {
    s.len() == len && s.bytes().all(|b| matches!(b, b'0'..=b'9' | b'a'..=b'f'))
}

impl RoomRecord {
    pub fn new(node_id: String, relay: String, mut addrs: Vec<String>, secret: String) -> Self {
        addrs.truncate(4);
        Self {
            v: RECORD_VERSION,
            node_id,
            relay,
            addrs,
            secret,
        }
    }

    fn validated(mut self) -> Option<Self> {
        self.addrs.truncate(4);
        (self.v == RECORD_VERSION
            && is_hex(&self.node_id, 64)
            && is_hex(&self.secret, 64)
            && self.relay.len() <= 256
            && self.addrs.iter().all(|a| (1..=100).contains(&a.len())))
        .then_some(self)
    }
}

/// `version | iv | tag | ciphertext`, dropping direct addresses until it fits in a DHT record.
pub fn seal(keys: &RecordKeys, record: &RoomRecord) -> Option<Vec<u8>> {
    let mut record = record.clone().validated()?;
    let cipher = Aes256Gcm::new(&keys.cipher_key.into());
    loop {
        let plain = serde_json::to_vec(&record).ok()?;
        let iv: [u8; 12] = rand::random();
        let sealed = cipher
            .encrypt(
                Nonce::from_slice(&iv),
                AeadPayload {
                    msg: &plain,
                    aad: keys.salt.as_bytes(),
                },
            )
            .ok()?;
        let (ciphertext, tag) = sealed.split_at(sealed.len() - 16);
        let wire = [&[RECORD_VERSION][..], &iv, tag, ciphertext].concat();
        if wire.len() <= MAX_RECORD_BYTES {
            return Some(wire);
        }
        record.addrs.pop()?;
    }
}

pub fn open(keys: &RecordKeys, wire: &[u8]) -> Option<RoomRecord> {
    if wire.len() < 31 || wire[0] != RECORD_VERSION {
        return None;
    }
    let cipher = Aes256Gcm::new(&keys.cipher_key.into());
    let sealed = [&wire[29..], &wire[13..29]].concat();
    let plain = cipher
        .decrypt(
            Nonce::from_slice(&wire[1..13]),
            AeadPayload {
                msg: &sealed,
                aad: keys.salt.as_bytes(),
            },
        )
        .ok()?;
    serde_json::from_slice::<RoomRecord>(&plain)
        .ok()?
        .validated()
}
