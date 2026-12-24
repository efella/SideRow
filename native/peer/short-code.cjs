'use strict';

const {
  createCipheriv,
  createDecipheriv,
  createHash,
  createPrivateKey,
  createPublicKey,
  randomBytes,
  randomInt,
  scrypt,
  sign,
  verify,
} = require('node:crypto');
const { promisify } = require('node:util');

const scryptAsync = promisify(scrypt);

const CROCKFORD_ALPHABET = '0123456789ABCDEFGHJKMNPQRSTVWXYZ';
const SHORT_CODE_LENGTH = 12;
const SHORT_CODE_REGEX = /^[0-9A-HJKMNP-TV-Z]{12}$/;
const SCRYPT_PARAMS = { N: 32768, r: 8, p: 1, maxmem: 64 * 1024 * 1024 };
const PKCS8_ED25519_PREFIX = Buffer.from('302e020100300506032b657004220420', 'hex');
const SPKI_ED25519_PREFIX = Buffer.from('302a300506032b6570032100', 'hex');
const HOUR_MS = 3600 * 1000;
const REANNOUNCE_INTERVAL_MS = 45 * 60 * 1000;
const PREPUBLISH_LEAD_MS = 5 * 60 * 1000;
const ROLLOVER_LOOKUP_WINDOW_MS = 10 * 60 * 1000;
const DHT_OP_TIMEOUT_MS = 12000;
const PAYLOAD_VERSION = 1;
const MAX_BEP44_PAYLOAD_BYTES = 900;

const MAX_FAILED_PROOFS_PER_PEER = 3;
const SYBIL_THRESHOLD = 8;
const SYBIL_WINDOW_MS = 60 * 1000;
const SYBIL_COOLDOWN_MS = 120 * 1000;
const MAX_PENDING_KNOCKS = 10;

function formatShortCode(raw12) {
  return `${raw12.slice(0, 4)}-${raw12.slice(4, 8)}-${raw12.slice(8, 12)}`;
}

function generateShortCode() {
  let raw = '';
  for (let i = 0; i < SHORT_CODE_LENGTH; i++) {
    raw += CROCKFORD_ALPHABET[randomInt(0, CROCKFORD_ALPHABET.length)];
  }
  return formatShortCode(raw);
}

function normalizeShortCode(input) {
  if (typeof input !== 'string') return null;
  const cleaned = input
    .trim()
    .toUpperCase()
    .replace(/[\s-]+/g, '')
    .replace(/[IL]/g, '1')
    .replace(/O/g, '0');
  if (!SHORT_CODE_REGEX.test(cleaned)) return null;
  return { raw: cleaned, formatted: formatShortCode(cleaned) };
}

function isShortCode(input) {
  return normalizeShortCode(input) !== null;
}

function getUtcHourBucket(nowMs = Date.now()) {
  return Math.floor(nowMs / HOUR_MS);
}

function saltForBucket(utcHourBucket) {
  return `siderow:dht:v1:${utcHourBucket}`;
}

function sha1(buf) {
  return createHash('sha1').update(buf).digest();
}

function spkiFromRaw(rawPubKey) {
  const raw = Buffer.isBuffer(rawPubKey) ? rawPubKey : Buffer.from(rawPubKey);
  if (raw.length !== 32) {
    throw new Error('Ed25519 raw public key must be 32 bytes');
  }
  return createPublicKey({
    key: Buffer.concat([SPKI_ED25519_PREFIX, raw]),
    format: 'der',
    type: 'spki',
  });
}

function verifyEd25519(sig, val, pubKey) {
  try {
    const keyObj = spkiFromRaw(pubKey);
    const valBuf = Buffer.isBuffer(val) ? val : Buffer.from(val);
    const sigBuf = Buffer.isBuffer(sig) ? sig : Buffer.from(sig);
    return verify(null, valBuf, keyObj, sigBuf);
  } catch {
    return false;
  }
}

async function deriveKeysForBucket(codeOrRaw, utcHourBucket) {
  const norm = normalizeShortCode(codeOrRaw);
  if (!norm) throw new Error('Invalid short room code');
  if (!Number.isSafeInteger(utcHourBucket) || utcHourBucket < 0) {
    throw new Error('Invalid UTC hour bucket');
  }
  const salt = saltForBucket(utcHourBucket);
  const derived = await scryptAsync(norm.raw, salt, 64, SCRYPT_PARAMS);
  const edSeed = Buffer.from(derived.subarray(0, 32));
  const aeadKey = Buffer.from(derived.subarray(32, 64));

  const pkcs8Der = Buffer.concat([PKCS8_ED25519_PREFIX, edSeed]);
  const privateKey = createPrivateKey({ key: pkcs8Der, format: 'der', type: 'pkcs8' });
  const publicKey = createPublicKey(privateKey);
  const spkiDer = publicKey.export({ format: 'der', type: 'spki' });
  const k = Buffer.from(spkiDer.subarray(spkiDer.length - 32));
  const targetHash = sha1(k);

  return {
    raw: norm.raw,
    formatted: norm.formatted,
    utcHourBucket,
    salt,
    aad: Buffer.from(salt, 'utf8'),
    privateKey,
    publicKey,
    k,
    aeadKey,
    targetHash,
    sign: buf => sign(null, Buffer.isBuffer(buf) ? buf : Buffer.from(buf), privateKey),
    verify: (sig, val, pubKey = k) => verifyEd25519(sig, val, pubKey),
  };
}

function validateRoomPayloadObject(obj) {
  if (!obj || typeof obj !== 'object') throw new Error('Invalid payload object');
  if (obj.v !== PAYLOAD_VERSION) throw new Error('Unsupported payload version');
  if (typeof obj.n !== 'string' || !/^[0-9a-f]{64}$/.test(obj.n)) throw new Error('Invalid nodeId');
  if (typeof obj.s !== 'string' || !/^[0-9a-f]{64}$/.test(obj.s)) throw new Error('Invalid roomSecret');
  const relay = typeof obj.r === 'string' ? obj.r : '';
  if (relay.length > 256) throw new Error('Relay URL too long');
  const addrs = Array.isArray(obj.a) ? obj.a.slice(0, 4) : [];
  if (!addrs.every(a => typeof a === 'string' && a.length > 0 && a.length <= 100)) {
    throw new Error('Invalid direct address list');
  }
  return { v: PAYLOAD_VERSION, n: obj.n, r: relay, a: addrs, s: obj.s };
}

function encryptRoomPayload(keys, payload) {
  const clean = validateRoomPayloadObject({
    v: PAYLOAD_VERSION,
    n: payload.nodeId ?? payload.n,
    r: payload.relayUrl ?? payload.r ?? '',
    a: (payload.directAddrs ?? payload.a ?? []).slice(0, 4),
    s: payload.roomSecret ?? payload.s,
  });

  // Trim direct addresses if needed to stay comfortably below BEP 44's 1000-byte ceiling.
  let addrs = clean.a.slice(0, 4);
  for (;;) {
    const jsonBuf = Buffer.from(JSON.stringify({ v: PAYLOAD_VERSION, n: clean.n, r: clean.r, a: addrs, s: clean.s }), 'utf8');
    const iv = randomBytes(12);
    const cipher = createCipheriv('aes-256-gcm', keys.aeadKey, iv);
    cipher.setAAD(keys.aad);
    const ciphertext = Buffer.concat([cipher.update(jsonBuf), cipher.final()]);
    const tag = cipher.getAuthTag();
    const wire = Buffer.concat([Buffer.from([PAYLOAD_VERSION]), iv, tag, ciphertext]);
    if (wire.length <= MAX_BEP44_PAYLOAD_BYTES) return wire;
    if (addrs.length === 0) {
      throw new Error(`Encrypted DHT payload exceeds ${MAX_BEP44_PAYLOAD_BYTES} bytes (${wire.length})`);
    }
    addrs = addrs.slice(0, -1);
  }
}

function decryptRoomPayload(keys, wireBuf) {
  const buf = Buffer.isBuffer(wireBuf) ? wireBuf : Buffer.from(wireBuf);
  if (buf.length < 1 + 12 + 16 + 2) throw new Error('DHT payload too short');
  if (buf[0] !== PAYLOAD_VERSION) throw new Error('Unsupported DHT payload version');
  const iv = buf.subarray(1, 13);
  const tag = buf.subarray(13, 29);
  const ciphertext = buf.subarray(29);
  const decipher = createDecipheriv('aes-256-gcm', keys.aeadKey, iv);
  decipher.setAAD(keys.aad);
  decipher.setAuthTag(tag);
  const plaintext = Buffer.concat([decipher.update(ciphertext), decipher.final()]);
  return validateRoomPayloadObject(JSON.parse(plaintext.toString('utf8')));
}

async function createDefaultDht(opts = {}) {
  const mod = await import('bittorrent-dht');
  const DHT = mod.default ?? mod;
  return new DHT(opts);
}

function waitWithTimeout(promise, ms, message = 'DHT operation timed out') {
  let timer;
  return Promise.race([
    promise,
    new Promise((_, reject) => {
      timer = setTimeout(() => reject(new Error(message)), ms);
    }),
  ]).finally(() => clearTimeout(timer));
}

function dhtPut(dht, item, timeoutMs = DHT_OP_TIMEOUT_MS) {
  return waitWithTimeout(
    new Promise((resolve, reject) => {
      try {
        dht.put(item, (err, hash) => {
          if (err) reject(err);
          else resolve(hash);
        });
      } catch (err) {
        reject(err);
      }
    }),
    timeoutMs,
    'DHT put timed out',
  );
}

function dhtGet(dht, hash, timeoutMs = DHT_OP_TIMEOUT_MS) {
  return waitWithTimeout(
    new Promise((resolve, reject) => {
      try {
        dht.get(hash, (err, res) => {
          if (err) reject(err);
          else resolve(res);
        });
      } catch (err) {
        reject(err);
      }
    }),
    timeoutMs,
    'DHT get timed out',
  );
}

function dhtDestroy(dht) {
  if (!dht || typeof dht.destroy !== 'function') return Promise.resolve();
  return new Promise(resolve => {
    try {
      dht.destroy(() => resolve());
    } catch {
      resolve();
    }
  });
}

class DhtRoomPublisher {
  constructor(opts = {}) {
    this.createDht = opts.createDht ?? createDefaultDht;
    this.onStatus = opts.onStatus ?? (() => {});
    this.now = opts.now ?? (() => Date.now());
    this.timeoutMs = opts.timeoutMs ?? DHT_OP_TIMEOUT_MS;
    this.reannounceIntervalMs = opts.reannounceIntervalMs ?? REANNOUNCE_INTERVAL_MS;
    this.prepublishLeadMs = opts.prepublishLeadMs ?? PREPUBLISH_LEAD_MS;
    this.dhtOpts = opts.dhtOpts ?? {};
    this.dht = null;
    this.seq = 0;
    this.currentInfo = null;
    this.reannounceTimer = null;
    this.prepublishTimer = null;
    this.closed = false;
    this.epochGen = 0;
    this.publishedBuckets = new Map();
    this.keyCache = new Map();
  }

  _clearTimers() {
    if (this.reannounceTimer) { clearTimeout(this.reannounceTimer); this.reannounceTimer = null; }
    if (this.prepublishTimer) { clearTimeout(this.prepublishTimer); this.prepublishTimer = null; }
  }

  async _ensureDht() {
    if (!this.dht) {
      this.dht = await this.createDht({ verify: verifyEd25519, ...this.dhtOpts });
    }
    return this.dht;
  }

  async _keysFor(code, bucket) {
    const cacheKey = `${code}:${bucket}`;
    let keys = this.keyCache.get(cacheKey);
    if (!keys) {
      keys = await deriveKeysForBucket(code, bucket);
      this.keyCache.set(cacheKey, keys);
      if (this.keyCache.size > 6) {
        const firstKey = this.keyCache.keys().next().value;
        this.keyCache.delete(firstKey);
      }
    }
    return keys;
  }

  async _putBucket(info, bucket, gen) {
    if (this.closed || gen !== this.epochGen) return false;
    const keys = await this._keysFor(info.code, bucket);
    if (this.closed || gen !== this.epochGen) return false;
    const nextSeq = (this.publishedBuckets.get(bucket) ?? 0) + 1;
    const v = encryptRoomPayload(keys, {
      nodeId: info.nodeId,
      relayUrl: info.relayUrl,
      directAddrs: info.directAddrs,
      roomSecret: info.roomSecret,
    });
    const dht = await this._ensureDht();
    await dhtPut(dht, {
      k: keys.k,
      seq: nextSeq,
      v,
      sign: keys.sign,
    }, this.timeoutMs);
    this.publishedBuckets.set(bucket, nextSeq);
    this.seq = nextSeq;
    return true;
  }

  _scheduleTimers(gen) {
    this._clearTimers();
    if (this.closed || gen !== this.epochGen || !this.currentInfo) return;

    this.reannounceTimer = setTimeout(() => {
      if (this.closed || gen !== this.epochGen || !this.currentInfo) return;
      const bucket = getUtcHourBucket(this.now());
      this._putBucket(this.currentInfo, bucket, gen)
        .then(() => {
          if (!this.closed && gen === this.epochGen) {
            this.onStatus('published', { bucket, seq: this.seq, reannounce: true });
          }
        })
        .catch(() => {})
        .finally(() => this._scheduleTimers(gen));
    }, this.reannounceIntervalMs);
    this.reannounceTimer.unref?.();

    const nowMs = this.now();
    const currentBucket = getUtcHourBucket(nowMs);
    const nextHourStartMs = (currentBucket + 1) * HOUR_MS;
    const prepublishAtMs = nextHourStartMs - this.prepublishLeadMs;
    const delayMs = prepublishAtMs > nowMs ? prepublishAtMs - nowMs : (nextHourStartMs + HOUR_MS - this.prepublishLeadMs) - nowMs;

    this.prepublishTimer = setTimeout(() => {
      if (this.closed || gen !== this.epochGen || !this.currentInfo) return;
      const nextBucket = getUtcHourBucket(this.now()) + 1;
      this._putBucket(this.currentInfo, nextBucket, gen).catch(() => {});
    }, Math.max(50, delayMs));
    this.prepublishTimer.unref?.();
  }

  async publish(info) {
    if (this.closed) return { ok: false, reason: 'closed' };
    this.currentInfo = { ...info };
    const gen = ++this.epochGen;
    this._clearTimers();
    this.onStatus('publishing', { code: info.code });

    const nowMs = this.now();
    const bucket = getUtcHourBucket(nowMs);
    const msUntilNextHour = ((bucket + 1) * HOUR_MS) - nowMs;
    try {
      await this._putBucket(this.currentInfo, bucket, gen);
      if (msUntilNextHour <= this.prepublishLeadMs && !this.closed && gen === this.epochGen) {
        await this._putBucket(this.currentInfo, bucket + 1, gen).catch(() => {});
      }
      if (!this.closed && gen === this.epochGen) {
        this.onStatus('published', { bucket, seq: this.seq, code: info.code });
        this._scheduleTimers(gen);
      }
      return { ok: true, bucket, seq: this.seq };
    } catch (err) {
      if (!this.closed && gen === this.epochGen) {
        this.onStatus('unavailable', { error: err?.message ?? 'DHT unavailable' });
      }
      return { ok: false, error: err?.message ?? 'DHT unavailable' };
    }
  }

  async rotate(info) {
    this.seq = 0;
    this.publishedBuckets.clear();
    this.keyCache.clear();
    return this.publish(info);
  }

  async close() {
    this.closed = true;
    this.epochGen++;
    this._clearTimers();
    const dht = this.dht;
    this.dht = null;
    await dhtDestroy(dht);
  }
}

async function resolveShortCode(codeInput, opts = {}) {
  const norm = normalizeShortCode(codeInput);
  if (!norm) throw new Error('Invalid short room code.');
  const nowMs = (opts.now ?? (() => Date.now()))();
  const timeoutMs = opts.timeoutMs ?? DHT_OP_TIMEOUT_MS;
  const createDht = opts.createDht ?? createDefaultDht;
  const bucket = getUtcHourBucket(nowMs);
  const msIntoHour = nowMs - bucket * HOUR_MS;
  const buckets = [bucket];
  if (bucket > 0 && (msIntoHour <= ROLLOVER_LOOKUP_WINDOW_MS || opts.alwaysCheckPreviousBucket !== false)) {
    buckets.push(bucket - 1);
  }

  const dht = await createDht({ verify: verifyEd25519, ...(opts.dhtOpts ?? {}) });
  try {
    let lastError = null;
    for (let i = 0; i < buckets.length; i++) {
      const targetBucket = buckets[i];
      const keys = await deriveKeysForBucket(norm.raw, targetBucket);
      let res = null;
      try {
        res = await dhtGet(dht, keys.targetHash, timeoutMs);
      } catch (err) {
        lastError = err;
        continue;
      }
      if (!res || !res.v) {
        // Always check previous bucket if current bucket missed (covers clock skew and rollover).
        continue;
      }
      if (res.sig && res.k && !verifyEd25519(res.sig, res.v, res.k)) {
        lastError = new Error('DHT signature verification failed');
        continue;
      }
      try {
        const payload = decryptRoomPayload(keys, res.v);
        return {
          room: payload.n,
          key: payload.s,
          relay: payload.r || '',
          hint: payload.r || null,
          addrs: payload.a,
          expires: nowMs + HOUR_MS,
          shortCode: norm.formatted,
          bucket: targetBucket,
          seq: res.seq ?? 1,
        };
      } catch (err) {
        lastError = err;
      }
    }
    throw lastError ?? new Error('Room code not found on DHT. Ask the host for a direct SR1- code.');
  } finally {
    await dhtDestroy(dht);
  }
}

class HostSecurityGate {
  constructor(opts = {}) {
    this.maxFailedProofsPerPeer = opts.maxFailedProofsPerPeer ?? MAX_FAILED_PROOFS_PER_PEER;
    this.sybilThreshold = opts.sybilThreshold ?? SYBIL_THRESHOLD;
    this.sybilWindowMs = opts.sybilWindowMs ?? SYBIL_WINDOW_MS;
    this.sybilCooldownMs = opts.sybilCooldownMs ?? SYBIL_COOLDOWN_MS;
    this.maxPendingKnocks = opts.maxPendingKnocks ?? MAX_PENDING_KNOCKS;
    this.roomLocked = opts.roomLocked === true;
    this.knockToJoin = opts.knockToJoin !== false;
    this.failedByPeer = new Map();
    this.bannedPeers = new Set();
    this.unknownFailureTimes = [];
    this.cooldownUntil = 0;
  }

  isBanned(peerId) {
    return this.bannedPeers.has(peerId);
  }

  isInCooldown(nowMs = Date.now()) {
    return nowMs < this.cooldownUntil;
  }

  canAcceptIncoming(peerId, nowMs = Date.now()) {
    if (this.bannedPeers.has(peerId)) return { ok: false, reason: 'banned' };
    if (this.roomLocked) return { ok: false, reason: 'locked' };
    if (this.isInCooldown(nowMs)) return { ok: false, reason: 'cooldown', until: this.cooldownUntil };
    return { ok: true, reason: '' };
  }

  canAcceptPendingKnock(currentPendingCount) {
    return currentPendingCount < this.maxPendingKnocks;
  }

  recordFailure(peerId, nowMs = Date.now(), isKnownPeer = false) {
    let banned = false;
    let circuitBreaker = false;

    const count = (this.failedByPeer.get(peerId) ?? 0) + 1;
    this.failedByPeer.set(peerId, count);
    if (count >= this.maxFailedProofsPerPeer && !this.bannedPeers.has(peerId)) {
      this.bannedPeers.add(peerId);
      banned = true;
    }

    if (!isKnownPeer) {
      while (this.unknownFailureTimes.length && nowMs - this.unknownFailureTimes[0] >= this.sybilWindowMs) {
        this.unknownFailureTimes.shift();
      }
      this.unknownFailureTimes.push(nowMs);
      if (this.unknownFailureTimes.length >= this.sybilThreshold && nowMs >= this.cooldownUntil) {
        this.cooldownUntil = nowMs + this.sybilCooldownMs;
        circuitBreaker = true;
      }
    }

    return {
      peerFailures: count,
      banned,
      circuitBreaker,
      cooldownUntil: this.cooldownUntil,
      cooldownSeconds: circuitBreaker ? Math.ceil(this.sybilCooldownMs / 1000) : 0,
    };
  }

  resetFailures(peerId) {
    this.failedByPeer.delete(peerId);
  }

  snapshot(nowMs = Date.now()) {
    return {
      roomLocked: this.roomLocked,
      knockToJoin: this.knockToJoin,
      cooldownActive: this.isInCooldown(nowMs),
      cooldownUntil: this.isInCooldown(nowMs) ? this.cooldownUntil : 0,
      bannedCount: this.bannedPeers.size,
    };
  }
}

module.exports = {
  CROCKFORD_ALPHABET,
  SHORT_CODE_LENGTH,
  SCRYPT_PARAMS,
  HOUR_MS,
  REANNOUNCE_INTERVAL_MS,
  PREPUBLISH_LEAD_MS,
  ROLLOVER_LOOKUP_WINDOW_MS,
  MAX_BEP44_PAYLOAD_BYTES,
  MAX_FAILED_PROOFS_PER_PEER,
  SYBIL_THRESHOLD,
  SYBIL_WINDOW_MS,
  SYBIL_COOLDOWN_MS,
  MAX_PENDING_KNOCKS,
  formatShortCode,
  generateShortCode,
  normalizeShortCode,
  isShortCode,
  getUtcHourBucket,
  saltForBucket,
  spkiFromRaw,
  verifyEd25519,
  deriveKeysForBucket,
  encryptRoomPayload,
  decryptRoomPayload,
  DhtRoomPublisher,
  resolveShortCode,
  HostSecurityGate,
};
