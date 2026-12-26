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
function peer(name,code) {
  const child=spawn(process.execPath,['native/peer/peer.cjs'],{stdio:['pipe','pipe','inherit']});
  children.push(child);
  child.stdin.on('error',()=>{}); // a keep-alive ping can race with the process closing
  const events=[];
  let epoch,id;
  const send=cmd=>child.stdin.writable && child.stdin.write(JSON.stringify(cmd)+'\n');
  const frame=(type,data={},to)=>send({op:'send',to,value:{epoch,type,...data}});
  const timer=setInterval(()=>{if(epoch)frame('ping');},800);
  child.on('exit',()=>clearInterval(timer));
  readline.createInterface({input:child.stdout}).on('line',line=>{
    const {event,value}=JSON.parse(line);
    if(event==='connected') epoch=value;
    if(event==='self') id=value;
    if(event==='message' && value.type==='ping') return;
    events.push({event,value});
  });
  async function wait(event,test=()=>true) {
    for(let i=0;i<1500;i++) {
      const index=events.findIndex(e=>e.event===event && test(e.value));
      if(index!==-1) return events.splice(index,1)[0].value;
      if(child.exitCode!=null) break;
      await sleep(20);
    }
    throw Error(name+' waiting for '+event+' '+JSON.stringify(events.slice(-3)));
  }
  send({op:'start',local:true,host:!code,name,code,streams:2});
  return {send,wait,frame,events,get id(){return id;},stop:()=>child.kill(),
    transfer:(action,args)=>send({op:'transfer',action,...args})};
}
(async()=>{
  const h=peer('Host'),code=await h.wait('invite');
  const group=['Alex','Derya','Kai'].map(n=>peer(n,code));
  await Promise.all(group.map(g=>g.wait('waiting')));
  const ids=new Set();
  for(const g of group) {
    const {peerId}=await h.wait('approval');
    assert(!ids.has(peerId));
    ids.add(peerId);
    h.send({op:'accept',peerId});
    await h.wait('joined',v=>v.peerId===peerId);
    h.frame('state',{rev:1,action:'snapshot'},peerId);
  }
  await Promise.all(group.map(async g=>{
    const {members}=await g.wait('roster',r=>r.members.length===4);
    assert.deepEqual(members.map(m=>m.name).sort(),['Alex','Derya','Host','Kai']);
    await g.wait('message',m=>m.action==='snapshot');
    assert(!g.events.some(e=>e.event==='message'));
  }));
  h.frame('state',{rev:2,action:'play'});
  await Promise.all(group.map(g=>g.wait('message',v=>v.action==='play' && v.rev===2)));
  group[0].frame('seek',{actor:'spoof',rev:2});
  assert.equal((await h.wait('message',m=>m.type==='seek')).actor,group[0].id);
  h.send({op:'permissions',hostOnly:true});
  await Promise.all(group.map(g=>g.wait('roster',v=>v.hostOnly)));
  group[0].frame('seek',{rev:3});
  group[0].frame('offset',{offset:200});
  await h.wait('message',m=>m.type==='offset');
  assert(!h.events.some(e=>e.event==='message' && e.value.type==='seek'));
  console.log('PASS queued approvals, names, targeted snapshots, broadcast, identity and permissions');
  const root=await fs.mkdtemp(path.resolve('artifacts/group-'));
  const video=path.join(root,'movie.mkv'),data=randomBytes(CHUNK*3+1000);
  await fs.writeFile(video,data);
  h.transfer('offer',{paths:[video],cap:9,temporary:true});
  const started=Date.now();
  await Promise.all(group.map(async (g,i)=>{
    const directory=path.join(root,String(i));await fs.mkdir(directory);
    const {id}=await g.wait('transfer',v=>v.state==='incoming');
    g.transfer('save',{directory,id,threshold:20});
    const p=await g.wait('preview',v=>v.prefix<v.size);
    const res=await fetch(p.url,{headers:{Range:'bytes=0-63'}});
    assert.equal(res.status,206);
    assert.deepEqual(Buffer.from(await res.arrayBuffer()),data.subarray(0,64));
    const result=await g.wait('transfer',v=>v.state==='received');
    assert.equal(sha(await fs.readFile(result.files[0])),sha(data));
    await h.wait('releaseConsumer',v=>v===g.id);
  }));
  assert(Date.now()-started>3400,'global rate budget');
  await h.wait('transfer',v=>v.downloads===3);
  await h.wait('transfer',v=>v.state==='sent');
  console.log('PASS three verified Early Start downloads, shared cap, two slots and reference release');
  const season=[];
  for(let n=0;n<2;n++) {
    const source=path.join(root,'Show.S01E0'+(n+1)+'.mkv');
    await fs.writeFile(source,randomBytes(1024*200));
    season.push({paths:[source],lazy:n===1});
  }
  h.transfer('offer',{season,start:0,cap:0,temporary:true});
  await Promise.all(group.map(async(g,i)=>{
    const directory=path.join(root,String(i));
    const {id}=await g.wait('transfer',v=>v.state==='incoming');
    g.transfer('save',{directory,id});
    await g.wait('episode',v=>v.index===0);
  }));
  const request=await h.wait('prepareEpisode');
  assert.equal(request.index,1);
  h.transfer('prepared',{...request,path:season[1].paths[0]});
  await Promise.all(group.map(async g=>{
    const result=await g.wait('episode',v=>v.index===1);
    assert.deepEqual(await fs.readFile(result.files[0]),await fs.readFile(season[1].paths[0]));
    await g.wait('transfer',v=>v.state==='received');
    await h.wait('releaseConsumer',v=>v===g.id);
  }));
  await h.wait('transfer',v=>v.state==='sent');
  assert(!h.events.some(e=>e.event==='prepareEpisode'));
  console.log('PASS three guests share one incremental episode preparation');
  h.transfer('offer',{paths:[video],temporary:true,cap:2});
  await Promise.all(group.map(async(g,i)=>{
    const directory=path.join(root,'drain'+i);await fs.mkdir(directory);
    const {id}=await g.wait('transfer',v=>v.state==='incoming');
    g.transfer('save',{directory,id});
    await g.wait('transfer',v=>v.state==='moving' && v.id===id);
  }));
  await sleep(350);
  h.send({op:'quiesce'});
  await h.wait('quiesced');
  await Promise.all(group.map(g=>h.wait('releaseConsumer',v=>v===g.id)));
  await Promise.all(group.map(g=>g.wait('transfer',v=>v.state==='idle')));
  console.log('PASS cancellation drains chunk readers before host replacement');
  h.transfer('offer',{paths:[video],targets:[group[0].id,group[1].id],temporary:true});
  assert.equal((await h.wait('consumers',v=>v.length===2)).length,2);
  await group[0].wait('transfer',v=>v.state==='incoming');
  h.send({op:'kick',peerId:group[0].id});
  await group[0].wait('kicked');
  await h.wait('releaseConsumer',v=>v===group[0].id);
  await group[1].wait('roster',v=>v.members.length===3);
  group[1].stop();
  await h.wait('releaseConsumer',v=>v===group[1].id);
  await group[2].wait('roster',v=>v.members.length===2 && v.hostOnly);
  assert(!group[2].events.some(e=>e.event==='transfer' && e.value.state==='incoming'));
  console.log('PASS targeted send, kick, disconnect cleanup and live roster');
})().finally(()=>children.forEach(child=>child.kill()));
