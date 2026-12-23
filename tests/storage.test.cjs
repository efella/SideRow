const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const { test } = require('node:test');
const {
  CHUNK, MAX_SUBTITLE_SHARE_SIZE, MARKER_FILE, validate, prepare, openStore, openSubtitleStore, order, sha,
  resolveManagedRoot, isValidMarker, planTargetPaths, sanitizeSegment,
} = require('../native/peer/storage.cjs');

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
  return { root, directory, manifest: await prepare([moviePath, subtitlePath]), movie, subtitle };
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
    'NUL.mp4', 'Com1.mkv', 'clip:stream.mp4', 'a.mp4.', 'movie.exe', 'movie\u202e.mp4']) {
    assert.throws(() => validate(changeMovie({ name })), name);
  }
  assert.throws(() => validate(changeMovie({ hash: 'z'.repeat(64) })));
  assert.throws(() => validate(changeMovie({ chunks: manifest.files[0].chunks.slice(1) })));
  assert.throws(() => validate(changeMovie({
    chunks: ['short', ...manifest.files[0].chunks.slice(1)],
  })));
});

test('managed root marker creation, reuse, collision avoidance, and no double-nesting', async (t) => {
  const { directory } = await fixture(t);
  const managed = await resolveManagedRoot(directory, { create: true });
  assert.equal(path.basename(managed), 'WatchTogether');
  assert.equal(await isValidMarker(managed), true);

  // Reuses existing managed folder cleanly.
  assert.equal(await resolveManagedRoot(directory, { create: true }), managed);
  // Does not double-nest when user picks the managed folder itself.
  assert.equal(await resolveManagedRoot(managed, { create: true }), managed);

  // Collision safety when an unrelated folder named WatchTogether already exists.
  const other = path.join(path.dirname(directory), 'other-base');
  await fs.mkdir(path.join(other, 'WatchTogether'), { recursive: true });
  const fallback1 = await resolveManagedRoot(other, { create: true });
  assert.equal(path.basename(fallback1), 'WatchTogether-Downloads');
  assert.equal(await isValidMarker(fallback1), true);
  assert.equal(await isValidMarker(path.join(other, 'WatchTogether')), false);

  // Second unrelated collision picks WatchTogether-2.
  const third = path.join(path.dirname(directory), 'third-base');
  await fs.mkdir(path.join(third, 'WatchTogether'), { recursive: true });
  await fs.mkdir(path.join(third, 'WatchTogether-Downloads'), { recursive: true });
  const fallback2 = await resolveManagedRoot(third, { create: true });
  assert.equal(path.basename(fallback2), 'WatchTogether-2');
  assert.ok(MARKER_FILE.endsWith('.json'));
});

test('clean Movie and Series layouts sanitize illegal chars and organize subtitles/audio', async (t) => {
  const { directory } = await fixture(t);
  assert.equal(sanitizeSegment('CON'), 'Media');
  assert.equal(sanitizeSegment('Sweet Tooth: 1080p WEB-DL x265'), 'Sweet_Tooth');

  const moviePlan = planTargetPaths(directory, '[GRP] Dune.Part.Two.2024.1080p.BluRay.mkv', ['Dune.en.srt', 'Dune.tr.forced.srt', 'Dune.ru.mka']);
  assert.equal(moviePlan.isSeries, false);
  assert.equal(path.relative(directory, moviePlan.videoDest).replaceAll('\\', '/'), 'Movies/Dune_Part_Two_2024/Dune_Part_Two_2024.mkv');
  assert.equal(path.relative(directory, moviePlan.companions[0].dest).replaceAll('\\', '/'), 'Movies/Dune_Part_Two_2024/Dune_Part_Two_2024.en.srt');
  assert.equal(path.relative(directory, moviePlan.companions[1].dest).replaceAll('\\', '/'), 'Movies/Dune_Part_Two_2024/Dune_Part_Two_2024.tr.forced.srt');
  assert.equal(path.relative(directory, moviePlan.companions[2].dest).replaceAll('\\', '/'), 'Movies/Dune_Part_Two_2024/Audio/Dune_Part_Two_2024.ru.mka');

  const seriesPlan = planTargetPaths(directory, 'Sweet.Tooth.S01E04.1080p.WEB-DL.mkv', ['Sweet.Tooth.S01E04.tr.srt', 'Sweet.Tooth.S01E04.en.ac3']);
  assert.equal(seriesPlan.isSeries, true);
  assert.equal(path.relative(directory, seriesPlan.videoDest).replaceAll('\\', '/'), 'Series/Sweet_Tooth/Sweet_Tooth_Season_1/Sweet_Tooth_S01E04.mkv');
  assert.equal(path.relative(directory, seriesPlan.companions[0].dest).replaceAll('\\', '/'), 'Series/Sweet_Tooth/Sweet_Tooth_Season_1/Sweet_Tooth_S01E04.tr.srt');
  assert.equal(path.relative(directory, seriesPlan.companions[1].dest).replaceAll('\\', '/'), 'Series/Sweet_Tooth/Sweet_Tooth_Season_1/Audio/Sweet_Tooth_S01E04.en.ac3');
});

test('same-name different-content movie avoids overwriting via clean suffix', async (t) => {
  const { root, directory, manifest, movie } = await fixture(t);
  const first = await openStore(directory, manifest);
  await first.put(1, 0, Buffer.from('1\n00:00:00,000 --> 00:00:01,000\nTest\n'));
  for (let i = 0; i < manifest.files[0].chunks.length; i++)
    await first.put(0, i, movie.subarray(i * CHUNK, (i + 1) * CHUNK));
  const [firstDest] = await first.finish();
  await first.close();

  const altPath = path.join(root, 'sample.mp4');
  const altBytes = Buffer.alloc(1024, 9);
  await fs.writeFile(altPath, altBytes);
  const altManifest = await prepare([altPath]);
  const second = await openStore(directory, altManifest);
  await second.put(0, 0, altBytes);
  const [secondDest] = await second.finish();
  await second.close();

  assert.notEqual(firstDest, secondDest);
  assert.equal(sha(await fs.readFile(firstDest)), sha(movie));
  assert.equal(sha(await fs.readFile(secondDest)), sha(altBytes));
});

test('damaged checkpoints are excluded and unsafe links are refused', async (t) => {
  const { directory, manifest, movie } = await fixture(t);
  const store = await openStore(directory, manifest);
  await store.put(0, 0, movie.subarray(0, CHUNK));
  const folder = store.folder;
  await store.close();

  const files = await fs.readdir(folder);
  const partName = files.find(f => f.endsWith('.0.part'));
  assert.ok(partName, 'expected hash-scoped .0.part file');
  await fs.writeFile(path.join(folder, partName), 'changed');
  const recovered = await openStore(directory, manifest);
  assert.equal(recovered.has(0, 0), false);
  await recovered.close();

  const target = path.join(directory, 'unrelated');
  await fs.mkdir(target);
  const link = path.join(directory, 'other');
  await fs.mkdir(path.join(link, 'WatchTogether'), { recursive: true });
  await fs.writeFile(path.join(link, 'WatchTogether', MARKER_FILE), JSON.stringify({ app: 'WatchTogether', version: 1 }));
  await fs.mkdir(path.join(link, 'WatchTogether', 'Movies'), { recursive: true });
  await fs.symlink(target, path.join(link, 'WatchTogether', 'Movies', 'sample'), process.platform === 'win32' ? 'junction' : 'dir');
  await assert.rejects(openStore(link, manifest), /Unsafe/);
  assert.deepEqual(await fs.readdir(target), []);
});

test('recovery at a chunk offset above 4 GiB', async (t) => {
  const { directory } = await fixture(t);
  const i = 1025, tail = Buffer.from('tail');
  const chunks = Array(i).fill('0'.repeat(64)).concat(sha(tail));
  const m = { files: [{ name: 'large.mkv', size: i * CHUNK + tail.length, hash: '0'.repeat(64), chunks }] };
  const store = await openStore(directory, m);
  await store.put(0, i, tail);
  await store.close();
  const recovered = await openStore(directory, m);
  assert(recovered.has(0, i));
  assert(!recovered.has(0, 1));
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
    assert.ok(completed[0].includes(path.join('WatchTogether', 'Movies', 'sample', 'sample.mp4')));
    assert.deepEqual(await fs.readFile(completed[0]), movie);
    assert.deepEqual(await fs.readFile(completed[1]), subtitle);
  } finally {
    await resumed.close();
  }
});

test('subOnly subtitle storage allows valid subtitles and rejects traversal, invalid extensions, and >25 MiB', async (t) => {
  const { root } = await fixture(t);
  const subDir = path.join(root, 'received-subtitles');
  const subBytes = Buffer.from('1\n00:00:00,000 --> 00:00:02,000\nShared subtitle\n');

  for (const ext of ['.srt', '.ass', '.ssa', '.vtt']) {
    const filePath = path.join(root, `shared${ext}`);
    await fs.writeFile(filePath, subBytes);
    const manifest = await prepare([filePath], () => {}, [], false, { subOnly: true });
    assert.equal(manifest.subOnly, true);
    assert.equal(manifest.files.length, 1);
    assert.doesNotThrow(() => validate(manifest));
    const store = await openSubtitleStore(subDir, manifest);
    try {
      await store.put(0, 0, subBytes);
      const [saved] = await store.finish();
      assert.equal(path.dirname(saved), await fs.realpath(subDir));
      assert.deepEqual(await fs.readFile(saved), subBytes);
    } finally {
      await store.close();
    }
  }

  for (const badName of ['../evil.srt', '..\\evil.srt', '/etc/evil.srt', 'C:\\evil.srt', 'CON.srt', 'evil.exe', 'movie.mkv']) {
    const fakeManifest = {
      subOnly: true,
      files: [{ name: badName, size: subBytes.length, hash: sha(subBytes), chunks: [sha(subBytes)] }],
    };
    assert.throws(() => validate(fakeManifest), badName);
  }

  const oversize = {
    subOnly: true,
    files: [{ name: 'huge.srt', size: MAX_SUBTITLE_SHARE_SIZE + 1, hash: '0'.repeat(64), chunks: Array(7).fill('0'.repeat(64)) }],
  };
  assert.throws(() => validate(oversize), 'rejects >25 MiB');
});

test('prepare and validate accept 32 sidecars including non-ASCII Turkish names and reject 33', async (t) => {
  const { root } = await fixture(t);
  const videoPath = path.join(root, 'Şölen.S02E01.1080p.mkv');
  await fs.writeFile(videoPath, Buffer.alloc(1024, 5));
  const exts = ['.srt', '.ass', '.vtt'];
  const sidecars = [];
  const names = ['Şölen.S02E01.1080p.mkv'];
  for (let i = 1; i <= 33; i++) {
    const ext = exts[i % exts.length];
    const name = i === 1
      ? `Şölen.S02E01.İngilizce${ext}`
      : `Şölen.S02E01.${i}.sub${ext}`;
    const p = path.join(root, name);
    await fs.writeFile(p, '1\n00:00:00,000 --> 00:00:01,000\nLine\n');
    sidecars.push(p);
    names.push(name);
  }

  const okManifest = await prepare([videoPath, ...sidecars.slice(0, 32)], () => {}, names.slice(0, 33));
  assert.equal(okManifest.files.length, 33);
  assert.doesNotThrow(() => validate(okManifest));

  await assert.rejects(
    () => prepare([videoPath, ...sidecars], () => {}, names),
    /Invalid transfer metadata/
  );
});

test('large file (>1/2/4 GiB) and 8-episode season (>8 GiB) manifests validate cleanly', () => {
  const { summary } = require('../native/peer/season.cjs');
  const GiB = 1024 ** 3;
  const zeroHash = '0'.repeat(64);
  for (const size of [Math.round(1.05 * GiB), 2 * GiB + 512, 4 * GiB + CHUNK + 13]) {
    const chunks = Array(Math.ceil(size / CHUNK)).fill(zeroHash);
    assert.doesNotThrow(() => validate({ files: [{ name: 'Show.S02E01.mkv', size, hash: zeroHash, chunks }] }));
  }

  const startSize = Math.round(1.05 * GiB);
  const startEntry = {
    files: [
      { name: 'Show.S02E01.mkv', size: startSize, hash: zeroHash, chunks: Array(Math.ceil(startSize / CHUNK)).fill(zeroHash) },
      { name: 'Show.S02E01.1.tr.srt', size: 1024, hash: zeroHash, chunks: [zeroHash] },
    ],
  };
  const season = [startEntry];
  for (let ep = 2; ep <= 8; ep++) {
    const epSize = Math.round((1.05 + ep * 0.1) * GiB);
    season.push({
      files: [
        { name: `Show.S02E0${ep}.mkv`, size: epSize },
        { name: `Show.S02E0${ep}.1.tr.srt`, size: 1024, hash: zeroHash, chunks: [zeroHash] },
      ],
    });
  }
  const info = summary({ season, start: 0, incremental: 1 });
  assert.equal(info.episodes.length, 8);
  assert.equal(info.subs, 8);
  assert.ok(info.size > 8 * GiB);
  assert.equal(info.files.length, 16);
});
