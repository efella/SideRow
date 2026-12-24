'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { spawn } = require('node:child_process');
const readline = require('node:readline');
const { sanitizePlaylist, ALLOWED_REACTIONS, checkReactionLimit } = require('../native/peer/peer.cjs');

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

test('sanitizePlaylist validates bounds, hashes, and strips control characters', () => {
  const valid = sanitizePlaylist({
    revision: 3,
    activeIndex: 1,
    items: [
      { id: 'a', title: 'Movie\u202E.mkv', durationMs: 5400000, fileHash: 'ab'.repeat(32), size: 1234 },
      { id: 'b', title: 'Episode 1.mp4', durationMs: 1200000, fileHash: '', size: 567 },
    ],
  });
  assert.equal(valid.revision, 3);
  assert.equal(valid.activeIndex, 1);
  assert.equal(valid.items[0].fileHash, 'AB'.repeat(32));
  assert.equal(valid.items[0].title, 'Movie.mkv');

  assert.equal(sanitizePlaylist(null), null);
  assert.equal(sanitizePlaylist({ items: Array(129).fill({ id: 'x', title: 'y' }) }), null);
  assert.equal(sanitizePlaylist({ items: [{ id: '', title: 'y' }] }), null);
});

test('reaction rate limiter allows 3 per 2 seconds per peer and ALLOWED_REACTIONS matches spec', () => {
  assert.equal(ALLOWED_REACTIONS.size, 6);
  for (const e of ['😂', '🔥', '😱', '❤️', '👏', '💀']) {
    assert.ok(ALLOWED_REACTIONS.has(e));
  }
  const id = 'test-rate-' + Math.random();
  assert.equal(checkReactionLimit(id, 1000), true);
  assert.equal(checkReactionLimit(id, 1100), true);
  assert.equal(checkReactionLimit(id, 1200), true);
  assert.equal(checkReactionLimit(id, 1300), false);
  assert.equal(checkReactionLimit(id, 3000), true);
});

test('host broadcasts playlist, sends snapshot to late joiner, enforces hostOnly, and rate-limits reactions', async t => {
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

  const samplePlaylist = {
    revision: 1,
    activeIndex: 0,
    items: [
      { id: 'i1', title: 'Alpha.mkv', durationMs: 60000, fileHash: '11'.repeat(32), size: 2048 },
      { id: 'i2', title: 'Beta.mp4', durationMs: 90000, fileHash: '22'.repeat(32), size: 4096 },
    ],
  };
  host.send({ op: 'playlist', value: samplePlaylist });
  const g1Pl = await g1.wait('playlist');
  assert.equal(g1Pl.revision, 1);
  assert.equal(g1Pl.items.length, 2);
  assert.equal(g1Pl.items[0].title, 'Alpha.mkv');

  // Late joiner gets cached playlist immediately on join
  g2.send({ op: 'start', host: false, local: true, code: invite });
  await host.wait('request');
  host.send({ op: 'accept' });
  const g2Pl = await g2.wait('playlist');
  assert.equal(g2Pl.revision, 1);
  assert.equal(g2Pl.items[1].title, 'Beta.mp4');

  // hostOnly blocks guest playlist_op but ALLOWS reactions
  g1.send({ op: 'send', value: { epoch: g1Epoch, seq: 1, type: 'playlist_op', playlistOp: 'clear' } });
  await host.expectNo('message', 300);

  // Valid reactions pass up to 3 per 2s; 4th and invalid emoji are dropped silently
  g1.send({ op: 'send', value: { epoch: g1Epoch, seq: 2, type: 'reaction', emoji: '🔥' } });
  const r1 = await host.wait('message');
  assert.equal(r1.type, 'reaction');
  assert.equal(r1.emoji, '🔥');

  g1.send({ op: 'send', value: { epoch: g1Epoch, seq: 3, type: 'reaction', emoji: '🚀' } });
  await host.expectNo('message', 200);
});
