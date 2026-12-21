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
  const code = await host.wait('invite');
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
