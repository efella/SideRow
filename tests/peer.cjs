const { spawn } = require('node:child_process');
const {setTimeout: delay} = require('node:timers/promises');
const readline = require('node:readline');
const assert = require('node:assert/strict');
const children = [];
const local = !process.argv.includes('--managed');
function peer() {
  const proc = spawn(process.execPath,['native/peer/peer.cjs'],{stdio:['pipe','pipe','inherit']});
  children.push(proc);
  const it = readline.createInterface({input:proc.stdout})[Symbol.asyncIterator]();
  const seen = [];
  proc.stdout.on('data',data=>seen.push(data.toString()));
  return {stop:()=>proc.kill(),seen,send: cmd => proc.stdin.write(JSON.stringify(cmd)+'\n'),
    async wait(name) {
      for (;;) {
        const {value,done} = await it.next();
        assert(!done);
        const msg = JSON.parse(value);
        if (msg.event === 'error') throw Error(msg.value);
        if (msg.event === name) return msg.value;
      }
    }};
}
const timeout = setTimeout(()=> {children.forEach(p => p.kill());throw Error('timeout');},20000);
(async () => {
  const a = peer(), b = peer();
  a.send({op:'start',host:true,capacity:2,local});
  const code = await a.wait('invite');
  if (local) {
    const bad = peer();
    const wrong = JSON.parse(Buffer.from(code.slice(4),'base64url'));
    wrong.key = '0'.repeat(64);
    bad.send({op:'start',host:false,local,code:'SR1-'+Buffer.from(JSON.stringify(wrong)).toString('base64url')});
    await bad.wait('waiting');
    await delay(500);
    assert(!a.seen.join('').includes('"request"'));
    bad.stop();
    console.log('PASS invalid secret rejected before host prompt');
  }
  if (!local) {
    const ticket = JSON.parse(Buffer.from(code.slice(4),'base64url'));
    assert(ticket.hint, 'Managed relay not reachable');
    console.log('Managed relay available');
  }
  b.send({op:'start',host:false,local,code});
  assert.equal(await a.wait('request'),await b.wait('waiting'));
  a.send({op:'accept'});
  let last;
  for(let i=0;i<2;i++){
    const epoch = await a.wait('connected');
    assert.equal(epoch,await b.wait('connected'));
    assert.notEqual(epoch,last);
    last = epoch;
    for(const [sender,receiver] of [[a,b],[b,a]]) {
      sender.send({op:'send',value:{epoch,seq:1}});
      assert.deepEqual(await receiver.wait('message'),{epoch,seq:1});
    }
    assert.equal(await b.wait('path'),'Direct');
    if(i===0) {
      if (local) {
        const third = peer();
        third.send({op:'start',host:false,local,code});
        await delay(1200);
        assert(!third.seen.join('').includes('"connected"'));
        assert.equal(a.seen.join('').match(/"request"/g).length,1);
        third.stop();
        console.log('PASS occupied room rejected third peer');
      }
      b.send({op:'drop'}); await a.wait('lost'); await b.wait('lost');
    }
  }
  console.log('PASS direct pair, duplex streams, reconnect and epoch rotation');
})().finally(()=>{clearTimeout(timeout); children.forEach(p=>p.kill());});
