'use strict';
const http=require('node:http');
const {randomBytes}=require('node:crypto');
const {once}=require('node:events');
const {CHUNK,sha,videoType}=require('./storage.cjs');

function parseRange(value,size) {
  if(!value || value.includes(',')) return [0,size-1,false];
  const m=/^bytes=(\d*)-(\d*)$/i.exec(value);
  if(!m || (!m[1]&&!m[2])) return null;
  const start=m[1]?Number(m[1]):Math.max(0,size-Number(m[2]));
  const end=m[1]&&m[2]?Math.min(size-1,Number(m[2])):size-1;
  return start<=end && start<size ? [start,end,true] : null;
}

// A token names exactly one movie. Paths and credentials never leave the receiving machine.
async function createPreview({file,threshold,notify}) {
  const size=file.size, last=file.chunks.length-1;
  const type=videoType(file.name);
  if(!type) throw Error('Unsupported preview format');
  const suffix=require('node:path').extname(file.name).slice(1).toLowerCase();
  const path='/'+randomBytes(32).toString('hex')+'/movie.'+suffix;
  let store,host,url,closed=false,unlocked=false,hint=-1;
  const pending=new Map();
  function priority() {
    // Give a new seek precedence over the previous HTTP request's read-ahead.
    if(hint>=0 && !store.has(0,hint)) return hint;
    for(const i of [...pending.values()].reverse()) if(!store.has(0,i)) return i;
    if(hint>=0) {
      while(hint<=last && store.has(0,hint)) hint++;
      if(hint<=last) return hint;
      hint=-1;
    }
    return -1;
  }
  function refresh() {
    if(!store || closed) return;
    for(const [wake,i] of pending) if(store.has(0,i)) wake();
    const ranges=[];
    for(let i=0;i<=last;) {
      if(!store.has(0,i)) {i++; continue;}
      const start=i;
      while(i<=last && store.has(0,i)) i++;
      ranges.push([start*CHUNK,Math.min(size,i*CHUNK)]);
    }
    const prefix=ranges[0]?.[0]===0?ranges[0][1]:0;
    if(!unlocked && prefix*100>=size*threshold && store.has(0,last)) unlocked=true;
    if(unlocked) notify({url,prefix,size,ranges,blocked:pending.size>0,hash:file.hash.toUpperCase()});
  }
  async function available(i,res) {
    if(store.has(0,i)) return;
    await new Promise((resolve,reject)=>{
      function wake() {
        clearTimeout(timeout);
        pending.delete(wake);
        res.off('close',wake);
        if(!closed && store.has(0,i)) resolve();
        else reject(Error('Unavailable'));
      }
      const timeout=setTimeout(wake,120000);
      res.once('close',wake);
      pending.set(wake,i);
      refresh();
    }).finally(refresh);
  }
  async function serve(req,res) {
    if(closed || !unlocked || req.headers.host!==host || req.url!==path || req.headers.origin)
      return res.writeHead(404).end();
    if(!['GET','HEAD'].includes(req.method)) return res.writeHead(405).end();
    const range=parseRange(req.headers.range,size);
    if(!range) return res.writeHead(416,{'Content-Range':'bytes */'+size}).end();
    const [start,end,partial]=range;
    const headers={'Accept-Ranges':'bytes','Content-Length':end-start+1,'Cache-Control':'no-store',
      'Content-Type':type};
    if(partial) headers['Content-Range']='bytes '+start+'-'+end+'/'+size;
    if(req.method==='HEAD') return res.writeHead(partial?206:200,headers).end();
    for(let pos=start;pos<=end && !res.destroyed;) {
      const i=Math.floor(pos/CHUNK);
      await available(i,res);
      if(res.destroyed) return;
      const data=await store.readMovie(i);
      if(sha(data)!==file.chunks[i]) throw Error('Changed movie chunk');
      if(res.destroyed) return;
      if(!res.headersSent) res.writeHead(partial?206:200,headers);
      const next=Math.min(end+1,(i+1)*CHUNK);
      const block=data.subarray(pos-i*CHUNK,next-i*CHUNK);
      // Backpressure keeps VLC read-ahead bounded, including on an aborted seek.
      await new Promise((resolve,reject)=>{
        const stop=()=>reject(Error('Closed'));
        res.once('close',stop);
        res.write(block,e=>{res.off('close',stop);e?reject(e):resolve();});
      });
      pos=next;
    }
    res.end();
  }
  const server=http.createServer((req,res)=>{
    serve(req,res).catch(()=>{
      if(res.destroyed) return;
      if(!res.headersSent) res.writeHead(503).end();
      else res.destroy();
    });
  });
  server.maxConnections=8;
  server.listen(0,'127.0.0.1');
  await once(server,'listening');
  host='127.0.0.1:'+server.address().port;
  url='http://'+host+path;
  return {
    attach(s){store=s;refresh();},refresh,priority,
    seek(fraction){
      const index=Math.max(0,Math.min(last,Math.floor(fraction*size/CHUNK)));
      hint=store.has(0,index)?-1:index;
    },
    close(){closed=true; for(const wake of pending.keys()) wake();server.close();server.closeAllConnections();}
  };
}
module.exports={createPreview};
