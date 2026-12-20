const assert = require('node:assert/strict');
const { createHash } = require('node:crypto');
const { setTimeout: delay } = require('node:timers/promises');
const { test } = require('node:test');
const { createPreview } = require('../native/peer/preview.cjs');
const { CHUNK } = require('../native/peer/storage.cjs');

async function fixture(t,name='movie.mp4') {
  const chunks = [1, 2, 3, 4, 5].map((value, i) => Buffer.alloc(i === 4 ? 23 : CHUNK, value));
  const movie = Buffer.concat(chunks);
  const hash = data => createHash('sha256').update(data).digest('hex');
  const file = {
    name,
    size: movie.length,
    hash: hash(movie),
    chunks: chunks.map(hash),
  };
  const available = new Set();
  const events = [];
  const preview = await createPreview({ file, threshold: 25, notify: event => events.push(event) });
  t.after(() => preview.close());
  preview.attach({
    has: (fileIndex, index) => fileIndex === 0 && available.has(index),
    async readMovie(index) {
      assert.ok(available.has(index), `unverified chunk ${index} was read`);
      return chunks[index];
    },
  });
  function add(index) {
    available.add(index);
    preview.refresh();
  }
  return { add, available, events, movie, preview, file };
}

async function checkRange(url, movie, range, first, last) {
  const response = await fetch(url, { headers: { Range: range } });
  assert.equal(response.status, 206);
  assert.equal(response.headers.get('content-range'), `bytes ${first}-${last}/${movie.length}`);
  assert.equal(response.headers.get('content-length'), String(last - first + 1));
  assert.deepEqual(Buffer.from(await response.arrayBuffer()), movie.subarray(first, last + 1));
}

test('preview waits for the head, tail, and contiguous threshold', { timeout: 5000 }, async t => {
  const { add, available, events, movie, preview } = await fixture(t);
  add(4);
  assert.equal(events.length, 0);
  add(0);
  assert.equal(events.length, 0);
  available.delete(4);
  preview.refresh();
  add(1);
  assert.equal(events.length, 0);
  add(4);
  assert.equal(events.length, 1);
  assert.equal(events[0].prefix, 2 * CHUNK);
  assert.equal(events[0].size, movie.length);

  const url = new URL(events[0].url);
  assert.equal(url.protocol, 'http:');
  assert.equal(url.hostname, '127.0.0.1');
  const head = await fetch(url, { method: 'HEAD' });
  assert.equal(head.status, 200);
  assert.equal(head.headers.get('accept-ranges'), 'bytes');
  assert.equal(head.headers.get('content-length'), String(movie.length));
  assert.equal((await head.arrayBuffer()).byteLength, 0);

  await checkRange(url, movie, `bytes=${CHUNK - 2}-${CHUNK + 1}`, CHUNK - 2, CHUNK + 1);
  await checkRange(url, movie, `bytes=${movie.length - 4}-`, movie.length - 4, movie.length - 1);
  await checkRange(url, movie, 'bytes=-3', movie.length - 3, movie.length - 1);

  const invalid = await fetch(url, { headers: { Range: `bytes=${movie.length}-` } });
  assert.equal(invalid.status, 416);
  assert.equal(invalid.headers.get('content-range'), `bytes */${movie.length}`);
  await invalid.arrayBuffer();

  const wrongToken = await fetch(new URL('/wrong-token/movie.mp4', url), { method: 'HEAD' });
  assert.ok(wrongToken.status >= 400 && wrongToken.status < 500);
});

test('a range spanning a missing chunk waits for it and prioritizes it', { timeout: 5000 }, async t => {
  const { add, events, movie, preview } = await fixture(t);
  add(0);
  add(1);
  add(4);
  assert.equal(preview.priority(), -1);

  const first = 2 * CHUNK - 2;
  const last = 2 * CHUNK + 1;
  let completed = false;
  const request = checkRange(events[0].url, movie, `bytes=${first}-${last}`, first, last)
    .finally(() => { completed = true; });
  // Keep the rejection handled while waiting for the server to prioritize the range.
  request.catch(() => {});
  for (let attempt = 0; attempt < 100 && !completed && preview.priority() !== 2; attempt++)
    await delay(10);
  assert.equal(preview.priority(), 2);
  assert.equal(completed, false);

  add(2);
  await request;
  assert.equal(preview.priority(), -1);
});


for(const [ext,mime] of Object.entries({mov:'video/quicktime',m4v:'video/mp4',webm:'video/webm',avi:'video/x-msvideo',ts:'video/mp2t',mkv:'video/x-matroska',mp4:'video/mp4'})) {
  test(ext+' validates, orders head and tail, and serves the correct Range type',async t=>{
    const {order,validate}=require('../native/peer/storage.cjs');
    const {file,add,events,movie}=await fixture(t,'Episode.'+ext.toUpperCase());
    const manifest={files:[file]};
    validate(manifest);
    assert.deepEqual(order(manifest),[[0,0],[0,4],[0,1],[0,2],[0,3]]);
    add(0);add(1);
    assert.equal(events.length,0);
    add(4);
    const url=new URL(events[0].url);
    assert.ok(url.pathname.endsWith('.'+ext));
    const head=await fetch(url,{method:'HEAD'});
    assert.equal(head.headers.get('content-type'),mime);
    await checkRange(url,movie,'bytes=-12',movie.length-12,movie.length-1);
  });
}
