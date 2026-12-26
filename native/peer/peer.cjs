'use strict';
const { Endpoint, EndpointId, EndpointAddr, RelayMode } = require('@number0/iroh');
const { randomBytes, createHmac, timingSafeEqual } = require('node:crypto');
const { createInterface } = require('node:readline');
const { setTimeout: sleep } = require('node:timers/promises');
const {createBulk,TokenBucketLimiter}=require('./bulk.cjs');
const {mapUdpPort}=require('./portmap.cjs');
const {
  generateShortCode,
  isShortCode,
  DhtRoomPublisher,
  resolveShortCode,
  HostSecurityGate,
} = require('./short-code.cjs');
const alpn = [...Buffer.from('siderow/1')];
process.stdout.on('error',error=>{if(error.code==='EPIPE') process.exit(0);else throw error;});
const emit = (event, value = '') => process.stdout.write(JSON.stringify({event, value}) + '\n');
const nonce = () => randomBytes(16).toString('hex');
const close = conn => conn?.close(0n, []);
const {Scheduler,SharedOffer}=require('./scheduler.cjs');
let endpoint, host, secret, room, expires, pinned, started=false, portMapping=null, expiryTimer=null;
function parseRelayUrl(raw) {
  if(!raw) return '';
  const url=new URL(String(raw).trim());
  const isLoopback=url.hostname==='localhost' || url.hostname==='127.0.0.1' || url.hostname==='[::1]' || url.hostname==='::1';
  const ok=(url.protocol==='https:' || (url.protocol==='http:' && isLoopback)) && !url.username && !url.password && !url.hash;
  check(ok);
  return url.href;
}
function parseHostPort(raw) {
  if(raw===undefined || raw===null || raw==='' || raw===0) return 0;
  const n=Number(raw);
  check(Number.isInteger(n) && n>=1024 && n<=65535);
  return n;
}
function parseBoundPort(sockets) {
  if(!Array.isArray(sockets)) return 0;
  for(const s of sockets) {
    const m=String(s).match(/:(\d+)$/);
    if(m) return Number(m[1]);
  }
  return 0;
}
function cleanupMapping() {
  if (expiryTimer) { clearTimeout(expiryTimer); expiryTimer = null; }
  const m=portMapping;
  portMapping=null;
  if(m?.cleanup) m.cleanup().catch(()=>{});
  const pub=dhtPublisher;
  dhtPublisher=null;
  if(pub) pub.close().catch(()=>{});
}
process.on('exit',cleanupMapping);
process.on('SIGINT',()=>{cleanupMapping();process.exit(0);});
process.on('SIGTERM',()=>{cleanupMapping();process.exit(0);});
let appEpoch='', capacity, ownName, hostOnly=false, timelineOnly=false, scheduler, batch, roomPlaylist=null, roomUrl=null;
let shortCode='', dhtPublisher=null, dhtEnabled=false;
const securityGate=new HostSecurityGate();
const uploadLimiter=new TokenBucketLimiter();
// Each approved peer maps to the room secret it proved, so rotating the code does not lock it out.
const sessions=new Map(),approved=new Map(),blocked=new Set(),pending=new Map(),links=new Map(),reactionTimes=new Map();
const controls=new Set(['play','pause','seek','step','rate','switch','select','advance','nextrequest','cancelnext','playlist','playlist_op','url_load']);
const ALLOWED_REACTIONS=new Set(['😂','🔥','😱','❤️','👏','💀']);
const PLAYLIST_MAX_ITEMS=128;
const PLAYLIST_MAX_BYTES=20480;
const URL_MAX_LENGTH=2048;
const REACTION_MAX=3;
const REACTION_WINDOW_MS=2000;
const cleanName=s=>typeof s==='string'?Array.from(s.normalize('NFC').replace(/[\p{Cc}\p{Cf}]/gu,'').trim()).slice(0,32).join(''):'';
const cleanTitle=s=>typeof s==='string'?Array.from(s.normalize('NFC').replace(/[\p{Cc}\p{Cf}]/gu,'').trim()).slice(0,160).join(''):'';
function sanitizeMediaUrl(raw) {
  if(typeof raw!=='string') return '';
  const trimmed=raw.trim();
  if(!trimmed || trimmed.length>URL_MAX_LENGTH || trimmed.startsWith('-') || /[\p{Cc}]/u.test(trimmed)) return '';
  try {
    const parsed=new URL(trimmed);
    if((parsed.protocol!=='http:' && parsed.protocol!=='https:') || !parsed.hostname || parsed.username || parsed.password) return '';
    return parsed.href;
  } catch {
    return '';
  }
}
function sanitizeRoomUrl(raw) {
  if(!raw || typeof raw!=='object') return null;
  const url=sanitizeMediaUrl(raw.url);
  if(!url) return null;
  let fallbackTitle='Stream';
  try { fallbackTitle=cleanTitle(new URL(url).hostname)||'Stream'; } catch {}
  const title=cleanTitle(raw.title)||fallbackTitle;
  const durationMs=Number.isSafeInteger(raw.durationMs) && raw.durationMs>=0 ? raw.durationMs : 0;
  const revision=Number.isSafeInteger(raw.revision) && raw.revision>=0 ? raw.revision : 0;
  return {url,title,durationMs,revision};
}
function checkReactionLimit(peerId, nowMs=Date.now()) {
  let list=reactionTimes.get(peerId);
  if(!list) { list=[]; reactionTimes.set(peerId,list); }
  while(list.length && nowMs-list[0]>=REACTION_WINDOW_MS) list.shift();
  if(list.length>=REACTION_MAX) return false;
  list.push(nowMs);
  return true;
}
function sanitizePlaylist(raw) {
  if(!raw || typeof raw!=='object' || !Array.isArray(raw.items)) return null;
  if(raw.items.length>PLAYLIST_MAX_ITEMS) return null;
  const revision=Number.isSafeInteger(raw.revision) && raw.revision>=0 ? raw.revision : 0;
  const items=[];
  for(const item of raw.items) {
    if(!item || typeof item!=='object') return null;
    const id=typeof item.id==='string' ? item.id.trim().slice(0,32) : '';
    const title=cleanTitle(item.title);
    if(!id || !title) return null;
    const durationMs=Number.isSafeInteger(item.durationMs) && item.durationMs>=0 ? item.durationMs : 0;
    const size=Number.isSafeInteger(item.size) && item.size>=0 ? item.size : 0;
    const fileHash=typeof item.fileHash==='string' && /^[0-9a-fA-F]{64}$/.test(item.fileHash) ? item.fileHash.toUpperCase() : '';
    let url='';
    if(item.url!==undefined && item.url!==null && item.url!=='') {
      url=sanitizeMediaUrl(item.url);
      if(!url) return null;
    }
    const cleanItem={id,title,durationMs,fileHash,size};
    if(url) cleanItem.url=url;
    items.push(cleanItem);
  }
  let activeIndex=Number.isInteger(raw.activeIndex) ? raw.activeIndex : -1;
  if(activeIndex< -1 || activeIndex>=items.length) activeIndex=-1;
  const clean={revision,activeIndex,items};
  if(Buffer.byteLength(JSON.stringify(clean),'utf8')>PLAYLIST_MAX_BYTES) return null;
  return clean;
}
let stats={};
function roster() {
  if(!host || !endpoint) return;
  const members=[{peerId:room,name:ownName,role:'host',...stats[room]},
    ...Array.from(sessions.values(),s=>({peerId:s.remote,name:s.name,role:'guest',...stats[s.remote],
      transferProgress:links.get(s.remote)?.progress??0}))];
  const value={
    members:members.map(m=>({ready:false,matchTier:'Waiting',rttMs:0,offsetMs:0,transferProgress:0,...m})),
    hostOnly,
    timelineOnly,
    roomLocked:securityGate.roomLocked,
    knockToJoin:securityGate.knockToJoin,
  };
  emit('roster',value);
  for(const s of sessions.values()) queue(s,{epoch:s.epoch,roster:value});
}
function emitSecurityState() {
  if(!host) return;
  emit('securityState', securityGate.snapshot());
}
function prompt() {
  const first=pending.values().next().value;
  if(!first) {emit('dismiss');return;}
  emit('approval',{peerId:first.remote,name:first.name,pendingCount:pending.size});
  emit('request',first.remote.slice(0,10));
}
function report(id,event,value) {
  const link=links.get(id);
  if(event==='transfer') {
    link.progress=value.total?Math.min(100,Math.floor(value.done*100/value.total)):0;
    const offer=link.offer;
    if(offer && value.sender) {
      offer.status.set(id,value);
      if(value.state==='idle'||value.state==='sent') {
        offer.release(id);
        link.offer=null;
        if(!offer.ids.size) {
          offer.pending?.reject(Error('Transfer cancelled'));
          if(batch===offer) batch=null;
        }
      }
      if(offer.ids.size) {
        value=offer.aggregate();
        if(!value) return;
      }
    }
  }
  emit(event,value);
}
function getLink(id) {
  if(!links.has(id)) {
    const link={};
    link.bulk=createBulk((event,value)=>report(id,event,value),packet=>{
      const s=sessions.get(id);
      if(!s) return;
      const paths=s.conn.paths().filter(p=>p.isIp);
      const observed=(paths.find(p=>p.isSelected)??paths[0])?.remoteAddr;
      queue(s,{epoch:s.epoch,bulk:packet,observed});
    },()=>({local,relay,autoAllowRelayTransfers,scheduler,limiter:uploadLimiter,peerId:id}));
    links.set(id,link);
  }
  return links.get(id);
}
function transfer(cmd) {
  if(cmd.action==='policy') autoAllowRelayTransfers=cmd.autoAllowRelayTransfers===true;
  if(cmd.action==='limit') {
    if(cmd.capMbps!==undefined && Number(cmd.capMbps)>0) uploadLimiter.setLimitMbps(cmd.capMbps);
    else if(cmd.cap!==undefined && Number(cmd.cap)>0) uploadLimiter.setLimitMiBps(cmd.cap);
    else if(cmd.capMbps!==undefined || cmd.cap!==undefined) uploadLimiter.setLimitMbps(0);
  }
  if(cmd.action==='prepared' && batch?.pending && batch.pending.index===cmd.index) {
    batch.pending.resolve(cmd.path);batch.pending=null;return;
  }
  if(cmd.action==='offer' && host) {
    if(batch) return;
    if(cmd.capMbps!==undefined && Number(cmd.capMbps)>0) uploadLimiter.setLimitMbps(cmd.capMbps);
    else if(cmd.cap!==undefined && Number(cmd.cap)>0) uploadLimiter.setLimitMiBps(cmd.cap);
    else if(cmd.capMbps!==undefined || cmd.cap!==undefined) uploadLimiter.setLimitMbps(0);
    const ids=[...sessions.keys()].filter(id=>(!cmd.targets || cmd.targets.includes(id))&&!getLink(id).bulk.busy);
    if(!ids.length) {emit('transfer',{state:'idle',detail:'No available recipients.'});return;}
    batch=new SharedOffer(ids,emit);
    batch.group=ids.length>1;batch.temporary=cmd.temporary===true;
    emit('consumers',ids);
    for(const id of ids) {
      const link=getLink(id);
      link.offer=batch;
      link.bulk.command({...cmd,shared:batch});
    }
    return;
  }
  for(const [id,link] of links) if(!cmd.peerId || cmd.peerId===id) link.bulk.command(cmd);
}
let local, relay, address, autoAllowRelayTransfers;
function queue(s,msg) {
  s.queue=s.queue.then(()=>write(s.send,msg)).catch(()=>close(s.conn));
}
function redactInvites(text) {
  return String(text ?? '').replace(/SR1-[A-Za-z0-9_-]+/g, 'SR1-[redacted]');
}
function parseInviteCode(raw) {
  check(typeof raw === 'string' && raw.startsWith('SR1-'));
  const body = raw.slice(4);
  if (raw.length <= 128) {
    check(body.length > 0 && body.length % 4 !== 1 && /^[A-Za-z0-9_-]+$/.test(body));
    const buf = Buffer.from(body, 'base64url');
    check(buf.toString('base64url') === body);
    check(buf.length >= 69 && buf.length <= 93);
    const flags = buf[0];
    check((flags & 0x07) === 1 && (flags & 0xe0) === 0);
    const hasCustomRelay = (flags & 0x08) !== 0;
    const isHttp = (flags & 0x10) !== 0;
    check(hasCustomRelay || !isHttp);
    const room = buf.subarray(1, 33).toString('hex');
    const key = buf.subarray(33, 65).toString('hex');
    const expires = buf.readUInt32BE(65) * 1000;
    check(expires > Date.now());
    let customRelay = '';
    if (hasCustomRelay) {
      check(buf.length >= 71);
      const relayLen = buf[69];
      check(relayLen >= 1 && relayLen <= 23 && buf.length === 70 + relayLen);
      const stripped = new TextDecoder('utf-8', { fatal: true }).decode(buf.subarray(70, 70 + relayLen));
      check(stripped.length > 0 && !stripped.includes('://'));
      customRelay = parseRelayUrl((isHttp ? 'http://' : 'https://') + stripped);
      const normalizedIsHttp = customRelay.startsWith('http://');
      check(normalizedIsHttp === isHttp);
    } else {
      check(buf.length === 69);
    }
    return {
      room,
      key,
      expires,
      addrs: [],
      relay: customRelay,
      hint: customRelay || null,
    };
  }
  check(raw.length <= 2048);
  const code = JSON.parse(Buffer.from(body, 'base64url').toString());
  check(/^[0-9a-f]{64}$/.test(code.key) && /^[0-9a-f]{64}$/.test(code.room));
  check(Number.isSafeInteger(code.expires) && code.expires > Date.now());
  check(Array.isArray(code.addrs) && code.addrs.length <= 10);
  return {
    room: code.room,
    key: code.key,
    expires: code.expires,
    addrs: code.addrs,
    relay: typeof code.relay === 'string' ? code.relay : '',
    hint: code.hint ?? null,
  };
}
function currentDirectAddrs(limitCount = 10) {
  let addrs = endpoint.addr().directAddresses().slice(0, limitCount);
  if (portMapping) {
    const extAddr = `${portMapping.externalIp}:${portMapping.externalPort}`;
    addrs = [extAddr, ...addrs.filter(a => a !== extAddr)].slice(0, limitCount);
  }
  return addrs;
}
function emitHostInvite() {
  if (!host || !endpoint || !secret || !room) return null;
  expires = Date.now() + 600000;
  const hint = endpoint.addr().relayUrl() || (relay ? relay : null);
  const addrs = currentDirectAddrs(10);
  const invite = {room, key:secret.toString('hex'), expires, addrs, hint};
  if (!local && relay) invite.relay = relay;
  emit('invite', 'SR1-' + Buffer.from(JSON.stringify(invite)).toString('base64url'));
  if (shortCode) emit('shortCode', shortCode);
  if (expiryTimer) clearTimeout(expiryTimer);
  expiryTimer = setTimeout(() => {
    if (!approved.size && !dhtEnabled && Date.now() >= expires) fatal('Invite expired. Create a fresh room.');
  }, 600000);
  return hint;
}
async function publishShortCode(rotate = false) {
  if (!host || !endpoint || !secret || !room || !shortCode) return;
  if (!dhtEnabled) {
    emit('dhtStatus', 'unavailable');
    return;
  }
  if (!dhtPublisher) {
    dhtPublisher = new DhtRoomPublisher({
      onStatus: (status, detail) => {
        if (status === 'published') expires = Date.now() + 3600000;
        emit('dhtStatus', status);
        if (detail?.reannounce && host && endpoint) emitSecurityState();
      },
    });
  }
  const info = {
    code: shortCode,
    nodeId: room,
    relayUrl: (!local && relay) ? relay : (endpoint.addr().relayUrl() || ''),
    directAddrs: currentDirectAddrs(4),
    roomSecret: secret.toString('hex'),
  };
  if (rotate) await dhtPublisher.rotate(info);
  else await dhtPublisher.publish(info);
}
function fatal(message) { emit('error', redactInvites(message)); process.exitCode = 1; setTimeout(() => process.exit(1), 50); }
function check(value) { if (!value) throw new Error('Rejected'); }
function limit(promise, ms) {
  let timer;
  return Promise.race([promise, new Promise((_, reject) => {
    timer = setTimeout(() => reject(new Error('Timeout')), ms);
  })]).finally(() => clearTimeout(timer));
}
function proof(key, ...parts) {
  return createHmac('sha256', key).update(JSON.stringify(['siderow/1', room, ...parts])).digest();
}
async function read(recv) {
  const size = Buffer.from(await recv.readExact(4)).readUInt32BE();
  check(size > 0 && size <= 24576);
  return JSON.parse(Buffer.from(await recv.readExact(size)).toString());
}
function write(send, object) {
  const data = Buffer.from(JSON.stringify(object));
  check(data.length <= 24576);
  const head = Buffer.alloc(4);
  head.writeUInt32BE(data.length);
  return send.writeAll([...head, ...data]);
}
async function authenticate(conn) {
  const remote = conn.remoteId().toString();
  if (host) {
    check(!blocked.has(remote));
    const gate = securityGate.canAcceptIncoming(remote, Date.now());
    check(gate.ok);
  } else {
    check(remote === room);
  }
  const me = endpoint.id().toString();
  const stream = host ? await conn.acceptBi() : await conn.openBi();
  const send = stream.send, recv = stream.recv;
  let epoch,name,key=secret;
  if (host) {
    try {
      const hello=await read(recv);
      const {challenge}=hello;
      name=cleanName(hello.name)||"Guest";
      check(/^[0-9a-f]{32}$/.test(challenge));
      epoch = nonce();
      await write(send, {epoch});
      const { mac } = await read(recv);
      check(typeof mac === 'string' && /^[0-9a-f]{64}$/i.test(mac));
      key = approved.get(remote) ?? secret;
      const expected = proof(key, me, remote, challenge, epoch);
      const supplied = Buffer.from(mac, 'hex');
      check(supplied.length === expected.length && timingSafeEqual(expected, supplied));
      securityGate.resetFailures(remote);
    } catch (err) {
      const sec = securityGate.recordFailure(remote, Date.now(), approved.has(remote));
      if (sec.banned) {
        blocked.add(remote);
        emit('security', { kind: 'peerBanned', peerId: remote });
        emitSecurityState();
      }
      if (sec.circuitBreaker) {
        emit('security', { kind: 'circuitBreaker', cooldownSeconds: sec.cooldownSeconds, until: sec.cooldownUntil });
        emitSecurityState();
      }
      throw err;
    }
  } else {
    const challenge = nonce();
    await write(send, {challenge,name:ownName});
    epoch = (await read(recv)).epoch;
    check(/^[0-9a-f]{32}$/.test(epoch));
    await write(send, {mac: proof(key, remote, me, challenge, epoch).toString('hex')});
  }
  return {conn, remote, send, recv, epoch, name, key, queue:Promise.resolve()};
}
async function serve(conn) {
  let session;
  try {
    session = await limit(authenticate(conn), 10000);
    const {remote, send, recv, epoch} = session;
    if (host) {
      check(!blocked.has(remote) && !sessions.has(remote) && !pending.has(remote));
      check(securityGate.canAcceptIncoming(remote, Date.now()).ok);
      check(sessions.size+pending.size<capacity-1);
      if(!approved.has(remote)) {
        check(Date.now()<expires);
        if (securityGate.knockToJoin) {
          check(securityGate.canAcceptPendingKnock(pending.size));
          const decision=Promise.withResolvers();
          pending.set(remote,{remote,name:session.name,...decision});
          if(pending.size===1) prompt();
          try {
            check(await limit(Promise.race([decision.promise,conn.closed().then(()=>false)]),60000));
            check(Date.now()<expires && !blocked.has(remote) && !securityGate.isBanned(remote));
            approved.set(remote,session.key);
          } finally {
            const front=pending.keys().next().value===remote;
            pending.delete(remote);
            if(front) prompt();
          }
        } else {
          approved.set(remote,session.key);
        }
      }
      check(!blocked.has(remote) && sessions.size<capacity-1 && !sessions.has(remote));
      sessions.set(remote,session);
      await write(send, {accepted:epoch,name:ownName});
    } else {
      emit('waiting', endpoint.id().toString().slice(0,10));
      const welcome=await limit(read(recv),65000);
      check(welcome.accepted===epoch);
      session.name=cleanName(welcome.name)||'Host';
      sessions.set(remote,session);
      pinned = remote;
    }
    check(sessions.get(remote)===session && !blocked.has(remote));
    if(!appEpoch) {appEpoch=epoch;emit('connected',appEpoch);}
    const link=getLink(remote);
    link.bulk.connected();
    roster();
    if(host && roomPlaylist) queue(session,{epoch,playlist:roomPlaylist});
    if(host && roomUrl && !timelineOnly) queue(session,{epoch,roomUrl});
    emit('joined',{peerId:remote,name:session.name,epoch});
    let count = 0, reset = Date.now();
    while (true) {
      const msg = await limit(read(recv), 6000);
      if (Date.now() - reset >= 1000) { count = 0; reset = Date.now(); }
      check(++count <= 80 && msg.epoch === epoch);
      check(sessions.get(remote)===session && !blocked.has(remote));
      if(msg.roster) {if(!host) emit('roster',msg.roster);continue;}
      if(msg.playlist) {if(!host) { const pl=sanitizePlaylist(msg.playlist); if(pl) emit('playlist',pl); } continue;}
      if(Object.prototype.hasOwnProperty.call(msg,'roomUrl')) {
        if(!host) {
          if(msg.roomUrl===null) emit('roomUrl',null);
          else { const cleanUrl=sanitizeRoomUrl(msg.roomUrl); if(cleanUrl) emit('roomUrl',cleanUrl); }
        }
        continue;
      }
      if(msg.kicked && !host) {pinned=null;expires=0;emit('kicked');break;}
      if(msg.bulk) {
        if(host && msg.bulk.kind==='offer' && ((sessions.size>1 && !msg.bulk.subOnly) || batch)) {
          queue(session,{epoch,bulk:{kind:'busy',id:msg.bulk.id}});
        } else link.bulk.message(msg.bulk,typeof msg.observed==='string'?msg.observed:'');
        continue;
      }
      // The desktop JSON reader accepts case-insensitive property names.
      // Reject alternate spellings before adding the authenticated sender.
      if(host && Object.keys(msg).some(key=>/^(fromid|actor|origin|type|epoch)$/i.test(key) &&
          !['fromId','actor','origin','type','epoch'].includes(key))) continue;
      if(msg.type==='reaction') {
        if(typeof msg.emoji!=='string' || !ALLOWED_REACTIONS.has(msg.emoji)) continue;
        if(!checkReactionLimit(remote)) continue;
      }
      if(host && hostOnly && controls.has(msg.type)) continue;
      if(host && timelineOnly && msg.type==='url_load') continue;
      msg.epoch=appEpoch;
      if(msg.type) {
        msg.fromId=remote;
        if(host) {msg.origin='guest';msg.actor=remote;}
      }
      emit('message',msg);
    }
  } finally {
    close(conn);
    if(session && sessions.get(session.remote)===session) {
      const id=session.remote;
      sessions.delete(id);
      const link=links.get(id);
      if(link && (blocked.has(id) || link.offer?.temporary || link.offer?.group)) link.bulk.cancel();
      link?.bulk.disconnected();
      if(!link?.bulk.busy) links.delete(id);
      delete stats[id];
      reactionTimes.delete(id);
      emit('left',id);
      roster();
      if(!sessions.size) {appEpoch='';emit('lost');}
    }
  }
}
async function listen() {
  let inFlight = 0;
  while (true) {
    const incoming = await endpoint.acceptNext();
    if (!incoming) return;
    if (inFlight >= capacity+4) { await incoming.refuse(); continue; }
    inFlight++;
    (async () => {
      const accepting = await incoming.accept();
      await serve(await limit(accepting.connect(), 10000));
    })().catch(() => {}).finally(() => inFlight--);
  }
}
async function dial() {
  let attempts = 0;
  while (pinned || Date.now() < expires) {
    try {
      const conn = await endpoint.connect(address, alpn);
      await serve(conn);
    } catch { if (!pinned && ++attempts >= 3) return fatal('Could not join. Check the invite and relay settings.'); }
    await sleep(Math.min(5000, 750 * (attempts + 1)));
  }
  fatal('Invite expired. Ask for a new code.');
}
async function start(opts) {
  host = opts.host;
  capacity=Math.max(2,Math.min(16,Math.trunc(opts.capacity)||8));
  if(opts.uploadLimitMbps!==undefined && Number(opts.uploadLimitMbps)>0) uploadLimiter.setLimitMbps(opts.uploadLimitMbps);
  else uploadLimiter.setLimitMbps(0);
  scheduler=new Scheduler(opts.streams,uploadLimiter);
  ownName=cleanName(opts.name)||(host?'Host':'Guest');
  hostOnly=opts.hostOnly===true;
  timelineOnly=opts.timelineOnly===true;
  securityGate.knockToJoin=opts.knockToJoin!==false;
  securityGate.roomLocked=opts.roomLocked===true;
  autoAllowRelayTransfers=opts.autoAllowRelayTransfers===true;
  local = opts.local === true;
  dhtEnabled = !local;
  const hostPort = host ? parseHostPort(opts.hostPort) : 0;
  const enablePortMapping = host && !local && opts.portMapping === true;
  let configuredRelay = local ? '' : parseRelayUrl(opts.relay || '');
  let code = null;
  if (!host) {
    if (isShortCode(opts.code)) {
      emit('resolving', opts.code);
      code = await resolveShortCode(opts.code);
    } else {
      code = parseInviteCode(opts.code);
    }
    room = code.room; expires = code.expires; secret = Buffer.from(code.key,'hex');
    if (!local && !configuredRelay && typeof code.relay === 'string' && code.relay) {
      configuredRelay = parseRelayUrl(code.relay);
    }
  }
  relay = configuredRelay;
  const builder = Endpoint.builder();
  if (local || relay) {
    builder.applyMinimal();
    if (local) builder.relayMode(RelayMode.disabled());
    else builder.relayMode(RelayMode.customFromUrls([relay]));
  } else builder.applyN0();
  builder.alpns([alpn]);
  if (host && hostPort > 0) builder.bindAddr(`0.0.0.0:${hostPort}`);
  try {
    endpoint = await builder.bind();
  } catch (err) {
    if (host && hostPort > 0) {
      emit('portInUse', { port: hostPort });
      fatal(`UDP port ${hostPort} is already in use. Choose another port in Preferences → Network or retry with an automatic port.`);
      return;
    }
    throw err;
  }
  emit("self",endpoint.id().toString());
  if (host) {
    const boundPort = hostPort || parseBoundPort(endpoint.boundSockets?.() ?? []);
    if (!local) {
      const onlineTask = limit(endpoint.online(), 4000).catch(() => {});
      const mapTask = enablePortMapping && boundPort > 0
        ? mapUdpPort(boundPort, { timeoutMs: 1200 }).catch(() => null)
        : Promise.resolve(null);
      const [, mapped] = await Promise.all([onlineTask, mapTask]);
      if (mapped) {
        portMapping = mapped;
        await endpoint.addExternalAddr?.(`${mapped.externalIp}:${mapped.externalPort}`).catch(() => {});
      }
    }
    secret = randomBytes(32);
    shortCode = generateShortCode();
    room = endpoint.id().toString();
    const hint = emitHostInvite();
    emitSecurityState();
    if (!local && !hint) emit('offline');
    if (dhtEnabled) {
      publishShortCode(false).catch(() => emit('dhtStatus', 'unavailable'));
    } else {
      emit('dhtStatus', 'unavailable');
    }
    return listen();
  }
  let hint = null;
  if (!local && relay) hint = relay;
  else if (!local && code.hint && RelayMode.defaultMode().relayMap().contains(code.hint)) hint = code.hint;
  address = new EndpointAddr(EndpointId.fromString(room), hint, code.addrs);
  return dial();
}
if (require.main === module) {
  // A control upgrade can reveal a new public candidate for the separate
  // direct-only bulk socket. Never treat the room path as the file path.
  setInterval(()=>{
    for(const s of sessions.values()) {
      const link=links.get(s.remote);
      if(!link?.bulk.busy) continue;
      const direct=s.conn.paths().some(p=>p.isSelected && p.isIp);
      if(direct && link.direct===false) link.bulk.upgraded();
      link.direct=direct;
    }
  },200);
  setInterval(() => {
    const active=sessions.values().next().value;
    if (!active) return;
    roster();
    const path = active.conn.paths().find(p => p.isSelected);
    if (path) emit('path', path.isIp ? 'Direct' : path.isRelay ? 'Relayed' : 'Connecting');
  }, 1500);
  createInterface({input:process.stdin}).on('close', () => process.exit()).on('line', line => {
    const cmd = JSON.parse(line);
    if (cmd.op === 'start' && !started) {
      started = true;
      start(cmd).catch(() => fatal('Room unavailable. Check invite, connection and HTTPS relay.'));
    } else if(cmd.op==='accept'||cmd.op==='decline') {
      const first=pending.values().next().value;
      if(first && (!cmd.peerId||first.remote===cmd.peerId)) first.resolve(cmd.op==='accept');
    } else if(cmd.op==='send' && appEpoch && cmd.value.epoch===appEpoch) {
      for(const s of sessions.values()) if(!cmd.to || cmd.to===s.remote)
        queue(s,{...cmd.value,epoch:s.epoch});
    } else if(cmd.op==='transfer') transfer(cmd);
    else if(host && cmd.op==='quiesce') {
      Promise.all([...links.values()].map(l=>l.bulk.drain())).then(()=>emit('quiesced'));
    } else if(cmd.op==='drop') {
      for(const s of sessions.values()) if(!cmd.peerId || s.remote===cmd.peerId) close(s.conn);
    } else if(host && cmd.op==='kick') {
      const id=cmd.peerId;
      if(typeof id!=='string' || !/^[0-9a-f]{64}$/.test(id) || id===room) return;
      // Block first: the guest may have dropped out just before the kick and be about to reconnect.
      blocked.add(id);approved.delete(id);
      pending.get(id)?.resolve(false);
      const s=sessions.get(id),link=links.get(id);
      link?.bulk.cancel();
      if(!s) {
        if(!link?.bulk.busy) links.delete(id);
        return;
      }
      queue(s,{epoch:s.epoch,kicked:true});
      setTimeout(()=>close(s.conn),80);
    } else if(host && cmd.op==='permissions') {
      hostOnly=!!cmd.hostOnly;
      if(cmd.timelineOnly!==undefined) timelineOnly=!!cmd.timelineOnly;
      roster();
    }
    else if(host && cmd.op==='timelineOnly') {timelineOnly=!!cmd.timelineOnly;roster();}
    else if(host && cmd.op==='security') {
      if(cmd.roomLocked!==undefined) securityGate.roomLocked=!!cmd.roomLocked;
      if(cmd.knockToJoin!==undefined) securityGate.knockToJoin=!!cmd.knockToJoin;
      emitSecurityState();
      roster();
    }
    else if(host && cmd.op==='rotateCode') {
      secret = randomBytes(32);
      shortCode = generateShortCode();
      emitHostInvite();
      if (dhtEnabled) {
        publishShortCode(true).catch(() => emit('dhtStatus', 'unavailable'));
      }
      emitSecurityState();
    }
    else if(host && cmd.op==='playlist') {
      const pl=sanitizePlaylist(cmd.value);
      if(pl) {
        roomPlaylist=pl;
        for(const s of sessions.values()) queue(s,{epoch:s.epoch,playlist:roomPlaylist});
      }
    }
    else if(host && cmd.op==='roomUrl') {
      if(timelineOnly) return;
      if(cmd.value===null) {
        roomUrl=null;
        for(const s of sessions.values()) queue(s,{epoch:s.epoch,roomUrl:null});
      } else {
        const cleanUrl=sanitizeRoomUrl(cmd.value);
        if(cleanUrl) {
          roomUrl=cleanUrl;
          for(const s of sessions.values()) queue(s,{epoch:s.epoch,roomUrl});
        }
      }
    }
    else if(host && cmd.op==='renewInvite') {emitHostInvite();}
    else if(host && cmd.op==='stats') {stats=cmd.stats;roster();}
  });
}
module.exports = { parseInviteCode, redactInvites, sanitizePlaylist, sanitizeRoomUrl, ALLOWED_REACTIONS, checkReactionLimit };
