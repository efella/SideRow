'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { spawn } = require('node:child_process');
const readline = require('node:readline');
const { sanitizeRoomUrl, sanitizePlaylist } = require('../native/peer/peer.cjs');

function startPeer(t) {
  const proc = spawn(process.execPath, ['native/peer/peer.cjs'], { stdio: ['pipe', 'pipe', 'pipe'] });
  t.after(() => { try { proc.kill(); } catch {} });
  const events = [];
  const waiters = [];
  let closed = false;
  readline.createInterface({ input: proc.stdout }).on('line', line => {
    const msg = JSON.parse(line);
    events.push(msg);
    for (let i = waiters.length - 1; i >= 0; i--) {
      if (waiters[i](msg)) waiters.splice(i, 1);
    }
  });
  proc.stdout.on('end', () => { closed = true; });
  return {
    events,
    send: cmd => proc.stdin.write(JSON.stringify(cmd) + '\n'),
    wait(name, timeoutMs = 8000) {
      const idx = events.findIndex(e => e.event === name || (e.event === 'error' && name !== 'error'));
      if (idx >= 0) {
        const [msg] = events.splice(idx, 1);
        if (msg.event === 'error' && name !== 'error') return Promise.reject(Error(msg.value));
        return Promise.resolve(msg.value);
      }
      if (closed) return Promise.reject(Error(`Peer exited before ${name}. Seen: ${JSON.stringify(events)}`));
      return new Promise((resolve, reject) => {
        const timer = setTimeout(() => {
          const w = waiters.indexOf(onMsg);
          if (w >= 0) waiters.splice(w, 1);
          reject(Error(`Timed out waiting for ${name}. Seen: ${JSON.stringify(events.slice(-6))}`));
        }, timeoutMs);
        function onMsg(msg) {
          if (msg.event === name || (msg.event === 'error' && name !== 'error')) {
            clearTimeout(timer);
            const i = events.indexOf(msg);
            if (i >= 0) events.splice(i, 1);
            if (msg.event === 'error' && name !== 'error') reject(Error(msg.value));
            else resolve(msg.value);
            return true;
          }
          return false;
        }
        waiters.push(onMsg);
      });
    },
    expectNo(name, waitMs = 300) {
      const existing = events.findIndex(e => e.event === name);
      if (existing >= 0) return Promise.reject(Error(`Unexpected event ${name}: ${JSON.stringify(events[existing].value)}`));
      return new Promise((resolve, reject) => {
        const timer = setTimeout(() => {
          const w = waiters.indexOf(onMsg);
          if (w >= 0) waiters.splice(w, 1);
          resolve();
        }, waitMs);
        function onMsg(msg) {
          if (msg.event === name) {
            clearTimeout(timer);
            reject(Error(`Unexpected event ${name}: ${JSON.stringify(msg.value)}`));
            return true;
          }
          return false;
        }
        waiters.push(onMsg);
      });
    },
  };
}

test('sanitizeRoomUrl validates scheme, credentials, bounds, and cleans titles', () => {
  const valid = sanitizeRoomUrl({
    url: 'https://example.com/watch?v=123',
    title: 'Demo\u202E Stream',
    durationMs: 90000,
    revision: 2,
  });
  assert.deepEqual(valid, {
    url: 'https://example.com/watch?v=123',
    title: 'Demo Stream',
    durationMs: 90000,
    revision: 2,
  });

  assert.equal(sanitizeRoomUrl({ url: 'javascript:alert(1)', title: 'Bad' }), null);
  assert.equal(sanitizeRoomUrl({ url: 'file:///etc/passwd', title: 'Bad' }), null);
  assert.equal(sanitizeRoomUrl({ url: 'https://user:pass@example.com/v.mp4', title: 'Bad' }), null);
  assert.equal(sanitizeRoomUrl({ url: '--exec=calc', title: 'Bad' }), null);
  assert.equal(sanitizeRoomUrl(null), null);
});

test('sanitizePlaylist accepts valid optional url and rejects unsafe url', () => {
  const ok = sanitizePlaylist({
    revision: 1,
    activeIndex: 0,
    items: [
      { id: 'u1', title: 'Stream', durationMs: 60000, fileHash: '', size: 0, url: 'https://example.com/video.mp4' },
    ],
  });
  assert.equal(ok.items[0].url, 'https://example.com/video.mp4');

  const bad = sanitizePlaylist({
    revision: 1,
    activeIndex: 0,
    items: [
      { id: 'u2', title: 'Unsafe', durationMs: 0, fileHash: '', size: 0, url: 'file:///tmp/x.mp4' },
    ],
  });
  assert.equal(bad, null);
});

test('host broadcasts canonical roomUrl, sends snapshot to late joiner, clears on null, and enforces hostOnly on url_load', async t => {
  const host = startPeer(t);
  const g1 = startPeer(t);
  const g2 = startPeer(t);

  host.send({ op: 'start', host: true, local: true, capacity: 4, hostOnly: true });
  const invite = await host.wait('invite');

  g1.send({ op: 'start', host: false, local: true, code: invite });
  await host.wait('request');
  host.send({ op: 'accept' });
  const [hEpoch, g1Epoch] = await Promise.all([host.wait('connected'), g1.wait('connected')]);
  assert.equal(hEpoch, g1Epoch);

  host.send({
    op: 'roomUrl',
    value: { url: 'https://example.com/watch?v=abc', title: 'Shared Stream', durationMs: 120000, revision: 1 },
  });
  const g1Url = await g1.wait('roomUrl');
  assert.equal(g1Url.url, 'https://example.com/watch?v=abc');
  assert.equal(g1Url.title, 'Shared Stream');
  assert.equal(g1Url.revision, 1);

  // Late joiner immediately receives the active canonical roomUrl
  g2.send({ op: 'start', host: false, local: true, code: invite });
  await host.wait('request');
  host.send({ op: 'accept' });
  const g2Url = await g2.wait('roomUrl');
  assert.equal(g2Url.url, 'https://example.com/watch?v=abc');

  // hostOnly blocks guest url_load frame
  g1.send({ op: 'send', value: { epoch: g1Epoch, seq: 1, type: 'url_load', url: 'https://example.com/hijack' } });
  await host.expectNo('message', 300);

  // Host clearing roomUrl notifies guests
  host.send({ op: 'roomUrl', value: null });
  const cleared = await g1.wait('roomUrl');
  assert.equal(cleared, null);
});
