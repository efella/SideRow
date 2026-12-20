'use strict';
const fs = require('node:fs/promises');
const path = require('node:path');
const assert = require('node:assert/strict');
const {spawn} = require('node:child_process');
const readline = require('node:readline');
const {randomBytes} = require('node:crypto');
const {CHUNK, sha} = require('../native/peer/storage.cjs');

const children = [];
const timeout = setTimeout(() => {
  children.forEach(child => child.kill());
  throw Error('Season transfer timed out');
}, 60000);

function peer() {
  const child = spawn(process.execPath, ['native/peer/peer.cjs'], {stdio:['pipe','pipe','inherit']});
  children.push(child);
  const input = readline.createInterface({input:child.stdout})[Symbol.asyncIterator]();
  const send = msg => {
    if (child.stdin.writable) child.stdin.write(JSON.stringify(msg) + '\n');
  };
  let epoch;
  const timer = setInterval(() => {
    if (epoch) send({op:'send',value:{epoch}});
  }, 600);
  child.on('exit', () => clearInterval(timer));
  return {
    send,
    transfer: (action, options) => send({op:'transfer',action,...options}),
    async wait(type) {
      while (true) {
        const {value, done} = await input.next();
        assert(!done, `Peer exited while waiting for ${type}`);
        const msg = JSON.parse(value);
        if (msg.event === 'connected') epoch = msg.value;
        if (msg.event === 'error') throw Error(msg.value);
        if (msg.event === 'transfer') {
          if (msg.value.state === 'idle' && type !== 'idle') throw Error(msg.value.detail);
          if (msg.value.state === type) return msg.value;
        } else if (msg.event === type) return msg.value;
      }
    }
  };
}

async function subtitles(directory) {
  const contents = [];
  for (const entry of await fs.readdir(directory, {withFileTypes:true})) {
    const file = path.join(directory, entry.name);
    if (entry.isDirectory()) contents.push(...await subtitles(file));
    else if (entry.isFile() && path.extname(file) === '.srt') contents.push(await fs.readFile(file, 'utf8'));
  }
  return contents;
}

(async () => {
  const directory = await fs.mkdtemp(path.resolve('artifacts/season-'));
  const sender = path.join(directory, 'sender');
  const receiver = path.join(directory, 'receiver');
  await Promise.all([fs.mkdir(sender), fs.mkdir(receiver)]);
  const episodes = [];
  for (let index = 0; index < 3; index++) {
    const folder = path.join(sender, String(index));
    await fs.mkdir(folder);
    const video = path.join(folder, 'Episode.'+['avi','MOV','webm'][index]);
    const sub = path.join(folder, 'English.srt');
    const movie = randomBytes(CHUNK + 4096 + index);
    const subtitle = `1\n00:00:00,000 --> 00:00:01,000\nEpisode ${index + 1}\n`;
    await Promise.all([fs.writeFile(video, movie), fs.writeFile(sub, subtitle)]);
    episodes.push({paths:[video, sub], movie, subtitle});
  }
  const reused = path.join(receiver, 'Already downloaded.M4V');
  await fs.copyFile(episodes[2].paths[0], reused);

  const {prepareSeason}=require('../native/peer/season.cjs');
  const listing=await prepareSeason({season:episodes.map(({paths})=>({paths})),start:1});
  assert.deepEqual(listing.manifest.season.map(item=>!!item.files[0].hash),[false,true,false]);
  assert(listing.manifest.season.every(item=>!!item.files[1].hash));

  const a = peer();
  const b = peer();
  a.send({op:'start',host:true,local:true});
  b.send({op:'start',host:false,local:true,code:await a.wait('invite')});
  await a.wait('request');
  a.send({op:'accept'});
  await Promise.all([a.wait('connected'), b.wait('connected')]);

  for (const resume of [false, true]) {
    a.transfer('offer', {season:episodes.map(({paths}) => ({paths})), start:1, cap:0});
    const offer = await b.wait('incoming');
    assert.equal(offer.count, 3);
    assert.equal(offer.subs, 3);
    b.transfer('save', {id:offer.id, directory:receiver, include:true, threshold:25});

    for (const index of [1, 2, 0]) {
      const {files, created, index:actualIndex} = await b.wait('episode');
      assert.equal(actualIndex, index);
      assert.equal(files.length, 2);
      if (index === 1) {
        assert.deepEqual((await subtitles(receiver)).sort(), episodes.map(episode => episode.subtitle).sort());
      }
      if (index === 2) assert.equal(files[0], await fs.realpath(reused));
      const expected = episodes[index];
      assert.equal(sha(await fs.readFile(files[0])), sha(expected.movie));
      assert.equal(await fs.readFile(files[1], 'utf8'), expected.subtitle);
      const expectedCreated = resume ? [] : files.slice(index === 2 ? 1 : 0);
      assert.deepEqual(created.map(file => file.path).sort(), expectedCreated.sort());
      for (const file of created) {
        const bytes = await fs.readFile(file.path);
        assert.equal(file.size, bytes.length);
        assert.equal(file.hash, sha(bytes));
      }
    }
    await Promise.all([b.wait('received'), a.wait('sent')]);
  }
  console.log('PASS season ordering, subtitle priority, file integrity, reuse and resume');
})().finally(() => {
  children.forEach(child => child.kill());
  clearTimeout(timeout);
});
