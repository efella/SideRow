'use strict';
const {setTimeout:sleep}=require('node:timers/promises');

// A slot is held by a live uploader, never by a paused job or a guest
// waiting for the rest of the group to finish the current episode.
class Scheduler {
  constructor(limit=3) {
    this.limit=Math.max(1,Math.min(15,Math.trunc(limit)||3));
    this.active=new Set();
    this.waiters=new Map();
    this.cap=0;
    this.next=0;
    this.turn=Promise.resolve();
  }
  enter(id) {
    if(this.active.has(id)) return Promise.resolve(true);
    if(!this.waiters.has(id)) this.waiters.set(id,Promise.withResolvers());
    const p=this.waiters.get(id).promise;
    this.drain();
    return p;
  }
  leave(id) {
    this.active.delete(id);
    this.waiters.get(id)?.resolve(false);
    this.waiters.delete(id);
    this.drain();
  }
  drain() {
    while(this.active.size<this.limit && this.waiters.size) {
      const [id,waiter]=this.waiters.entries().next().value;
      this.waiters.delete(id);
      this.active.add(id);
      waiter.resolve(true);
    }
  }
  // Each producer can have only one outstanding slice. FIFO admission
  // therefore round-robins ready peers under one aggregate byte budget.
  async write(id,bytes) {
    if(!this.cap) return;
    const turn=this.turn.then(async()=>{
      while(this.active.has(id) && this.cap && performance.now()<this.next)
        await sleep(Math.min(50,this.next-performance.now()));
      if(this.active.has(id) && this.cap)
        this.next=Math.max(this.next,performance.now())+1000*bytes/(this.cap*1024**2);
    });
    this.turn=turn.catch(()=>{});
    await turn;
  }
}

// A per-offer barrier keeps a single staged video alive until all consumers
// have finished it. A decline, kick or cancellation counts as a release.
class SharedOffer {
  constructor(ids,emit) {
    this.ids=new Set(ids);
    this.emit=emit;
    this.waiting=new Map();
    this.step=null;
    this.status=new Map();
  }
  once(prepare) {return this.plan??=prepare();}
  next(id,index,prepare) {
    if(!this.ids.has(id)) throw Error('Transfer cancelled');
    if(!this.step) this.step={index,prepare};
    if(index!==this.step.index) throw Error('Invalid transfer sequence');
    const waiter=Promise.withResolvers();
    this.waiting.set(id,waiter);
    this.check();
    return waiter.promise;
  }
  release(id) {
    if(!this.ids.delete(id)) return;
    this.waiting.get(id)?.reject(Error('Transfer cancelled'));
    this.waiting.delete(id);
    this.emit('releaseConsumer',id);
    this.check();
  }
  check() {
    if(!this.step || !this.ids.size || this.ids.size!==this.waiting.size) return;
    const waiters=this.waiting,step=this.step;
    this.waiting=new Map();
    this.step=null;
    Promise.resolve().then(step.prepare).then(
      result=>{for(const w of waiters.values()) w.resolve(result);},
      error=>{for(const w of waiters.values()) w.reject(error);}
    );
  }
}
module.exports={Scheduler,SharedOffer};
