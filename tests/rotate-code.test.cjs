'use strict';
// Real peers over loopback: rotating the room code must not lock out people who are already in.
const test=require('node:test');
const assert=require('node:assert/strict');
const fs=require('node:fs/promises');
const os=require('node:os');
const path=require('node:path');
const readline=require('node:readline');
const {spawn}=require('node:child_process');
const {createHmac,randomBytes}=require('node:crypto');
const {createRequire}=require('node:module');
const {setTimeout:sleep}=require('node:timers/promises');
const peerScript=path.join(__dirname,'../native/peer/peer.cjs');
const {Endpoint,EndpointId,EndpointAddr,RelayMode}=createRequire(peerScript)('@number0/iroh');
const alpn=[...Buffer.from('siderow/1')];

function peer(t,opts) {
  const child=spawn(process.execPath,[peerScript],{stdio:['pipe','pipe','inherit']});
  t.after(()=>child.kill());
  child.stdin.on('error',()=>{}); // a keep-alive ping can race with the process closing
  const events=[];
  let epoch;
  const send=cmd=>child.stdin.writable && child.stdin.write(JSON.stringify(cmd)+'\n');
  const timer=setInterval(()=>{if(epoch) send({op:'send',value:{epoch,type:'ping'}});},800);
  child.on('exit',()=>clearInterval(timer));
  readline.createInterface({input:child.stdout}).on('line',line=>{
    const {event,value}=JSON.parse(line);
    if(event==='connected') epoch=value;
    if(event==='lost') epoch=undefined;
    if(event==='message' && value.type==='ping') return;
    events.push({event,value});
  });
  async function wait(event,check=()=>true,ms=15000) {
    for(const end=Date.now()+ms;Date.now()<end;await sleep(20)) {
      const index=events.findIndex(e=>e.event===event && check(e.value));
      if(index!==-1) return events.splice(index,1)[0].value;
    }
    throw Error(`${opts.name} timed out waiting for ${event}: ${JSON.stringify(events.slice(-3))}`);
  }
  send({op:'start',local:true,streams:2,...opts});
  return {send,wait,events};
}
const parse=code=>JSON.parse(Buffer.from(code.slice(4),'base64url').toString());

// A guest that never gives up, unlike the bundled peer, so the host has to enforce its own rules.
async function rawGuest(t,code) {
  const {room,addrs}=parse(code);
  const builder=Endpoint.builder();
  builder.applyMinimal();
  builder.relayMode(RelayMode.disabled());
  builder.alpns([alpn]);
  const endpoint=await builder.bind();
  t.after(()=>endpoint.close());
  const id=endpoint.id().toString();
  const write=(send,value)=>{
    const data=Buffer.from(JSON.stringify(value)),head=Buffer.alloc(4);
    head.writeUInt32BE(data.length);
    return send.writeAll([...head,...data]);
  };
  const read=async recv=>JSON.parse(Buffer.from(await recv.readExact(Buffer.from(await recv.readExact(4)).readUInt32BE())).toString());
  async function join(invite=code) {
    const {key}=parse(invite);
    let conn;
    try {
      conn=await endpoint.connect(new EndpointAddr(EndpointId.fromString(room),null,addrs),alpn);
      const {send,recv}=await conn.openBi(),challenge=randomBytes(16).toString('hex');
      await write(send,{challenge,name:'Raw'});
      const {epoch}=await read(recv);
      const mac=createHmac('sha256',Buffer.from(key,'hex')).update(JSON.stringify(['siderow/1',room,room,id,challenge,epoch])).digest('hex');
      await write(send,{mac});
      assert.equal((await read(recv)).accepted,epoch);
      return conn;
    } catch(error) {
      conn?.close(0n,[]);
      if(error instanceof assert.AssertionError) throw error;
      return null;
    }
  }
  return {id,join};
}
async function rotate(host,oldCode) {
  host.send({op:'rotateCode'});
  const code=await host.wait('invite');
  assert.notEqual(parse(code).key,parse(oldCode).key);
  return code;
}

test('a guest who drops out after the code is rotated gets back in',{timeout:60000},async t=>{
  const host=peer(t,{name:'Host',host:true,knockToJoin:false});
  const oldCode=await host.wait('invite');
  const guest=peer(t,{name:'Guest',code:oldCode});
  const {peerId}=await host.wait('joined');
  const newCode=await rotate(host,oldCode);
  // More drops than the three failed proofs that ban a peer, and a second rotation in between.
  for(let n=0;n<4;n++) {
    if(n===2) await rotate(host,newCode);
    host.send({op:'drop',peerId});
    await host.wait('left',v=>v===peerId);
    await host.wait('joined',v=>v.peerId===peerId);
  }
  assert(!host.events.some(e=>e.event==='security'),'nobody is banned');
});

test('the old code stops working for new people and the new one works',{timeout:60000},async t=>{
  const host=peer(t,{name:'Host',host:true,knockToJoin:false});
  const oldCode=await host.wait('invite');
  const newCode=await rotate(host,oldCode);
  const late=await rawGuest(t,oldCode);
  for(let n=0;n<3;n++) assert.equal(await late.join(),null);
  assert.equal((await host.wait('security',v=>v.kind==='peerBanned')).peerId,late.id);
  assert(!host.events.some(e=>e.event==='joined'));
  peer(t,{name:'Invited',code:newCode});
  assert.equal((await host.wait('joined')).name,'Invited');
});

test('approval carries over a rotation but a kick still blocks',{timeout:60000},async t=>{
  const host=peer(t,{name:'Host',host:true,knockToJoin:true});
  const oldCode=await host.wait('invite');
  const guest=await rawGuest(t,oldCode);
  const first=guest.join();
  await host.wait('approval',v=>v.peerId===guest.id);
  host.send({op:'accept',peerId:guest.id});
  assert(await first);
  await host.wait('joined');
  await rotate(host,oldCode);
  host.send({op:'drop',peerId:guest.id});
  await host.wait('left');
  assert(await guest.join(),'approved guest returns');
  await host.wait('joined');
  assert(!host.events.some(e=>e.event==='approval'),'no second approval');
  host.send({op:'kick',peerId:guest.id});
  await host.wait('left');
  assert.equal(await guest.join(),null,'kicked guest stays out');
  assert(!host.events.some(e=>e.event==='joined'));
});

test('a kick sticks when the guest has already dropped out',{timeout:60000},async t=>{
  const host=peer(t,{name:'Host',host:true,knockToJoin:false});
  const oldCode=await host.wait('invite');
  const guest=await rawGuest(t,oldCode),friend=await rawGuest(t,oldCode);
  for(const g of [guest,friend]) {
    assert(await g.join());
    await host.wait('joined',v=>v.peerId===g.id);
  }
  await rotate(host,oldCode);
  for(const g of [guest,friend]) {
    host.send({op:'drop',peerId:g.id});
    await host.wait('left',v=>v===g.id);
  }
  host.send({op:'kick',peerId:guest.id});
  // Commands run in order, so a reply to this one means the kick has been handled.
  host.send({op:'renewInvite'});
  const code=await host.wait('invite');
  assert.equal(await guest.join(),null,'kicked guest cannot reconnect');
  assert.equal(await guest.join(code),null,'or use the current code');
  assert(await friend.join(),'a guest who was not kicked still can');
  assert.equal((await host.wait('joined')).peerId,friend.id);
  assert(!host.events.some(e=>e.event==='joined'));
});

test('kicking a dropped guest also ends their paused transfer',{timeout:60000},async t=>{
  const folder=await fs.mkdtemp(path.join(os.tmpdir(),'siderow-kick-'));
  t.after(()=>fs.rm(folder,{recursive:true,force:true}));
  const movie=path.join(folder,'movie.mkv');
  await fs.writeFile(movie,randomBytes(200000));
  const host=peer(t,{name:'Host',host:true,knockToJoin:false});
  const guest=peer(t,{name:'Guest',code:await host.wait('invite')});
  const {peerId}=await host.wait('joined');
  host.send({op:'transfer',action:'offer',paths:[movie]});
  await guest.wait('transfer',v=>v.state==='incoming');
  host.send({op:'drop',peerId});
  await host.wait('left',v=>v===peerId);
  await host.wait('transfer',v=>v.state==='waiting');
  host.send({op:'kick',peerId});
  await host.wait('transfer',v=>v.state==='idle');
  // The bundled guest retries on its own about once a second.
  await sleep(4000);
  assert(!host.events.some(e=>e.event==='joined'),'automatic retries stay blocked');
});
