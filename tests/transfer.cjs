'use strict';
const fs=require('node:fs/promises');
const path=require('node:path');
const assert=require('node:assert/strict');
const {spawn}=require('node:child_process');
const readline=require('node:readline');
const {randomBytes}=require('node:crypto');
const {setTimeout:sleep}=require('node:timers/promises');
const {CHUNK,sha}=require('../native/peer/storage.cjs');
const children=[];
function stopPeers() {
  for (const {p,timer} of children) {
    clearInterval(timer);
    p.kill();
  }
}
const timeout=setTimeout(()=>{stopPeers();throw Error('timeout');},60000);
function peer(label) {
  const p=spawn(process.execPath,['native/peer/peer.cjs'],{stdio:['pipe','pipe','inherit']});
  const input=readline.createInterface({input:p.stdout})[Symbol.asyncIterator]();
  const send=msg=>{if(p.stdin.writable)p.stdin.write(JSON.stringify(msg)+'\n');};
  const timer=setInterval(()=>{if(epoch)send({op:'send',value:{epoch}});},600);
  children.push({p,timer});
  p.on('exit',()=>clearInterval(timer));
  // An already queued heartbeat can finish after the child was terminated.
  p.stdin.on('error',error=>{if (!p.killed || error.code!=='EPIPE') throw error;});
  let epoch;
  return {send,transfer:(action,more)=>send({op:'transfer',action,...more}),
    async wait(type,filter=()=>true) {
      while(true) {
        const {value,done}=await input.next();assert(!done);
        const msg=JSON.parse(value);
        if(msg.event==='connected') epoch=msg.value;
        if(msg.event==='error') throw Error(msg.value);
        if(msg.event==='transfer') {
          const s=msg.value;
          console.log(label,s.state,s.done,s.route,s.detail);
          if(s.state==='idle' && type!=='idle') throw Error(s.detail);
          if(type===s.state && filter(s)) return s;
        } else if(msg.event===type) return msg.value;
      }
    }};
}
(async()=>{
  const dir=await fs.mkdtemp(path.resolve('artifacts/transfer-'));
  const video=path.join(dir,'sample.mkv'), sub=path.join(dir,'Français.srt');
  const data=randomBytes(CHUNK*3+98765);
  await fs.writeFile(video,data);
  await fs.writeFile(sub,'Subtitle test');
  const a=peer('sender'),b=peer('receiver');
  a.send({op:'start',host:true,local:true});
  b.send({op:'start',host:false,local:true,code:await a.wait('invite')});
  await a.wait('request');a.send({op:'accept'});
  await Promise.all([a.wait('connected'),b.wait('connected')]);
  a.transfer('offer',{paths:[video,sub],cap:3});
  const offer=await b.wait('incoming');
  assert.equal(offer.subs,1);
  b.transfer('save',{id:offer.id,directory:dir,include:true});
  const first=await b.wait('moving',s=>s.done>=CHUNK);
  assert.equal(first.route,'Direct');
  b.transfer('pause',{paused:true});
  await b.wait('paused');
  await sleep(600);
  a.send({op:'drop'});
  await Promise.all([a.wait('lost'),b.wait('lost')]);
  await Promise.all([a.wait('connected'),b.wait('connected')]);
  await b.wait('paused');
  await a.wait('paused');
  b.transfer('pause',{paused:false});
  await b.wait('checking');
  const saved=await b.wait('moving');
  assert(saved.done>=first.done,'lost verified bytes on reconnect');
  a.transfer('limit',{cap:0});
  const result=await b.wait('received');
  assert.equal(sha(await fs.readFile(result.files[0])),sha(data));
  assert.equal(await fs.readFile(result.files[1],'utf8'),'Subtitle test');
  console.log('PASS transfer, pause, disconnect, resume, movie and subtitle integrity');
  b.transfer('offer',{paths:[video,sub],cap:0});
  const reverse=await a.wait('incoming');
  a.transfer('save',{id:reverse.id,directory:dir,include:false});
  const only=await a.wait('received');
  assert.equal(only.files.length,1);
  assert.equal(sha(await fs.readFile(only.files[0])),sha(data));
  console.log('PASS guest upload and subtitle opt-out');
})().finally(()=>{stopPeers();clearTimeout(timeout);});
