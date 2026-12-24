'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const dgram = require('node:dgram');
const { spawn } = require('node:child_process');
const readline = require('node:readline');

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

function getFreeUdpPort() {
  return new Promise((resolve, reject) => {
    const s = dgram.createSocket('udp4');
    s.on('error', reject);
    s.bind(0, '0.0.0.0', () => {
      const port = s.address().port;
      s.close(() => resolve(port));
    });
  });
}

test('host binds to custom UDP port and guest connects directly', async t => {
  const port = await getFreeUdpPort();
  const host = startPeer(t);
  const guest = startPeer(t);

  host.send({ op: 'start', host: true, local: true, hostPort: port });
  const code = await host.wait('invite');
  const payload = JSON.parse(Buffer.from(code.slice(4), 'base64url').toString());
  assert.ok(payload.addrs.some(a => a.endsWith(`:${port}`)), `Expected port ${port} in ${JSON.stringify(payload.addrs)}`);

  guest.send({ op: 'start', host: false, local: true, code });
  await host.wait('request');
  host.send({ op: 'accept' });
  const [hEpoch, gEpoch] = await Promise.all([host.wait('connected'), guest.wait('connected')]);
  assert.equal(hEpoch, gEpoch);
});

test('host emits portInUse and clear error when UDP port is already occupied', async t => {
  const blocker = dgram.createSocket('udp4');
  await new Promise(resolve => blocker.bind(0, '0.0.0.0', resolve));
  t.after(() => new Promise(resolve => blocker.close(resolve)));
  const occupied = blocker.address().port;

  const host = startPeer(t);
  host.send({ op: 'start', host: true, local: true, hostPort: occupied });
  const info = await host.wait('portInUse');
  assert.equal(info.port, occupied);
  const err = await host.wait('error');
  assert.match(err, new RegExp(String(occupied)));
});

test('custom loopback relay URL is embedded in invite and rejected for non-loopback HTTP', async t => {
  const host = startPeer(t);
  const relayUrl = 'http://127.0.0.1:3340/';
  host.send({ op: 'start', host: true, local: false, relay: relayUrl, portMapping: false });
  const code = await host.wait('invite', 10000);
  const payload = JSON.parse(Buffer.from(code.slice(4), 'base64url').toString());
  assert.equal(payload.relay, relayUrl);
  assert.equal(payload.hint, relayUrl);

  const bad = startPeer(t);
  bad.send({ op: 'start', host: true, local: false, relay: 'http://relay.example.com/' });
  const err = await bad.wait('error');
  assert.ok(err.length > 0);
});

test('invalid custom host port is rejected cleanly', async t => {
  const bad = startPeer(t);
  bad.send({ op: 'start', host: true, local: true, hostPort: 80 });
  const err = await bad.wait('error');
  assert.ok(err.length > 0);
});

const { parseInviteCode, redactInvites } = require('../native/peer/peer.cjs');

function encodeSr1Compact({ room, key, expiresSec, relay = '', isHttp = false, flagsOverride = null, extraBytes = 0 }) {
  const relayBuf = relay ? Buffer.from(relay, 'utf8') : null;
  const len = (relayBuf ? 70 + relayBuf.length : 69) + extraBytes;
  const buf = Buffer.alloc(len);
  let flags = 1;
  if (relayBuf) flags |= 0x08;
  if (isHttp) flags |= 0x10;
  buf[0] = flagsOverride !== null ? flagsOverride : flags;
  Buffer.from(room, 'hex').copy(buf, 1);
  Buffer.from(key, 'hex').copy(buf, 33);
  buf.writeUInt32BE(expiresSec, 65);
  if (relayBuf) {
    buf[69] = relayBuf.length;
    relayBuf.copy(buf, 70);
  }
  return 'SR1-' + buf.toString('base64url');
}

test('SR1 compact invite decodes identically to full JSON SR1 invite for default and short custom relays', () => {
  const room = '0123456789abcdef'.repeat(4);
  const key = 'fedcba9876543210'.repeat(4);
  const expiresSec = Math.floor((Date.now() + 600_000) / 1000);
  const expiresMs = expiresSec * 1000;

  const sr1Full = 'SR1-' + Buffer.from(JSON.stringify({ room, key, expires: expiresMs, addrs: [], hint: null })).toString('base64url');
  const sr1Compact = encodeSr1Compact({ room, key, expiresSec });
  assert.equal(sr1Compact.length, 96);
  const p1 = parseInviteCode(sr1Full);
  const p2 = parseInviteCode(sr1Compact);
  assert.deepEqual(p2, { room: p1.room, key: p1.key, expires: p1.expires, addrs: [], relay: '', hint: null });

  const sr1Https = encodeSr1Compact({ room, key, expiresSec, relay: 'r.example.com', isHttp: false });
  assert.ok(sr1Https.length <= 128);
  const pHttps = parseInviteCode(sr1Https);
  assert.equal(pHttps.room, room);
  assert.equal(pHttps.key, key);
  assert.equal(pHttps.expires, expiresMs);
  assert.equal(pHttps.relay, 'https://r.example.com/');
  assert.equal(pHttps.hint, 'https://r.example.com/');
  assert.deepEqual(pHttps.addrs, []);

  const sr1Http = encodeSr1Compact({ room, key, expiresSec, relay: '127.0.0.1:3340', isHttp: true });
  assert.ok(sr1Http.length <= 128);
  const pHttp = parseInviteCode(sr1Http);
  assert.equal(pHttp.relay, 'http://127.0.0.1:3340/');
  assert.equal(pHttp.hint, 'http://127.0.0.1:3340/');
});

test('SR1 rejects legacy prefixes, expired, corrupt, oversized, bad-flag, and non-loopback HTTP invites', () => {
  const room = '11'.repeat(32);
  const key = '22'.repeat(32);
  const futureSec = Math.floor((Date.now() + 600_000) / 1000);
  const pastSec = Math.floor((Date.now() - 60_000) / 1000);

  const legacyFull = 'WT1-' + Buffer.from(JSON.stringify({ room, key, expires: futureSec * 1000, addrs: [] })).toString('base64url');
  const legacyCompact = 'WT2-' + encodeSr1Compact({ room, key, expiresSec: futureSec }).slice(4);
  assert.throws(() => parseInviteCode(legacyFull));
  assert.throws(() => parseInviteCode(legacyCompact));

  assert.throws(() => parseInviteCode(encodeSr1Compact({ room, key, expiresSec: pastSec })));
  assert.throws(() => parseInviteCode(encodeSr1Compact({ room, key, expiresSec: futureSec, flagsOverride: 2 })));
  assert.throws(() => parseInviteCode(encodeSr1Compact({ room, key, expiresSec: futureSec, flagsOverride: 0x21 })));
  assert.throws(() => parseInviteCode(encodeSr1Compact({ room, key, expiresSec: futureSec, flagsOverride: 0x11 })));
  assert.throws(() => parseInviteCode(encodeSr1Compact({ room, key, expiresSec: futureSec, extraBytes: 1 })));
  assert.throws(() => parseInviteCode(encodeSr1Compact({ room, key, expiresSec: futureSec, relay: 'example.com', isHttp: true })));
  assert.throws(() => parseInviteCode('SR1-' + 'A'.repeat(125)));
  assert.throws(() => parseInviteCode('SR1-not!valid'));
  assert.throws(() => parseInviteCode(encodeSr1Compact({ room, key, expiresSec: futureSec }).slice(0, -4)));

  const sr1Full = 'SR1-' + Buffer.from(JSON.stringify({ room, key, expires: futureSec * 1000, addrs: [] })).toString('base64url');
  const sr1Compact = encodeSr1Compact({ room, key, expiresSec: futureSec });
  const redacted = redactInvites(`failed with ${sr1Full} and ${sr1Compact}`);
  assert.ok(!redacted.includes(sr1Full.slice(4)));
  assert.ok(!redacted.includes(sr1Compact.slice(4)));
  assert.equal(redacted, 'failed with SR1-[redacted] and SR1-[redacted]');
});

test('spawned peer accepts valid compact SR1 invite and rejects expired compact SR1 invite', async t => {
  const room = '33'.repeat(32);
  const key = '44'.repeat(32);
  const futureSec = Math.floor((Date.now() + 600_000) / 1000);
  const pastSec = Math.floor((Date.now() - 60_000) / 1000);

  const guest = startPeer(t);
  guest.send({ op: 'start', host: false, local: true, code: encodeSr1Compact({ room, key, expiresSec: futureSec }) });
  const selfId = await guest.wait('self');
  assert.match(selfId, /^[0-9a-f]{64}$/);

  const bad = startPeer(t);
  bad.send({ op: 'start', host: false, local: true, code: encodeSr1Compact({ room, key, expiresSec: pastSec }) });
  const err = await bad.wait('error');
  assert.ok(err.length > 0);
});

test('renewInvite extends TTL without disconnecting guest and allows a second guest to join via compact SR1', async t => {
  const host = startPeer(t);
  const guest1 = startPeer(t);
  const guest2 = startPeer(t);

  host.send({ op: 'start', host: true, local: true, capacity: 4 });
  const sr1First = await host.wait('invite');
  const firstPayload = parseInviteCode(sr1First);

  guest1.send({ op: 'start', host: false, local: true, code: sr1First });
  await host.wait('request');
  host.send({ op: 'accept' });
  const [hEpoch1, g1Epoch] = await Promise.all([host.wait('connected'), guest1.wait('connected')]);
  assert.equal(hEpoch1, g1Epoch);

  await new Promise(r => setTimeout(r, 1100));
  host.send({ op: 'renewInvite' });
  const sr1Renewed = await host.wait('invite');
  const renewedPayload = parseInviteCode(sr1Renewed);
  assert.equal(renewedPayload.room, firstPayload.room);
  assert.equal(renewedPayload.key, firstPayload.key);
  assert.ok(renewedPayload.expires > firstPayload.expires, 'Expected renewed invite to have a newer expires timestamp');

  // Verify existing guest stays connected on the same epoch.
  host.send({ op: 'send', value: { epoch: hEpoch1, seq: 99, type: 'ping' } });
  const msg = await guest1.wait('message');
  assert.equal(msg.epoch, hEpoch1);
  assert.equal(msg.seq, 99);

  // Verify renewed compact SR1 ticket round-trips cleanly.
  const sr1CompactRenewed = encodeSr1Compact({
    room: renewedPayload.room,
    key: renewedPayload.key,
    expiresSec: Math.floor(renewedPayload.expires / 1000),
  });
  assert.equal(sr1CompactRenewed.length, 96);
  const parsedCompact = parseInviteCode(sr1CompactRenewed);
  assert.equal(parsedCompact.room, renewedPayload.room);
  assert.equal(parsedCompact.key, renewedPayload.key);
  assert.equal(parsedCompact.expires, Math.floor(renewedPayload.expires / 1000) * 1000);

  // Offline/local second guest joins using renewed invite without disconnecting guest1.
  guest2.send({ op: 'start', host: false, local: true, code: sr1Renewed });
  await host.wait('request');
  host.send({ op: 'accept' });
  const [g2Epoch, joinedGuest2] = await Promise.all([guest2.wait('connected'), host.wait('joined')]);
  assert.equal(joinedGuest2.epoch, g2Epoch);
  assert.ok(joinedGuest2.peerId);

  host.send({ op: 'send', value: { epoch: hEpoch1, seq: 100, type: 'ping' } });
  const [g1Ping, g2Ping] = await Promise.all([guest1.wait('message'), guest2.wait('message')]);
  assert.equal(g1Ping.seq, 100);
  assert.equal(g2Ping.seq, 100);

  // Online compact SR1 dial test against n0 relay (local runs only; skipped in CI to avoid external network flake).
  if (!process.env.CI) {
    const onlineHost = startPeer(t);
    const onlineGuest = startPeer(t);
    onlineHost.send({ op: 'start', host: true, local: false, capacity: 4 });
    const onlineSr1 = await onlineHost.wait('invite', 10000);
    const onlineParsed = parseInviteCode(onlineSr1);
    if (onlineParsed.hint) {
      await new Promise(r => setTimeout(r, 1100));
      onlineHost.send({ op: 'renewInvite' });
      const onlineRenewed = parseInviteCode(await onlineHost.wait('invite'));
      assert.ok(onlineRenewed.expires > onlineParsed.expires);
      const onlineCompact = encodeSr1Compact({
        room: onlineRenewed.room,
        key: onlineRenewed.key,
        expiresSec: Math.floor(onlineRenewed.expires / 1000),
      });
      onlineGuest.send({ op: 'start', host: false, local: false, code: onlineCompact });
      await onlineHost.wait('request', 15000);
      onlineHost.send({ op: 'accept' });
      const [ohEpoch, ogEpoch] = await Promise.all([onlineHost.wait('connected', 15000), onlineGuest.wait('connected', 15000)]);
      assert.equal(ohEpoch, ogEpoch);
    }
  }
});

test('subOnly subtitle transfer works both directions over siderow/files/1 and rejects invalid files safely', async t => {
  const fs = require('node:fs/promises');
  const os = require('node:os');
  const path = require('node:path');
  const tmp = await fs.mkdtemp(path.join(os.tmpdir(), 'sr-sub-net-'));
  t.after(() => fs.rm(tmp, { recursive: true, force: true }));

  const hostSub = path.join(tmp, 'host.en.srt');
  const guestSub = path.join(tmp, 'guest.tr.ass');
  const badExt = path.join(tmp, 'bad.exe');
  const hostRecv = path.join(tmp, 'host-recv');
  const guestRecv = path.join(tmp, 'guest-recv');
  await fs.writeFile(hostSub, '1\n00:00:00,000 --> 00:00:02,000\nFrom host\n');
  await fs.writeFile(guestSub, '[Script Info]\nTitle: From guest\n');
  await fs.writeFile(badExt, 'MZbad');

  const host = startPeer(t);
  const guest = startPeer(t);

  host.send({ op: 'start', host: true, local: true, capacity: 4 });
  const code = await host.wait('invite');
  guest.send({ op: 'start', host: false, local: true, code });
  await host.wait('request');
  host.send({ op: 'accept' });
  const [hEpoch, gEpoch] = await Promise.all([host.wait('connected'), guest.wait('connected')]);
  assert.equal(hEpoch, gEpoch);

  // Host -> Guest subOnly transfer
  host.send({ op: 'transfer', action: 'offer', subOnly: true, paths: [hostSub], names: ['host.en.srt'] });
  const guestIncoming = await guest.wait('transfer');
  assert.equal(guestIncoming.subOnly, true);
  assert.equal(guestIncoming.state, 'incoming');
  assert.equal(guestIncoming.title, 'host.en.srt');
  guest.send({ op: 'transfer', action: 'save', directory: guestRecv, id: guestIncoming.id, include: false, threshold: 0 });
  let hDone, gDone;
  while (!hDone) {
    const ev = await host.wait('transfer');
    if (ev.subOnly && ev.state === 'sent') hDone = ev;
  }
  while (!gDone) {
    const ev = await guest.wait('transfer');
    if (ev.subOnly && ev.state === 'received') gDone = ev;
  }
  assert.equal(gDone.files.length, 1);
  assert.deepEqual(await fs.readFile(gDone.files[0]), await fs.readFile(hostSub));

  // Guest -> Host subOnly transfer
  guest.send({ op: 'transfer', action: 'offer', subOnly: true, paths: [guestSub], names: ['guest.tr.ass'] });
  let hostIncoming;
  while (!hostIncoming) {
    const ev = await host.wait('transfer');
    if (ev.subOnly && ev.state === 'incoming') hostIncoming = ev;
  }
  assert.equal(hostIncoming.title, 'guest.tr.ass');
  host.send({ op: 'transfer', action: 'save', peerId: hostIncoming.fromPeerId, directory: hostRecv, id: hostIncoming.id, include: false, threshold: 0 });
  let hRecv, gSent;
  while (!hRecv) {
    const ev = await host.wait('transfer');
    if (ev.subOnly && ev.state === 'received') hRecv = ev;
  }
  while (!gSent) {
    const ev = await guest.wait('transfer');
    if (ev.subOnly && ev.state === 'sent') gSent = ev;
  }
  assert.equal(hRecv.files.length, 1);
  assert.deepEqual(await fs.readFile(hRecv.files[0]), await fs.readFile(guestSub));

  // Invalid extension offer is rejected without disconnecting the room.
  host.send({ op: 'transfer', action: 'offer', subOnly: true, paths: [badExt], names: ['bad.exe'] });
  let rejected;
  while (!rejected) {
    const ev = await host.wait('transfer');
    if (ev.subOnly && ev.state === 'idle') rejected = ev;
  }
  assert.match(rejected.detail, /Unsafe|unsupported/i);

  host.send({ op: 'send', value: { epoch: hEpoch, seq: 77, type: 'ping' } });
  const ping = await guest.wait('message');
  assert.equal(ping.seq, 77);
});

test('createBulk sets subOnly:false on normal video and season offers and subOnly:true for subtitles', async t => {
  const fs = require('node:fs/promises');
  const os = require('node:os');
  const path = require('node:path');
  const { createBulk } = require('../native/peer/bulk.cjs');
  const tmp = await fs.mkdtemp(path.join(os.tmpdir(), 'sr-offer-wire-'));
  t.after(() => fs.rm(tmp, { recursive: true, force: true }));

  const ep1 = path.join(tmp, 'Show.S02E01.mkv');
  const ep2 = path.join(tmp, 'Show.S02E02.mkv');
  const sub = path.join(tmp, 'Show.S02E01.tr.srt');
  await fs.writeFile(ep1, Buffer.alloc(1024, 1));
  await fs.writeFile(ep2, Buffer.alloc(1024, 2));
  await fs.writeFile(sub, '1\n00:00:00,000 --> 00:00:01,000\nHi\n');

  async function captureOffer(cmd) {
    const packets = [];
    const events = [];
    let resolveOffer;
    const offered = new Promise((resolve, reject) => {
      resolveOffer = resolve;
      setTimeout(() => reject(Error(`No offer emitted; events=${JSON.stringify(events)}`)), 5000).unref();
    });
    const bulk = createBulk(
      (event, value) => {
        events.push({ event, value });
        if (event === 'transfer' && value.state === 'idle' && value.detail) {
          resolveOffer({ failed: value.detail });
        }
      },
      packet => {
        packets.push(packet);
        if (packet.kind === 'offer') resolveOffer(packet);
      },
      () => ({ local: true, relay: '', autoAllowRelayTransfers: false, peerId: 'peer-a' }),
    );
    bulk.connected();
    bulk.command(cmd);
    const result = await offered;
    bulk.cancel();
    return result;
  }

  const videoOffer = await captureOffer({ action: 'offer', paths: [ep1, sub], names: ['Show.S02E01.mkv', 'Show.S02E01.1.tr.srt'] });
  assert.equal(videoOffer.kind, 'offer');
  assert.equal(videoOffer.subOnly, false, `Expected subOnly:false on video offer: ${JSON.stringify(videoOffer)}`);

  const seasonOffer = await captureOffer({
    action: 'offer',
    start: 0,
    season: [
      { paths: [ep1, sub], names: ['Show.S02E01.mkv', 'Show.S02E01.1.tr.srt'] },
      { paths: [ep2], names: ['Show.S02E02.mkv'] },
    ],
  });
  assert.equal(seasonOffer.kind, 'offer');
  assert.equal(seasonOffer.count, 2);
  assert.equal(seasonOffer.subOnly, false, `Expected subOnly:false on season offer: ${JSON.stringify(seasonOffer)}`);

  const subOffer = await captureOffer({ action: 'offer', subOnly: true, paths: [sub], names: ['Show.S02E01.tr.srt'] });
  assert.equal(subOffer.kind, 'offer');
  assert.equal(subOffer.subOnly, true);
});

test('single episode with 32 Turkish/non-ASCII sidecars transfers cleanly and 8-episode season offer succeeds', async t => {
  const fs = require('node:fs/promises');
  const os = require('node:os');
  const path = require('node:path');
  const tmp = await fs.mkdtemp(path.join(os.tmpdir(), 'sr-bulk-reg-'));
  t.after(() => fs.rm(tmp, { recursive: true, force: true }));

  const epDir = path.join(tmp, 'src');
  const recvDir1 = path.join(tmp, 'recv1');
  const recvDir2 = path.join(tmp, 'recv2');
  await fs.mkdir(epDir, { recursive: true });
  await fs.mkdir(recvDir1, { recursive: true });
  await fs.mkdir(recvDir2, { recursive: true });

  const ep1 = path.join(epDir, 'Şölen.S02E01.mkv');
  await fs.writeFile(ep1, Buffer.alloc(4096, 7));
  const paths32 = [ep1];
  const names32 = ['Şölen.S02E01.mkv'];
  for (let i = 1; i <= 32; i++) {
    const ext = i % 3 === 0 ? '.vtt' : i % 2 === 0 ? '.ass' : '.srt';
    const name = i === 1 ? `Şölen.S02E01.1.tr${ext}` : `Şölen.S02E01.${i}.en${ext}`;
    const p = path.join(epDir, name);
    await fs.writeFile(p, `1\n00:00:00,000 --> 00:00:01,000\nSub ${i}\n`);
    paths32.push(p);
    names32.push(name);
  }

  const host = startPeer(t);
  const guest = startPeer(t);
  host.send({ op: 'start', host: true, local: true, capacity: 4 });
  const code = await host.wait('invite');
  guest.send({ op: 'start', host: false, local: true, code });
  await host.wait('request');
  host.send({ op: 'accept' });
  await Promise.all([host.wait('connected'), guest.wait('connected')]);

  // 1) Single episode with 32 sidecars
  host.send({ op: 'transfer', action: 'offer', paths: paths32, names: names32 });
  let incoming1;
  while (!incoming1) {
    const ev = await guest.wait('transfer');
    if (ev.state === 'incoming') incoming1 = ev;
    if (ev.state === 'idle' && ev.detail) throw Error(`Single offer rejected: ${ev.detail}`);
  }
  assert.equal(incoming1.subs, 32);
  assert.equal(incoming1.title, 'Şölen.S02E01.mkv');
  guest.send({ op: 'transfer', action: 'save', directory: recvDir1, id: incoming1.id, include: true, threshold: 0 });
  let hSent1, gRecv1;
  while (!hSent1) {
    const ev = await host.wait('transfer');
    if (ev.state === 'sent') hSent1 = ev;
    if (ev.state === 'idle' && ev.detail) throw Error(`Host transfer failed: ${ev.detail}`);
  }
  while (!gRecv1) {
    const ev = await guest.wait('transfer');
    if (ev.state === 'received') gRecv1 = ev;
    if (ev.state === 'idle' && ev.detail) throw Error(`Guest transfer failed: ${ev.detail}`);
  }
  assert.equal(gRecv1.files.length, 33);

  // 2) 8-episode season offer (S02E01..S02E08) with sidecars
  const season = [];
  for (let ep = 1; ep <= 8; ep++) {
    const epPath = path.join(epDir, `Show.S02E0${ep}.mkv`);
    const subPath = path.join(epDir, `Show.S02E0${ep}.1.tr.srt`);
    await fs.writeFile(epPath, Buffer.alloc(1024 + ep, ep));
    await fs.writeFile(subPath, `1\n00:00:00,000 --> 00:00:01,000\nEp ${ep}\n`);
    season.push({ paths: [epPath, subPath], names: [`Show.S02E0${ep}.mkv`, `Show.S02E0${ep}.1.tr.srt`] });
  }
  host.send({ op: 'transfer', action: 'offer', season, start: 0 });
  let incoming2;
  while (!incoming2) {
    const ev = await guest.wait('transfer');
    if (ev.state === 'incoming') incoming2 = ev;
    if (ev.state === 'idle' && ev.detail) throw Error(`Season offer rejected: ${ev.detail}`);
  }
  assert.equal(incoming2.count, 8);
  assert.equal(incoming2.subs, 8);
  guest.send({ op: 'transfer', action: 'cancel', id: incoming2.id });
});
