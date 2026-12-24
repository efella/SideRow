'use strict';

const { test } = require('node:test');
const assert = require('node:assert/strict');
const { spawn } = require('node:child_process');
const readline = require('node:readline');
const { randomBytes } = require('node:crypto');

const {
  CROCKFORD_ALPHABET,
  HOUR_MS,
  MAX_BEP44_PAYLOAD_BYTES,
  generateShortCode,
  normalizeShortCode,
  isShortCode,
  getUtcHourBucket,
  deriveKeysForBucket,
  encryptRoomPayload,
  decryptRoomPayload,
  DhtRoomPublisher,
  resolveShortCode,
  HostSecurityGate,
} = require('../short-code.cjs');
const { TokenBucketLimiter } = require('../bulk.cjs');
const { parseInviteCode } = require('../peer.cjs');

function createMockDhtStore() {
  const map = new Map();
  return {
    map,
    createDht(opts = {}) {
      const verify = opts.verify;
      return {
        put(item, cb) {
          const val = Buffer.isBuffer(item.v) ? item.v : Buffer.from(item.v);
          const sig = typeof item.sign === 'function' ? item.sign(val) : item.sig;
          if (verify && !verify(sig, val, item.k)) {
            return cb(new Error('Invalid signature'));
          }
          const { createHash } = require('node:crypto');
          const hash = createHash('sha1').update(item.k).digest();
          const key = hash.toString('hex');
          map.set(key, { k: Buffer.from(item.k), v: val, seq: item.seq ?? 1, sig: Buffer.from(sig) });
          setImmediate(() => cb(null, hash));
        },
        get(hash, cb) {
          const key = Buffer.from(hash).toString('hex');
          const found = map.get(key) ?? null;
          setImmediate(() => cb(null, found));
        },
        destroy(cb) {
          if (cb) setImmediate(cb);
        },
      };
    },
  };
}

function startPeer(t) {
  const proc = spawn(process.execPath, ['native/peer/peer.cjs'], { stdio: ['pipe', 'pipe', 'pipe'] });
  t.after(() => { try { proc.kill(); } catch {} });
  const it = readline.createInterface({ input: proc.stdout })[Symbol.asyncIterator]();
  const events = [];
  return {
    events,
    send: cmd => proc.stdin.write(JSON.stringify(cmd) + '\n'),
    async wait(name, timeoutMs = 8000) {
      const deadline = Date.now() + timeoutMs;
      while (Date.now() < deadline) {
        const res = await Promise.race([
          it.next(),
          new Promise((_, reject) => setTimeout(() => reject(Error(`Timed out waiting for ${name}`)), Math.max(50, deadline - Date.now()))),
        ]);
        if (res.done) throw Error(`Peer exited before ${name}. Seen: ${JSON.stringify(events)}`);
        const msg = JSON.parse(res.value);
        events.push(msg);
        if (msg.event === name) return msg.value;
        if (msg.event === 'error' && name !== 'error') throw Error(msg.value);
      }
      throw Error(`Timed out waiting for ${name}`);
    },
  };
}

test('Crockford Base32 short code generation, formatting, and normalization', () => {
  const code = generateShortCode();
  assert.match(code, /^[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}$/);
  assert.equal(isShortCode(code), true);

  const allowedSet = new Set(CROCKFORD_ALPHABET.split(''));
  const norm = normalizeShortCode(code.toLowerCase().replace(/-/g, '  '));
  assert.ok(norm);
  assert.equal(norm.formatted, code);
  assert.equal(norm.raw.length, 12);
  for (const ch of norm.raw) assert.ok(allowedSet.has(ch));

  // I/L -> 1 and O -> 0 normalization
  const confused = normalizeShortCode('iloo-abcd-efgh');
  assert.deepEqual(confused, { raw: '1100ABCDEFGH', formatted: '1100-ABCD-EFGH' });

  // Invalid inputs rejected
  assert.equal(normalizeShortCode('1234-5678-901'), null);
  assert.equal(normalizeShortCode('1234-5678-9012-3'), null);
  assert.equal(normalizeShortCode('UUUU-UUUU-UUUU'), null);
  assert.equal(normalizeShortCode('SR1-abc'), null);
  assert.equal(isShortCode(''), false);
});

test('scrypt + RFC 8410 Ed25519 DER + AES-256-GCM round-trip stays well under BEP 44 1000-byte limit', async () => {
  const code = generateShortCode();
  const bucket = getUtcHourBucket(Date.UTC(2026, 5, 1, 14, 30, 0));
  const keys = await deriveKeysForBucket(code, bucket);

  assert.equal(keys.k.length, 32);
  assert.equal(keys.aeadKey.length, 32);
  assert.equal(keys.targetHash.length, 20);

  const payload = {
    nodeId: randomBytes(32).toString('hex'),
    relayUrl: 'https://relay.example.com/',
    directAddrs: ['203.0.113.10:4433', '192.168.1.25:4433', '10.0.0.5:4433', '172.16.0.9:4433'],
    roomSecret: randomBytes(32).toString('hex'),
  };

  const wire = encryptRoomPayload(keys, payload);
  console.log(`BEP 44 encrypted payload size (4 direct addrs + custom relay): ${wire.length} bytes`);
  assert.ok(wire.length < MAX_BEP44_PAYLOAD_BYTES, `Payload too large: ${wire.length}`);
  assert.ok(wire.length < 400, `Expected compact payload, got ${wire.length} bytes`);

  // Ed25519 sign & verify via raw 32-byte key + SPKI DER wrapper
  const sig = keys.sign(wire);
  assert.equal(sig.length, 64);
  assert.equal(keys.verify(sig, wire, keys.k), true);
  const tampered = Buffer.from(wire);
  tampered[tampered.length - 1] ^= 0xff;
  assert.equal(keys.verify(sig, tampered, keys.k), false);

  // Decrypt matches original
  const decoded = decryptRoomPayload(keys, wire);
  assert.equal(decoded.v, 1);
  assert.equal(decoded.n, payload.nodeId);
  assert.equal(decoded.r, payload.relayUrl);
  assert.deepEqual(decoded.a, payload.directAddrs);
  assert.equal(decoded.s, payload.roomSecret);

  // Wrong code rejected
  const wrongCodeKeys = await deriveKeysForBucket(generateShortCode(), bucket);
  assert.throws(() => decryptRoomPayload(wrongCodeKeys, wire));

  // Wrong hour bucket rejected (AAD + different scrypt salt)
  const wrongHourKeys = await deriveKeysForBucket(code, bucket + 1);
  assert.throws(() => decryptRoomPayload(wrongHourKeys, wire));
});

test('BEP 44 publisher pre-publishes next hour in final 5 min and guest resolves previous hour during rollover', async () => {
  const store = createMockDhtStore();
  const baseHour = Math.floor(Date.UTC(2026, 5, 1, 14, 0, 0) / HOUR_MS);
  const nearRolloverMs = (baseHour + 1) * HOUR_MS - 3 * 60 * 1000; // 14:57 UTC
  const afterRolloverMs = (baseHour + 1) * HOUR_MS + 4 * 60 * 1000; // 15:04 UTC

  const code = generateShortCode();
  const nodeId = randomBytes(32).toString('hex');
  const roomSecret = randomBytes(32).toString('hex');
  const statuses = [];

  const publisher = new DhtRoomPublisher({
    createDht: store.createDht,
    now: () => nearRolloverMs,
    onStatus: s => statuses.push(s),
  });

  try {
    const res = await publisher.publish({
      code,
      nodeId,
      relayUrl: 'https://relay.example.com/',
      directAddrs: ['198.51.100.7:51820'],
      roomSecret,
    });
    assert.equal(res.ok, true);
    assert.deepEqual(statuses, ['publishing', 'published']);
    // Published to both current bucket (14:00) and pre-published next bucket (15:00)
    assert.equal(store.map.size, 2);

    // Guest resolves after hour rollover
    const resolved = await resolveShortCode(code, {
      createDht: store.createDht,
      now: () => afterRolloverMs,
    });
    assert.equal(resolved.room, nodeId);
    assert.equal(resolved.key, roomSecret);
    assert.equal(resolved.relay, 'https://relay.example.com/');

    // Also verify guest resolves previous hour bucket when current bucket is missing
    const prevOnlyStore = createMockDhtStore();
    const pubPrev = new DhtRoomPublisher({
      createDht: prevOnlyStore.createDht,
      now: () => baseHour * HOUR_MS + 30 * 60 * 1000, // 14:30 UTC (no pre-publish)
    });
    try {
      await pubPrev.publish({ code, nodeId, relayUrl: '', directAddrs: ['198.51.100.8:4433'], roomSecret });
      assert.equal(prevOnlyStore.map.size, 1);
      const fallback = await resolveShortCode(code, {
        createDht: prevOnlyStore.createDht,
        now: () => afterRolloverMs, // 15:04 UTC
      });
      assert.equal(fallback.room, nodeId);
      assert.equal(fallback.bucket, baseHour);
    } finally {
      await pubPrev.close();
    }
  } finally {
    await publisher.close();
  }
});

test('HostSecurityGate enforces per-peer 3-strike ban, 8-in-60s anti-Sybil circuit breaker, lock room, and 10-knock cap', () => {
  const gate = new HostSecurityGate();
  const t0 = 1_000_000;

  // Per-peer ban after 3 failed proofs
  assert.equal(gate.recordFailure('peer-bad', t0).banned, false);
  assert.equal(gate.recordFailure('peer-bad', t0 + 100).banned, false);
  const third = gate.recordFailure('peer-bad', t0 + 200);
  assert.equal(third.banned, true);
  assert.equal(gate.isBanned('peer-bad'), true);
  assert.deepEqual(gate.canAcceptIncoming('peer-bad', t0 + 500), { ok: false, reason: 'banned' });

  // 5 more failures from distinct unknown peers => 8 total inside 60s => 120s circuit breaker
  let last;
  for (let i = 0; i < 5; i++) {
    last = gate.recordFailure(`sybil-${i}`, t0 + 1000 + i * 100);
  }
  assert.equal(last.circuitBreaker, true);
  assert.equal(last.cooldownSeconds, 120);
  assert.equal(gate.canAcceptIncoming('innocent-new-peer', t0 + 5000).ok, false);
  assert.equal(gate.canAcceptIncoming('innocent-new-peer', t0 + 5000).reason, 'cooldown');
  // Allowed again after 120s cooldown
  assert.equal(gate.canAcceptIncoming('innocent-new-peer', last.cooldownUntil + 1).ok, true);

  // Lock room
  gate.roomLocked = true;
  assert.deepEqual(gate.canAcceptIncoming('another-peer', last.cooldownUntil + 100), { ok: false, reason: 'locked' });
  gate.roomLocked = false;
  assert.equal(gate.canAcceptIncoming('another-peer', last.cooldownUntil + 100).ok, true);

  // 10-knock pending cap
  assert.equal(gate.canAcceptPendingKnock(9), true);
  assert.equal(gate.canAcceptPendingKnock(10), false);
});

test('host peer enforces Lock Room, Knock-to-Join zero-leak isolation, and Rotate Code without disturbing connected guest', async t => {
  const host = startPeer(t);
  const guest1 = startPeer(t);
  const guest2 = startPeer(t);
  const guest3 = startPeer(t);

  host.send({ op: 'start', host: true, local: true, capacity: 6, knockToJoin: true });
  const initialInvite = await host.wait('invite');
  const initialShortCode = await host.wait('shortCode');
  assert.equal(isShortCode(initialShortCode), true);

  // Queue host playlist and roomUrl before guests knock
  host.send({
    op: 'playlist',
    value: {
      revision: 1,
      activeIndex: 0,
      items: [{ id: 'ep1', title: 'Secret Movie.mkv', durationMs: 120000, fileHash: 'a'.repeat(64), size: 1234 }],
    },
  });
  host.send({ op: 'roomUrl', value: { url: 'https://example.com/secret.mp4', title: 'Secret Stream', durationMs: 60000, revision: 1 } });

  // Guest 1 knocks -> must receive ZERO playlist, ZERO roomUrl, ZERO roster while pending
  guest1.send({ op: 'start', host: false, local: true, code: initialInvite });
  await host.wait('request');
  await guest1.wait('waiting');
  await new Promise(r => setTimeout(r, 250));
  const leakedEvents = guest1.events.filter(e => ['playlist', 'roomUrl', 'roster', 'message', 'transfer', 'connected'].includes(e.event));
  assert.equal(leakedEvents.length, 0, `Leaked events to pending peer: ${JSON.stringify(leakedEvents)}`);

  // Host accepts guest1
  host.send({ op: 'accept' });
  const [hEpoch, g1Epoch] = await Promise.all([host.wait('connected'), guest1.wait('connected')]);
  assert.equal(hEpoch, g1Epoch);
  const pl = await guest1.wait('playlist');
  assert.equal(pl.items[0].title, 'Secret Movie.mkv');

  // Lock Room blocks guest2
  host.send({ op: 'security', roomLocked: true });
  guest2.send({ op: 'start', host: false, local: true, code: initialInvite });
  await new Promise(r => setTimeout(r, 450));
  assert.equal(guest2.events.some(e => e.event === 'waiting' || e.event === 'connected'), false);
  host.send({ op: 'security', roomLocked: false });

  // Rotate Room Code keeps guest1 connected, invalidates old invite for guest3, accepts new invite
  host.send({ op: 'rotateCode' });
  const rotatedInvite = await host.wait('invite');
  const rotatedShortCode = await host.wait('shortCode');
  assert.notEqual(rotatedInvite, initialInvite);
  assert.notEqual(rotatedShortCode, initialShortCode);

  const oldParsed = parseInviteCode(initialInvite);
  const newParsed = parseInviteCode(rotatedInvite);
  assert.equal(oldParsed.room, newParsed.room);
  assert.notEqual(oldParsed.key, newParsed.key);

  // Guest1 stays synced on same epoch
  host.send({ op: 'send', value: { epoch: hEpoch, seq: 55, type: 'ping' } });
  const msg = await guest1.wait('message');
  assert.equal(msg.seq, 55);

  // Guest3 using old code fails handshake and triggers no approval prompt
  const reqCountBefore = host.events.filter(e => e.event === 'request').length;
  guest3.send({ op: 'start', host: false, local: true, code: initialInvite });
  await new Promise(r => setTimeout(r, 500));
  const reqCountAfter = host.events.filter(e => e.event === 'request').length;
  assert.equal(reqCountAfter, reqCountBefore);

  // Guest4 using rotated code succeeds
  const guest4 = startPeer(t);
  guest4.send({ op: 'start', host: false, local: true, code: rotatedInvite });
  await host.wait('request');
  host.send({ op: 'accept' });
  const g4Epoch = await guest4.wait('connected');
  assert.ok(g4Epoch);
});

test('TokenBucketLimiter paces outbound bytes accurately and supports live mid-transfer cap changes', async () => {
  const limiter = new TokenBucketLimiter(10); // 10 Mbps = 1,250,000 B/s
  const chunk = 65536;
  const start = performance.now();
  // Consume ~450 KiB (~3.6x initial 125 KiB burst)
  for (let i = 0; i < 7; i++) {
    await limiter.consume(chunk);
  }
  const elapsedMs = performance.now() - start;
  // Expected: ~(7*65536 - 125000) / 1250000 = ~267 ms
  assert.ok(elapsedMs >= 170, `Expected pacing >= 170ms at 10 Mbps, got ${elapsedMs.toFixed(1)}ms`);

  // Live change to Unlimited (0) completes immediately without delay
  limiter.setLimitMbps(0);
  const fastStart = performance.now();
  for (let i = 0; i < 10; i++) {
    await limiter.consume(chunk);
  }
  assert.ok(performance.now() - fastStart < 100, 'Expected immediate consumption when cap set to Unlimited');
});
