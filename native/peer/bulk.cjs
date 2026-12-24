'use strict';
const fs = require('node:fs/promises');
const {Endpoint,EndpointAddr,EndpointId,RelayMode}=require('@number0/iroh');
const {setTimeout:sleep}=require('node:timers/promises');
const {randomBytes}=require('node:crypto');
const {createPreview}=require('./preview.cjs');
const {advance,prepareSeason,receiveSeason,LIMIT}=require('./season.cjs');
const {CHUNK,MAX_SUBTITLE_SHARE_SIZE,validate,prepare,openStore,openSubtitleStore,order,sha,readAt,sizeOf,requireOk:check,safeName,safeSubtitleName}=require('./storage.cjs');
const protocol=[...Buffer.from('siderow/files/1')];
const slice=65536;
const hex=s=>typeof s==='string' && /^[a-f0-9]{64}$/.test(s);
const total=m=>m.files.reduce((n,f)=>n+f.size,0);
const bytes=m=>Buffer.from(JSON.stringify(m));
const networkError=()=>Error('Connection interrupted');
const uploadCap=value=>Number(value)>0?Math.max(.01,Math.min(1024,Number(value))):0;
const mbpsCap=value=>Number(value)>0?Math.max(.01,Math.min(1000,Number(value))):0;
class TokenBucketLimiter {
  constructor(limitMbps=0) {
    this.bytesPerSec=0;
    this.capMbps=0;
    this.capMiBps=0;
    this.burst=0;
    this.tokens=0;
    this.lastRefill=performance.now();
    this.turn=Promise.resolve();
    this.setLimitMbps(limitMbps);
  }
  _configure(bytesPerSec) {
    const now=performance.now();
    this._refill(now);
    this.bytesPerSec=bytesPerSec>0?bytesPerSec:0;
    if(this.bytesPerSec>0) {
      // Keep burst compact (100 ms clamped to 64-256 KiB) to protect voice-call latency.
      this.burst=Math.max(65536,Math.min(262144,this.bytesPerSec*0.1));
      this.tokens=Math.min(this.tokens,this.burst);
    } else {
      this.burst=0;
      this.tokens=0;
    }
    this.lastRefill=now;
  }
  setLimitMbps(mbps) {
    const clean=mbpsCap(mbps);
    this.capMbps=clean;
    this.capMiBps=clean>0?clean*125000/(1024*1024):0;
    this._configure(clean*125000);
  }
  setLimitMiBps(mibps) {
    const clean=uploadCap(mibps);
    this.capMiBps=clean;
    this.capMbps=clean>0?clean*1024*1024/125000:0;
    this._configure(clean*1024*1024);
  }
  _refill(now) {
    if(this.bytesPerSec<=0) {
      this.lastRefill=now;
      return;
    }
    const elapsedSec=Math.max(0,(now-this.lastRefill)/1000);
    this.tokens=Math.min(this.burst,this.tokens+elapsedSec*this.bytesPerSec);
    this.lastRefill=now;
  }
  async consume(byteCount, isCancelled=()=>false) {
    if(!(byteCount>0) || this.bytesPerSec<=0) return;
    const task=this.turn.then(async()=>{
      let remaining=byteCount;
      while(remaining>0) {
        if(isCancelled() || this.bytesPerSec<=0) return;
        const now=performance.now();
        this._refill(now);
        if(this.tokens>=1) {
          const take=Math.min(remaining,this.tokens);
          this.tokens-=take;
          remaining-=take;
          if(remaining<=0) return;
        }
        const waitMs=(Math.min(remaining,this.burst||remaining)-this.tokens)*1000/this.bytesPerSec;
        await sleep(Math.max(1,Math.min(25,Math.ceil(waitMs))));
      }
    });
    this.turn=task.catch(()=>{});
    await task;
  }
}
async function timed(promise,ms=20000) {
  let timer;
  try { return await Promise.race([promise,new Promise((_,reject)=>{timer=setTimeout(()=>reject(networkError()),ms);})]); }
  finally {clearTimeout(timer);}
}
async function sendBlock(send,data) {
  const size=Buffer.alloc(4);
  size.writeUInt32BE(data.length);
  await send.writeAll([...size]);
  for(let i=0;i<data.length;i+=slice) await send.writeAll([...data.subarray(i,i+slice)]);
}
async function receiveBlock(recv,max) {
  const len=Buffer.from(await recv.readExact(4)).readUInt32BE();
  check(len>0 && len<=max);
  const buffer=Buffer.allocUnsafe(len);
  for(let i=0;i<len;i+=slice) buffer.set(await recv.readExact(Math.min(slice,len-i)),i);
  return buffer;
}
function stop(a) {
  if(!a) return;
  a.cancelled=true;
  a.resolve?.();
  a.conn?.close(0n,[]);
  a.endpoint?.close().catch(()=>{});
}
function alive(a) { if(a.cancelled) throw networkError(); }
function pin(address,relay) {
  check(hex(address.id) && Array.isArray(address.addrs) && address.addrs.length<=24 &&
    address.addrs.every(s=>typeof s==='string' && s.length<=100));
  let hint=null;
  if(relay && address.hint) {
    if(typeof relay==='string') hint=new URL(relay).href;
    else if(RelayMode.defaultMode().relayMap().contains(address.hint)) hint=address.hint;
  }
  return new EndpointAddr(EndpointId.fromString(address.id),hint,address.addrs);
}
async function bind(a,relay,observed) {
  const b=Endpoint.builder();
  b.applyMinimal();
  // Media is never written to the control endpoint. No relay transport exists before bilateral consent.
  b.relayMode(!relay ? RelayMode.disabled() : typeof relay==='string'
    ? RelayMode.customFromUrls([relay]) : RelayMode.defaultMode());
  b.alpns([protocol]);
  a.endpoint=await b.bind();
  if(a.cancelled) {stop(a); throw networkError();}
  if(relay) await timed(a.endpoint.online(),6000).catch(()=>{});
  alive(a);
  const addr=a.endpoint.addr();
  const addrs=addr.directAddresses().slice(0,20);
  // A port-preserving NAT can use the observed control IP with this socket's own port.
  const ip=observed?.match(/(\d{1,3}(?:\.\d{1,3}){3}):\d+/)?.[1];
  const port=addrs.find(s=>/^\d+\./.test(s))?.split(':')[1];
  if(ip && port && !addrs.includes(ip+':'+port)) addrs.push(ip+':'+port);
  return {id:a.endpoint.id().toString(),addrs,hint:addr.relayUrl()};
}
async function accept(a,remote) {
  for(;;) {
    alive(a);
    const incoming=await a.endpoint.acceptNext();
    check(incoming);
    const c=await (await incoming.accept()).connect();
    if(c.remoteId().toString()===remote) return c;
    c.close(1n,[]);
  }
}
function createBulk(emit,control,settings) {
  let job,online=false,finishedPreview;
  const {scheduler,peerId}=settings();
  const ownLimiter=settings().limiter||scheduler?.limiter||new TokenBucketLimiter();
  function releaseSlot(){scheduler?.leave(peerId);}
  function applyLimitCommand(cmd) {
    if(cmd.capMbps!==undefined && Number(cmd.capMbps)>0) {
      ownLimiter.setLimitMbps(cmd.capMbps);
    } else if(cmd.cap!==undefined && Number(cmd.cap)>0) {
      ownLimiter.setLimitMiBps(cmd.cap);
    } else if(cmd.capMbps!==undefined || cmd.cap!==undefined) {
      ownLimiter.setLimitMbps(0);
    }
    if(job) job.cap=ownLimiter.capMiBps;
  }
  async function slot(j,a) {
    if(!scheduler || !j.sender) return;
    if(!scheduler.active.has(peerId)) {
      const permit=scheduler.enter(peerId);
      if(!scheduler.active.has(peerId)) report(j,'queued','Waiting for an upload slot…');
      if(!await permit) {alive(a);return;}
      alive(a);
      if(j.state==='queued') report(j,'moving');
    }
  }
  const readers=new Map();
  const signal=(j,kind,extra={})=>{
    if(online) control({kind,id:j.id,...extra});
  };
  function report(j,state,detail='',extra={}) {
    if(j!==job) return;
    j.state=state;
    if(j.attempt?.started && !j.attempt.cancelled) {
      const selected=j.attempt.conn.paths().find(p=>p.isSelected);
      if(selected) j.route=selected.isRelay?'Relay':selected.isIp?'Direct':'';
    }
    const now=performance.now();
    const done=j.done||0, measured=Math.max(done,j.inFlight||0);
    if(!j.sample || state!=='moving' || measured<j.sample.done) {
      j.sample={time:now,done:measured}; j.speed=0;
    } else if(now-j.sample.time>=500) {
      const rate=(measured-j.sample.done)*1000/(now-j.sample.time);
      j.speed=j.speed ? j.speed*.65+rate*.35 : rate;
      j.sample={time:now,done:measured};
    }
    emit('transfer',{state,detail,id:j.id,sender:j.sender,title:j.name,subs:j.subs||0,
      total:j.total||0,done,speed:Math.round(j.speed),canRelay:!!j.blocked && !j.allowed && !j.paused && state!=='idle' && !settings().local,
      route:j.route||'',threshold:j.threshold||0,count:j.count||0,current:j.current??-1,episodePercent:j.episodePercent||0,
      subOnly:!!j.subOnly,fromPeerId:peerId,...extra});
  }
  function clear(j,message) {
    if(job!==j) return;
    j.pending?.reject(networkError());
    releaseSlot();
    j.preview?.close();
    if(j.count && j.current!=null) {
      const key=j.id+':'+j.current;
      readers.get(key)?.close();readers.delete(key);
    }
    stop(j.attempt);
    clearTimeout(j.retry);
    clearTimeout(j.grace);
    report(j,'idle',message);
    job=null;
  }
  function fail(j,err) {
    if(job!==j) return;
    signal(j,'cancel');
    const text=err.code ? 'File access failed ('+err.code+'). Check disk space and permissions.' :
      /^([A-Z][a-z]+ ){1,}/.test(err.message) && !err.message.includes('/') && !err.message.includes('\\')
        ? err.message.slice(0,120) : 'Transfer failed. Check the files and try again.';
    clear(j,text);
  }
  function announce(j) {
    if(!j.manifest || !online || j!==job) return;
    signal(j,'offer',{transient:!!(j.shared?.group||j.shared?.temporary||j.subOnly),subOnly:!!j.subOnly,name:j.name,total:j.size??total(j.manifest),subs:j.subs,paused:!!j.paused,count:j.count,start:j.start});
    report(j,'offered',j.subOnly?'Sharing subtitle…':'Waiting for your partner to choose a folder.');
  }
  async function offer(cmd) {
    check(!job && online && (Array.isArray(cmd.paths)||Array.isArray(cmd.season)));
    const subOnly=cmd.subOnly===true;
    const j=job={sender:true,subOnly,id:'',paths:cmd.paths,cap:ownLimiter.capMiBps,shared:cmd.shared};
    const once=fn=>j.shared?j.shared.once(fn):fn();
    if(cmd.capMbps!==undefined || cmd.cap!==undefined) applyLimitCommand(cmd);
    report(j,'preparing',subOnly?'Preparing subtitle…':'Hashing the selected files…');
    let last=0;
    const progress=(n,size)=>{
      if(job!==j && !j.shared?.ids.size) throw networkError();
      if(Date.now()-last>400) {report(j,'preparing','Preparing files… '+Math.floor(n/size*100)+'%');last=Date.now();}
    };
    if(subOnly) {
      check(Array.isArray(cmd.paths) && cmd.paths.length===1);
      const m=await once(()=>prepare(j.paths,progress,cmd.names,false,{subOnly:true})).catch(e=>{if(job===j) fail(j,e);});
      if(job!==j || !m) return;
      Object.assign(j,{manifest:m,id:sha(bytes(m)),name:m.files[0].name,subs:1,total:total(m)});
      announce(j);
      return;
    }
    if(cmd.season) {
      const plan=await once(()=>prepareSeason(cmd,progress)).catch(e=>{if(job===j) fail(j,e);});
      if(job!==j || !plan) return;
      Object.assign(j,structuredClone(plan),{count:plan.episodes.length,items:cmd.season,cursor:cmd.start});
      announce(j);
      if(!j.shared || !j.shared.announced) emit('season',{id:j.id,start:j.start,upNext:plan.manifest.upNext,episodes:j.episodes.map((e,i)=>({...e,files:cmd.season[i].local??cmd.season[i].paths}))});
      if(j.shared) j.shared.announced=true;
      return;
    }
    const m=await once(()=>prepare(j.paths,progress,cmd.names)).catch(e=>{if(job===j) fail(j,e);});
    if(job!==j || !m) return;
    Object.assign(j,{manifest:m,id:sha(bytes(m)),name:m.files[0].name,subs:m.files.length-1,total:total(m)});
    emit('manifest',{source:cmd.local??j.paths[0],hash:m.files[0].hash.toUpperCase()});
    announce(j);
  }
  function acceptOffer(j) {
    signal(j,'accept',{subs:j.include,paused:!!j.paused,threshold:j.threshold||0});
    report(j,j.paused?'paused':'connecting',j.paused?'Transfer paused. Verified chunks are saved.':'Connecting directly…');
  }
  function reset(j) {
    stop(j.attempt); j.attempt=null;
    clearTimeout(j.retry);
    clearTimeout(j.grace); j.grace=null;
    j.refreshed=false; j.route=''; j.blocked=false; j.allowed=false; j.otherAllowed=false; j.accepted=false;
  }
  function disconnected() {
    online=false;
    if(job?.transient) {clear(job,'Disconnected. Ask the host to offer the file again.');return;}
    if(!job) return;
    releaseSlot();
    reset(job);
    report(job,'waiting','Connection lost. Verified chunks are saved.');
  }
  function connected() {
    online=true;
    if(job?.sender) announce(job);
  }
  // Keep the direct-only dial alive behind the prompt. Only bilateral
  // consent can replace it with a relay-capable endpoint.
  function probe(j,a) {
    if(a.started || a.relay || settings().local || j.grace || j.blocked || a.cancelled) return;
    j.grace=setTimeout(()=>{
      j.grace=null;
      if(job!==j || !online || j.attempt?.connected) return;
      j.blocked=true;
      gate(j);
    },2750);
  }
  function gate(j) {
    if(j.paused) return;
    if(settings().autoAllowRelayTransfers && !j.allowed) approve(j);
    else report(j,'waiting',j.allowed?'Waiting for partner approval…':'Trying a direct connection…');
  }
  function approve(j) {
    if(!online || !j.blocked || j.allowed || settings().local) return;
    j.allowed=true;
    signal(j,'consent');
    if(j.sender && allowed(j)) startSender(j);
    else report(j,'waiting',allowed(j)?'Connecting…':'Waiting for partner approval…');
  }
  function pathReady(j,a) {
    alive(a);
    a.connected=true;
    clearTimeout(j.grace); j.grace=null;
    if(j.blocked) {
      j.blocked=false;
      report(j,j.paused?'paused':'connecting','Connected. Checking transfer…');
    }
  }
  function retry(j,a) {
    if(job!==j || j.attempt!==a || !online) return;
    probe(j,a);
    stop(a);
    releaseSlot();
    j.attempt=null;
    j.route='';
    report(j,j.paused?'paused':'waiting',j.allowed && !allowed(j)
      ? 'Waiting for partner approval…' : 'Connection interrupted. Resuming verified chunks…');
    if(j.sender && !j.paused) {
      clearTimeout(j.retry);
      j.retry=setTimeout(()=>startSender(j),j.blocked?10000:1500);
    }
  }
  function allowed(j) {
    const s=settings();
    return !s.local && j.allowed && j.otherAllowed && (s.relay || true);
  }
  function startSender(j) {
    if(j!==job || !online || j.paused || !j.sender || !j.accepted) return;
    const a=attempt(j,randomBytes(12).toString('hex'));
    a.relay=allowed(j);
    if(a.relay) j.blocked=false;
    a.remote=new Promise(resolve=>a.resolve=resolve);
    run(j,a,async()=>{
      const addr=await bind(a,a.relay,j.observed);
      signal(j,'listen',{token:a.token,addr,relay:!!a.relay});
      const remote=await timed(a.remote,16000);
      alive(a);
      const target=pin(remote,a.relay);
      probe(j,a);
      // Dial simultaneously to open both UDP mappings. Only the receiver's connection carries data.
      if(!a.relay) a.endpoint.connect(target,protocol).then(c=>c.close(0n,[])).catch(()=>{});
      a.conn=await timed(accept(a,remote.id),12000);
      pathReady(j,a);
      const stream=await timed(a.conn.acceptBi());
      const send=stream.send,recv=stream.recv;
      const auth=JSON.parse(await timed(receiveBlock(recv,1024)));
      check(auth.id===j.id && auth.token===a.token);
      await sendBlock(send,bytes(j.manifest));
      started(j,a);
      await upload(j,a,send,recv);
    });
  }
  function attempt(j,token) {
    stop(j.attempt);
    clearTimeout(j.retry);
    const a=j.attempt={token};
    report(j,'connecting',allowed(j)?'Connecting with relay permission…':'Connecting directly…');
    return a;
  }
  function started(j,a) {
    alive(a);
    a.started=true;
    j.blocked=false;
    j.inFlight=0;
    j.route=a.relay?'':'Direct';
    report(j,j.paused?'paused':'moving');
  }
  function progress(j,a,n) {
    if(a.cancelled || j.paused || performance.now()-(j.lastUpdate||0)<600) return;
    j.lastUpdate=performance.now();
    j.inFlight=j.done+n;
    report(j,'moving');
  }
  function run(j,a,fn) {
    const prior=j.task;
    j.task=(async()=>{
      await prior;
      try {alive(a);await fn();}
      catch(e) {
        if(a.cancelled || job!==j || j.attempt!==a) return;
        if(e.code && !String(e.code).startsWith('Generic') && /^E[A-Z]+$/.test(e.code) ||
           /^(Unsafe|Invalid transfer|Source changed|Chunk verification|Final file|Insufficient|Destination|Existing|Download already|Duplicate|Unexpected partial|File changed)/.test(e.message)) fail(j,e);
        else retry(j,a);
      } finally {stop(a);}
    })();
  }
  async function waitPaused(j,a) {
    do {
      while(j.paused) {alive(a);await sleep(100);}
      alive(a);
      await slot(j,a);
    } while(j.paused);
    alive(a);
  }
  async function upload(j,a,send,recv) {
    const sent=new Set();
    while(true) {
      alive(a);
      const req=JSON.parse(await receiveBlock(recv,1024));
      alive(a);
      if(req.finish) {
        if(j.count) check(j.cursor===(j.start+j.count-1)%j.count);
        releaseSlot();
        j.done=j.total;
        signal(j,'complete');
        report(j,'sent','Partner verified the download.');
        job=null;
        return;
      }
      if(j.count && req.episode!=null) {
        const n=req.episode;
        await waitPaused(j,a);
        j.current=n;
        releaseSlot();
        const resolve=index=>new Promise((resolve,reject)=>{
          if(j.shared) {
            j.shared.pending={index,resolve,reject};
            emit('prepareEpisode',{id:j.id,index});
          } else {
            j.pending={index,resolve,reject};
            emit('prepareEpisode',{id:j.id,index});
          }
        });
        const file=await advance(j,n,resolve,()=>{
          if(job!==j && !j.shared?.ids.size) throw networkError();
        },peerId).catch(e=>{fail(j,e);throw e;});
        alive(a);
        emit('episodeManifest',{id:j.id,index:n,hash:file.hash.toUpperCase()});
        await sendBlock(send,bytes(file));
        continue;
      }
      const {f,i,done}=req;
      const file=(j.files??j.manifest.files)[f];
      check(Number.isInteger(f) && file && (j.include || (j.count?j.episodes.some(e=>e.offset===f):f===0)) && Number.isInteger(i) &&
        i>=0 && i<file.chunks.length && Number.isSafeInteger(done) && done>=0 && done<=j.total);
      if(j.count && j.episodes.some(e=>e.offset===f)) check(f===j.episodes[j.cursor].offset);
      check(!sent.has(f+':'+i)); sent.add(f+':'+i);
      j.done=done;
      if(j.count) j.current=j.episodes.findLastIndex(e=>e.offset<=f);
      await waitPaused(j,a);
      const handle=await fs.open(j.paths[f],'r');
      let data;
      try {
        check((await handle.stat()).size===file.size,'Source changed');
        data=await readAt(handle,i*CHUNK,sizeOf(file,i));
        check(sha(data)===file.chunks[i],'Source changed');
      } finally {await handle.close();}
      for(let offset=0;offset<data.length;offset+=slice) {
        await waitPaused(j,a);
        const block=data.subarray(offset,offset+slice);
        if(scheduler) await scheduler.write(peerId,block.length);
        else await ownLimiter.consume(block.length,()=>a.cancelled || j.paused);
        await waitPaused(j,a);
        await send.writeAll([...block]);
        progress(j,a,offset+block.length);
      }
      report(j,j.paused?'paused':'moving');
    }
  }
  async function download(j,a,msg) {
    const addr=await bind(a,a.relay,j.observed);
    signal(j,'dial',{addr,token:a.token});
    const target=pin(msg.addr,a.relay);
    probe(j,a);
    a.conn=await timed(a.endpoint.connect(target,protocol),12000);
    pathReady(j,a);
    const stream=await a.conn.openBi();
    const send=stream.send, recv=stream.recv;
    await sendBlock(send,bytes({id:j.id,token:a.token}));
    const raw=await timed(receiveBlock(recv,(j.count?12:2)*1024*1024));
    check(sha(raw)===j.id);
    const original=JSON.parse(raw);
    if(j.count) {
      started(j,a);
      report(j,'checking','Looking for matching local episodes and subtitles…');
      const files=await receiveSeason(j,original,{
        alive:()=>alive(a),wait:()=>waitPaused(j,a),
        announce:episodes=>emit('season',{id:j.id,start:j.start,episodes,
          upNext:episodes.length===1 && typeof original.upNext==='string' && /^[A-F0-9]{64}$/.test(original.upNext)
            ? original.upNext : undefined}),
        progress:()=>report(j,j.paused?'paused':'moving'),
        ready:(index,files,created)=>emit('episode',{id:j.id,index,files,created}),
        async next(episode) {
          await sendBlock(send,bytes({episode}));
          return JSON.parse(await receiveBlock(recv,2*1024*1024));
        },
        manifest:(index,hash)=>emit('episodeManifest',{id:j.id,index,hash}),
        async reader(index,store,file,subs) {
          const key=j.id+':'+index;
          if(!readers.has(key)) {
            const reader=await createPreview({file,threshold:j.threshold,notify:info=>{
              if(job===j) emit('preview',{...info,id:j.id,index,subs});
            }});
            if(job!==j || a.cancelled) {reader.close();throw networkError();}
            readers.set(key,reader);
          }
          const reader=readers.get(key);
          reader.attach(store);
          return reader;
        },
        async fetch(f,i,file) {
          await sendBlock(send,bytes({f,i,done:j.done}));
          const data=Buffer.allocUnsafe(sizeOf(file,i));
          for(let off=0;off<data.length;off+=slice) {
            await waitPaused(j,a);
            data.set(await recv.readExact(Math.min(slice,data.length-off)),off);
            progress(j,a,off+slice);
          }
          return data;
        }
      });
      alive(a);
      await sendBlock(send,bytes({finish:true}));
      await timed(a.conn.closed(),3000).catch(()=>{});
      alive(a);
      report(j,'received','Season verified and saved.',{files});
      job=null;
      return;
    }
    if(j.subOnly) {
      check(original.subOnly===true);
      validate(original);
      check(original.files[0].name===j.name && total(original)===j.offerSize);
      j.total=total(original);
      started(j,a);
      report(j,'checking','Checking subtitle…');
      const store=await openSubtitleStore(j.directory,original,()=>alive(a));
      try {
        const todo=order(original).filter(([f,i])=>!store.has(f,i));
        j.done=j.total-todo.reduce((n,[f,i])=>n+sizeOf(original.files[f],i),0);
        report(j,j.paused?'paused':'moving');
        while(todo.length) {
          await waitPaused(j,a);
          const [f,i]=todo.shift();
          await sendBlock(send,bytes({f,i,done:j.done}));
          const data=Buffer.allocUnsafe(sizeOf(original.files[f],i));
          for(let off=0;off<data.length;off+=slice) {
            await waitPaused(j,a);
            data.set(await recv.readExact(Math.min(slice,data.length-off)),off);
            progress(j,a,Math.min(off+slice,data.length));
          }
          alive(a);
          await store.put(f,i,data);
          j.done+=data.length;
          report(j,j.paused?'paused':'moving');
        }
        await waitPaused(j,a);
        const files=await store.finish();
        alive(a);
        await sendBlock(send,bytes({finish:true}));
        await timed(a.conn.closed(),3000).catch(()=>{});
        alive(a);
        report(j,'received','Subtitle received.',{files});
        job=null;
        return;
      } finally {await store.close();}
    }
    validate(original);
    check(original.files[0].name===j.name && total(original)===j.offerSize && original.files.length===j.subs+1);
    const m=j.include?original:{files:original.files.slice(0,1)};
    j.total=total(m);
    started(j,a);
    report(j,'checking','Checking saved chunks…');
    const store=await openStore(j.directory,m,()=>alive(a));
    try {
      const todo=order(m).filter(([f,i])=>!store.has(f,i));
      j.done=j.total-todo.reduce((n,[f,i])=>n+sizeOf(m.files[f],i),0);
      report(j,j.paused?'paused':'moving');
      async function enableReader() {
        const subs=await store.finish(true);
        alive(a);
        if(!j.preview) {
          const preview=await createPreview({file:m.files[0],threshold:j.threshold,notify:info=>{
            if(job===j) emit('preview',{...info,id:j.id,subs});
          }});
          if(job!==j) {preview.close();return;}
          j.preview=preview;
        }
        j.preview.attach(store);
      }
      let attached=false;
      while(todo.length) {
        await waitPaused(j,a);
        if(!attached && j.threshold && todo[0][0]===0) {
          attached=true;
          await enableReader();
        }
        alive(a);
        const priority=j.preview?.priority()??-1;
        const index=priority<0 ? 0 : todo.findIndex(([f,i])=>f===0 && i===priority);
        const [f,i]=todo.splice(Math.max(0,index),1)[0];
        await sendBlock(send,bytes({f,i,done:j.done}));
        const data=Buffer.allocUnsafe(sizeOf(m.files[f],i));
        for(let off=0;off<data.length;off+=slice) {
          await waitPaused(j,a);
          data.set(await recv.readExact(Math.min(slice,data.length-off)),off);
          progress(j,a,Math.min(off+slice,data.length));
        }
        alive(a);
        await store.put(f,i,data);
        if(attached) j.preview?.refresh();
        j.done+=data.length;
        report(j,j.paused?'paused':'moving');
      }
      await waitPaused(j,a);
      report(j,'checking','Verifying complete files…');
      const files=await store.finish();
      alive(a);
      await sendBlock(send,bytes({finish:true}));
      await timed(a.conn.closed(),3000).catch(()=>{});
      alive(a);
      if(j.preview) {
        finishedPreview?.preview.close();
        finishedPreview={id:j.id,preview:j.preview};
      }
      emit('saved',{files,created:store.created()});
      report(j,'received','Verified and saved.',{files,videoHash:m.files[0].hash.toUpperCase()});
      job=null;
    } finally {await store.close();}
  }
  function onMessage(msg,observed) {
    if(!hex(msg?.id)) return;
    let j=job;
    if(msg.kind==='offer') {
      if(j && (j.sender || j.id!==msg.id)) {signal(msg,'busy');return;}
      if(msg.subOnly===true) {
        safeSubtitleName(msg.name);
        check((msg.count??0)===0 && Number.isSafeInteger(msg.total) && msg.total>0 && msg.total<=MAX_SUBTITLE_SHARE_SIZE);
        if(!j) j=job={sender:false,subOnly:true,transient:true,id:msg.id,name:msg.name,total:msg.total,offerSize:msg.total,subs:1,count:0,start:0};
        j.observed=observed;
        j.paused=j.paused || msg.paused===true;
        if(j.directory) acceptOffer(j);
        else report(j,'incoming','Incoming subtitle.');
        return;
      }
      safeName(msg.name,0);
      const count=msg.count??0;
      check(Number.isInteger(count) && count>=0 && count<=LIMIT &&
        (!count || Number.isInteger(msg.start) && msg.start>=0 && msg.start<count));
      check(Number.isSafeInteger(msg.total) && msg.total>0 && msg.total<=(count?512:65)*1024**3 &&
        Number.isInteger(msg.subs) && msg.subs>=0 && msg.subs<=(count?1024:32));
      if(!j) j=job={sender:false,transient:msg.transient===true,id:msg.id,name:msg.name,total:msg.total,offerSize:msg.total,subs:msg.subs,count,start:msg.start};
      j.observed=observed;
      j.paused=j.paused || msg.paused===true;
      if(j.directory) acceptOffer(j);
      else report(j,'incoming',count?'Choose a folder to check for existing episodes and receive the season.':'Choose a folder to receive this movie.');
      return;
    }
    if(!j || msg.id!==j.id) return;
    switch(msg.kind) {
      case 'busy': clear(j,'Partner is busy. Offer the movie again.'); break;
      case 'cancel': clear(j,'Partner stopped the transfer. Partial files kept.'); break;
      case 'accept':
        if(!j.sender || !j.manifest) break;
        j.include=j.subOnly?false:msg.subs===true;
        j.threshold=j.subOnly?0:Number.isInteger(msg.threshold) && msg.threshold>0 && msg.threshold<100?msg.threshold:0;
        j.total=j.subOnly?j.manifest.files[0].size:j.count?(j.include?j.size:j.videoSize)+(j.adjustment??0):(j.include?total(j.manifest):j.manifest.files[0].size);
        j.observed=observed;
        j.accepted=true;
        if(j.paused || msg.paused===true) pause(j,true);
        else startSender(j);
        break;
      case 'listen':
        if(j.sender || !j.directory || typeof msg.token!=='string' || msg.token.length!==24 || typeof msg.relay!=='boolean') break;
        if(msg.relay && !allowed(j)) break;
        {
          j.observed=observed || j.observed;
          const a=attempt(j,msg.token);
          a.relay=msg.relay && allowed(j);
          run(j,a,()=>download(j,a,msg));
        }
        break;
      case 'dial':
        if(j.sender && j.attempt?.token===msg.token) j.attempt?.resolve?.(msg.addr);
        break;
      case 'pause': pause(j,msg.paused===true); break;
      case 'early':
        if(j.sender && j.accepted && !j.threshold) {
          j.threshold=Number.isInteger(msg.threshold) && msg.threshold>0 && msg.threshold<100?msg.threshold:25;
          if(j.state==='moving' || j.state==='paused') report(j,j.state);
        }
        break;
      case 'candidate':
        if(!j.sender || !j.accepted || j.refreshed || j.attempt?.connected || allowed(j)) break;
        j.refreshed=true;
        j.observed=observed || j.observed;
        startSender(j);
        break;
      case 'consent':
        if(j.otherAllowed) break;
        j.otherAllowed=true;
        if(j.sender && j.blocked && allowed(j)) startSender(j);
        break;
    }
  }
  function pause(j,value) {
    j.paused=value;
    if(value && j.sender) releaseSlot();
    report(j,value?'paused':'moving',value?'Transfer paused. Verified chunks are saved.':'');
    if(!value && j.blocked) gate(j);
    if(!value && j.sender && (!j.attempt || (j.blocked && allowed(j)))) startSender(j);
  }
  async function command(cmd) {
    const j=job;
    if(Number.isInteger(cmd.index) && cmd.index>=0) {
      const key=cmd.id+':'+cmd.index;
      if(cmd.action==='release') {readers.get(key)?.close();readers.delete(key);return;}
      if(cmd.action==='seek' && Number.isFinite(cmd.fraction)) {readers.get(key)?.seek(cmd.fraction);return;}
    }
    if(cmd.action==='release') {
      if(finishedPreview?.id===cmd.id) {finishedPreview.preview.close();finishedPreview=null;}
      if(j && j.id===cmd.id) {j.preview?.close();j.preview=null;j.threshold=0;}
      return;
    }
    if(cmd.action==='seek' && j?.id===cmd.id && Number.isFinite(cmd.fraction)) {
      j?.preview?.seek(cmd.fraction);return;
    }
    if(cmd.action==='prepared' && j?.sender && j.id===cmd.id && j.pending?.index===cmd.index) {
      j.pending.resolve(cmd.path);
      j.pending=null;
      return;
    }
    if(cmd.action==='offer' && !j && online) return offer(cmd);
    if(cmd.action==='limit') { applyLimitCommand(cmd); return; }
    if(!j) return;
    switch(cmd.action) {
      case 'early':
        if(!j.sender && j.directory && !j.threshold && cmd.id===j.id && j.state==='moving') {
          // The download loop attaches the range reader at the next movie chunk.
          j.threshold=Number.isInteger(cmd.threshold) && cmd.threshold>0 && cmd.threshold<100?cmd.threshold:25;
          signal(j,'early',{threshold:j.threshold});
          report(j,j.state);
        }
        break;
      case 'save':
        if(!j.sender && !j.directory && cmd.id===j.id && online) {
          j.directory=cmd.directory; j.include=cmd.include===true;
          j.threshold=Number.isInteger(cmd.threshold) && cmd.threshold>0 && cmd.threshold<100?cmd.threshold:0;
          acceptOffer(j);
        }
        break;
      case 'cancel':signal(j,'cancel');clear(j,'Stopped. Choose the same folder next time to resume.');break;
      case 'pause': signal(j,'pause',{paused:cmd.paused});pause(j,cmd.paused);break;
      case 'policy':
        if(settings().autoAllowRelayTransfers && !j.paused) approve(j);
        break;
      case 'relay':
        if(cmd.id===j.id) approve(j);
        break;
    }
  }
  return {connected,disconnected, get busy(){return !!job;},
    upgraded(){
      const j=job;
      if(!j || j.sender || !j.directory || j.attempt?.connected || allowed(j) || settings().local) return;
      signal(j,'candidate');
    },
    async drain(){
      const j=job;
      if(!j?.sender) return;
      signal(j,'cancel');clear(j,'Stopped for replacement.');
      await Promise.allSettled([j.task,j.shared?.plan]);
    },
    cancel(){if(job){signal(job,'cancel');clear(job,'Stopped.');}},
    message(msg,observed) {try {onMessage(msg,observed);} catch {if(job) fail(job,Error('Invalid transfer metadata'));}},
    command(cmd) {command(cmd).catch(e=>{if(job) fail(job,e);});}};
}
module.exports={createBulk,TokenBucketLimiter};
