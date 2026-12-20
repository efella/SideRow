'use strict';
const {test}=require('node:test');
const assert=require('node:assert/strict');
const {setImmediate:flush}=require('node:timers/promises');
const {sha}=require('../native/peer/storage.cjs');
const {SharedOffer}=require('../native/peer/scheduler.cjs');
const iroh=require('../native/peer/node_modules/@number0/iroh');

// Replace only the native endpoint factory in this isolated test process.
// Hold the direct dial open, then deliver a pinned connection on demand.
const Endpoint=iroh.Endpoint;
let dial;
iroh.Endpoint={builder:()=>({
  applyMinimal(){},relayMode(){},alpns(){},
  async bind(){return {
    id:()=>remote,addr:()=>({directAddresses:()=>[],relayUrl:()=>null}),
    connect:()=>dial.promise,async online(){},async close(){}
  };}
})};
const {createBulk}=require('../native/peer/bulk.cjs');
iroh.Endpoint=Endpoint;
const remote='58'+'66'.repeat(31);
const name='movie.mkv', hash=sha('x');
const manifest=Buffer.from(JSON.stringify({files:[{name,size:1,hash,chunks:[hash]}]}));
const id=sha(manifest);
const listen={kind:'listen',token:'a'.repeat(24),id,relay:false,addr:{id:remote,addrs:['127.0.0.1:1234']}};

async function fixture(t,options={}) {
  t.mock.timers.enable({apis:['setTimeout']});
  const events=[],packets=[];
  dial=Promise.withResolvers();
  const bulk=createBulk((event,value)=>{
    if(event==='transfer') {
      events.push(value);
      // Stop after authentication, before opening any download files.
      if(value.state==='moving') bulk.cancel();
    }
  },packet=>packets.push(packet),()=>options);
  t.after(()=>bulk.cancel());
  bulk.connected();
  bulk.message({kind:'offer',id,name,total:1,subs:0});
  bulk.command({action:'save',directory:'unused',id});
  bulk.message(listen);
  await flush();
  assert.equal(packets.at(-1).kind,'dial');
  return {events,packets,bulk,async connect(relay=false) {
    const len=Buffer.alloc(4);
    len.writeUInt32BE(manifest.length);
    dial.resolve({
      paths:()=>[{isSelected:true,isRelay:relay,isIp:!relay}],
      async openBi(){return {send:{async writeAll(){}},recv:{async readExact(n){return n===4?len:manifest;}}};},
      close(){}
    });
    await flush();
    assert(events.some(e=>e.state==='moving' && !e.canRelay && e.route===(relay?'Relay':'Direct')));
  }};
}

test('direct during grace skips the prompt',async t=>{
  const {events,connect}=await fixture(t);
  t.mock.timers.tick(2500);
  await connect();
  t.mock.timers.tick(1000);
  assert(!events.some(e=>e.canRelay));
});

test('the prompt opens at 2750 ms and a late direct dial dismisses it without consent',async t=>{
  const {events,connect,packets}=await fixture(t);
  t.mock.timers.tick(2749);
  assert(!events.some(e=>e.canRelay));
  t.mock.timers.tick(1);
  assert(events.at(-1).canRelay);
  await connect();
  assert(!packets.some(p=>p.kind==='consent'));
});

test('AutoAllowRelayTransfers bypasses the prompt and still requires remote consent',async t=>{
  const {events,connect,packets,bulk}=await fixture(t,{autoAllowRelayTransfers:true});
  t.mock.timers.tick(2750);
  assert(!events.some(e=>e.canRelay));
  assert.equal(packets.at(-1).kind,'consent');
  bulk.message({...listen,relay:true});
  await flush();
  assert.equal(packets.at(-1).kind,'consent');
  bulk.message({kind:'consent',id});
  dial.reject(Error('direct cancelled'));
  dial=Promise.withResolvers();
  bulk.message({...listen,relay:true});
  await flush();
  assert.equal(packets.at(-1).kind,'dial');
  await connect(true);
});

test('Always allow applies to an open gate and is idempotent',async t=>{
  const options={};
  const {bulk,packets,events}=await fixture(t,options);
  t.mock.timers.tick(2750);
  options.autoAllowRelayTransfers=true;
  bulk.command({action:'policy'});
  bulk.command({action:'policy'});
  assert.equal(packets.filter(p=>p.kind==='consent').length,1);
  assert(!events.at(-1).canRelay);
});

test('group consent counts only pending relay bytes and reports mixed paths',()=>{
  const offer=new SharedOffer(['a','b','c'],()=>{});
  for(const [id,route] of [['a','Direct'],['b','Relay'],['c','']])
    offer.status.set(id,{route,total:100,done:20,speed:0,state:route?'moving':'waiting',canRelay:!route});
  assert.equal(offer.aggregate().relayBytes,80);
  assert.equal(offer.aggregate().route,'Direct + Relay');
});

test('single-transfer approval does not persist or interrupt a late direct path',async t=>{
  const options={autoAllowRelayTransfers:false};
  const {bulk,events,packets,connect}=await fixture(t,options);
  t.mock.timers.tick(2750);
  bulk.command({action:'relay',id});
  assert.equal(packets.at(-1).kind,'consent');
  assert(!events.at(-1).canRelay);
  assert.equal(options.autoAllowRelayTransfers,false);
  await connect();
});

test('local-only mode never offers or approves fallback',async t=>{
  const {events,packets}=await fixture(t,{local:true,autoAllowRelayTransfers:true});
  t.mock.timers.tick(3000);
  assert(!events.some(e=>e.canRelay));
  assert(!packets.some(p=>p.kind==='consent'));
});

test('disconnect clears the grace timer before it can signal approval',async t=>{
  const {bulk,events,packets}=await fixture(t,{autoAllowRelayTransfers:true});
  t.mock.timers.tick(2700);
  bulk.disconnected();
  t.mock.timers.tick(100);
  assert(!events.some(e=>e.canRelay));
  assert(!packets.some(p=>p.kind==='consent'));
});
