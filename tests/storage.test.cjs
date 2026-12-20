const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const { test } = require('node:test');
const { CHUNK, validate, prepare, openStore, order } = require('../native/peer/storage.cjs');

async function fixture(t) {
  const artifacts = path.resolve(__dirname, '../artifacts');
  await fs.mkdir(artifacts, { recursive: true });
  const root = await fs.mkdtemp(path.join(artifacts, 'storage-test-'));
  t.after(() => fs.rm(root, { recursive: true, force: true }));
  const movie = Buffer.concat([
    Buffer.alloc(CHUNK, 1),
    Buffer.alloc(CHUNK, 2),
    Buffer.alloc(CHUNK, 3),
    Buffer.alloc(37, 4),
  ]);
  const subtitle = Buffer.from('1\n00:00:00,000 --> 00:00:01,000\nTest\n');
  const moviePath = path.join(root, 'sample.mp4');
  const subtitlePath = path.join(root, 'sample.srt');
  await Promise.all([fs.writeFile(moviePath, movie), fs.writeFile(subtitlePath, subtitle)]);
  const directory = path.join(root, 'receive');
  await fs.mkdir(directory);
  return { directory, manifest: await prepare([moviePath, subtitlePath]), movie, subtitle };
}

test('storage prioritizes subtitles and the ends of the movie', async (t) => {
  const { manifest } = await fixture(t);
  assert.equal(CHUNK, 4 * 1024 * 1024);
  assert.doesNotThrow(() => validate(manifest));
  assert.deepEqual(order(manifest), [[1, 0], [0, 0], [0, 3], [0, 1], [0, 2]]);
});

test('storage validates manifest names, hashes, and chunk counts', async (t) => {
  const { manifest } = await fixture(t);
  const changeMovie = (changes) => ({
    files: [{ ...manifest.files[0], ...changes }, manifest.files[1]],
  });
  for (const name of ['../sample.mp4', '..\\sample.mp4', '/sample.mp4', 'C:\\sample.mp4',
    'NUL.mp4','Com1.mkv','clip:stream.mp4','a.mp4.','movie.exe','movie\u202e.mp4']) {
    assert.throws(() => validate(changeMovie({ name })), name);
  }
  assert.throws(() => validate(changeMovie({ hash: 'z'.repeat(64) })));
  assert.throws(() => validate(changeMovie({ chunks: manifest.files[0].chunks.slice(1) })));
  assert.throws(() => validate(changeMovie({
    chunks: ['short', ...manifest.files[0].chunks.slice(1)],
  })));
});

test('damaged checkpoints are excluded and unsafe links are refused',async t=>{
  const { directory, manifest, movie }=await fixture(t);
  const store=await openStore(directory,manifest);
  await store.put(0,0,movie.subarray(0,CHUNK));
  await store.close();
  const [folder]=await fs.readdir(directory);
  const part=path.join(directory,folder,'.0.part');
  await fs.writeFile(part,'changed');
  const recovered=await openStore(directory,manifest);
  assert.equal(recovered.has(0,0),false);
  await recovered.close();
  const target=path.join(directory,'unrelated');
  await fs.mkdir(target);
  const link=path.join(directory,'other');
  await fs.mkdir(link);
  await fs.symlink(target,path.join(link,folder),process.platform === 'win32' ? 'junction' : 'dir');
  await assert.rejects(openStore(link,manifest),/Unsafe/);
  assert.deepEqual(await fs.readdir(target),[]);
});

test('recovery at a chunk offset above 4 GiB',async t=>{
  const {directory}=await fixture(t);
  const {sha}=require('../native/peer/storage.cjs');
  const i=1025, tail=Buffer.from('tail');
  const chunks=Array(i).fill('0'.repeat(64)).concat(sha(tail));
  const m={files:[{name:'large.mkv',size:i*CHUNK+tail.length,hash:'0'.repeat(64),chunks}]};
  const store=await openStore(directory,m);
  await store.put(0,i,tail);
  await store.close();
  const recovered=await openStore(directory,m);
  assert(recovered.has(0,i));
  assert(!recovered.has(0,1));
  await recovered.close();
});

test('storage resumes out-of-order verified chunks and rejects corrupt data', async (t) => {
  const { directory, manifest, movie, subtitle } = await fixture(t);
  const first = await openStore(directory, manifest);
  try {
    await first.put(0, 3, movie.subarray(3 * CHUNK));
    await assert.rejects(() => first.put(0, 0, Buffer.alloc(CHUNK)));
    assert.equal(first.has(0, 0), false);
  } finally {
    await first.close();
  }

  const resumed = await openStore(directory, manifest);
  try {
    assert.equal(resumed.has(0, 3), true);
    assert.equal(resumed.has(0, 0), false);
    await resumed.put(1, 0, subtitle);
    for (const index of [2, 0, 1]) {
      await resumed.put(0, index, movie.subarray(index * CHUNK, (index + 1) * CHUNK));
    }
    const completed = await resumed.finish();
    assert.equal(completed.length, 2);
    for (const [fileIndex, contents] of [movie, subtitle].entries()) {
      const completedPath = completed.find((item) => path.basename(item) === manifest.files[fileIndex].name);
      assert.ok(completedPath && path.isAbsolute(completedPath));
      assert.deepEqual(await fs.readFile(completedPath), contents);
    }
  } finally {
    await resumed.close();
  }
});
