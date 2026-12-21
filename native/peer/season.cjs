'use strict';
const fs=require('node:fs/promises');
const path=require('node:path');
const {createHash}=require('node:crypto');
const {videoType,isSubtitle,isAudio,prepare,validate,openStore,order,CHUNK,readAt,sha,requireOk:check,parseVideoMeta,resolveManagedRoot}=require('./storage.cjs');

const LIMIT=128;
function summary(manifest) {
  const {season,start}=manifest;
  check(Array.isArray(season) && season.length>0 && season.length<=LIMIT &&
    Number.isInteger(start) && start>=0 && start<season.length);
  const files=[],episodes=[];
  let size=0,videoSize=0;
  for(const [index,entry] of season.entries()) {
    validate(entry,index!==start);
    if(index!==start) check(entry.files[0].hash===undefined && entry.files[0].chunks===undefined);
    const [video]=entry.files;
    episodes.push({name:video.name,hash:video.hash?.toUpperCase()??"",offset:files.length});
    videoSize+=video.size;
    for(const f of entry.files) {size+=f.size; files.push(f);}
  }
  check(files.length<=1024 && size<=512*1024**3);
  return {files,episodes,size,videoSize,subs:files.length-season.length,name:episodes[start].name};
}

async function prepareSeason(cmd,progress) {
  check(Array.isArray(cmd.season) && cmd.season.length>0 && cmd.season.length<=LIMIT);
  const season=[], paths=[];
  for(const item of cmd.season) {
    check(Array.isArray(item.paths) && item.paths.length>0);
    season.push(await prepare(item.paths,progress,item.names,season.length!==cmd.start));
    paths.push(...item.paths);
  }
  const manifest={season,start:cmd.start,incremental:1};
  // A one-episode addition uses normal season chunks and verification. Bind
  // the shared queue key to the manifest so a resume keeps its original scope.
  if(cmd.upNext) {
    check(season.length===1 && /^[A-F0-9]{64}$/.test(cmd.upNext));
    manifest.upNext=cmd.upNext;
  }
  const info=summary(manifest);
  const raw=Buffer.from(JSON.stringify(manifest));
  check(raw.length<=12*1024**2,'Invalid transfer manifest size');
  return {...info,manifest,paths,total:info.size,id:sha(raw),start:cmd.start};
}

// Only consider regular media below the directory the receiver selected.
// Never create, overwrite or own a file found by this scan.
async function indexLocal(directory,files,alive) {
  const bySize=new Map(),found=new Map();
  if(!files.length) return found;
  for(const file of files) {
    if(!bySize.has(file.size)) bySize.set(file.size,new Set());
    bySize.get(file.size).add(file.hash);
  }
  const stack=[await fs.realpath(directory)];
  while(stack.length) {
    const dir=stack.pop();
    let children;
    try {children=await fs.readdir(dir,{withFileTypes:true});} catch {continue;}
    for(const child of children) {
      alive();
      if(/\.subbs_(tmp\.|bak$)|^_original_subs$/i.test(child.name) || child.isSymbolicLink() || child.name.startsWith('.')) continue;
      const file=path.join(dir,child.name);
      if(child.isDirectory()) {stack.push(file);continue;}
      if(!child.isFile() || (!videoType(file) && !isSubtitle(file) && !isAudio(file))) continue;
      let h;
      try {
        const stat=await fs.lstat(file);
        const hashes=bySize.get(stat.size);
        if(!hashes?.size || stat.nlink!==1 || !stat.isFile() || await fs.realpath(file)!==file) continue;
        h=await fs.open(file,'r');
        const hash=createHash('sha256');
        for(let pos=0;pos<stat.size;pos+=CHUNK) {
          alive();
          hash.update(await readAt(h,pos,Math.min(CHUNK,stat.size-pos)));
        }
        const key=hash.digest('hex');
        const kindOf=name=>videoType(name)?'video':isAudio(name)?'audio':'sub';
        const kind=kindOf(file);
        if(hashes.has(key) && files.some(f=>f.hash===key && kindOf(f.name)===kind)) {
          found.set(kind+':'+key,file); hashes.delete(key);
        }
      } catch(e) {if(!e.code) throw e;}
      finally {await h?.close();}
    }
  }
  return found;
}

async function receiveSeason(j,m,io) {
  check(m.incremental===1);
  const info=summary(m);
  check(info.name===j.name && info.size===j.offerSize && info.subs===j.subs &&
    info.episodes.length===j.count && m.start===j.start);
  j.total=j.include?info.size:info.videoSize;
  io.announce(info.episodes);
  const indexes=m.season.map((_,i)=>i);
  const sequence=indexes.slice(j.start).concat(indexes.slice(0,j.start));
  const groups=m.season.map(entry=>({files:j.include?entry.files:entry.files.slice(0,1)}));
  const reuse=await indexLocal(j.directory,groups.flatMap(g=>g.files.slice(1)),io.alive);
  const managedRoot=await resolveManagedRoot(j.directory,{create:true});
  const metas=m.season.map(entry=>parseVideoMeta(entry.files[0].name));
  const seriesHint=metas.find(x=>x.series)?.series??metas.find(x=>x.cleanTitle)?.cleanTitle??'Series';
  const seasonHint=metas.find(x=>x.season!=null)?.season??1;
  const completed=j.completed??=new Map();
  const subs=[],created=[];
  const folderKey=n=>({listing:m.season[n],index:n});
  const storeOpts=n=>({managedRoot,isSeason:true,seriesHint,seasonHint,videoName:groups[n].files[0].name,episodeIndex:n});
  j.done=0;
  // Small sidecars keep their priority. The listing never authorizes video writes.
  for(const n of sequence) {
    const group=groups[n];
    subs[n]=[]; created[n]=[];
    if(group.files.length===1) continue;
    const store=await openStore(managedRoot,group,io.alive,reuse,true,folderKey(n),storeOpts(n));
    try {
      for(let f=1;f<group.files.length;f++) {
        const file=group.files[f];
        for(let i=0;i<file.chunks.length;i++) {
          await io.wait();
          if(!store.has(f,i)) await store.put(f,i,await io.fetch(info.episodes[n].offset+f,i,file));
          j.done+=Math.min(CHUNK,file.size-i*CHUNK);
        }
      }
      subs[n]=await store.finish(true);
      created[n]=store.created();
    } finally {await store.close();}
  }
  for(const n of sequence) {
    await io.wait();
    j.current=n;
    const estimate=groups[n].files[0];
    const file=completed.get(n)?.file??(n===m.start?estimate:await io.next(n));
    validate({files:[file]});
    check(file.name===estimate.name);
    j.total+=file.size-estimate.size;
    check(j.total<=512*1024**3);
    if(completed.has(n)) {j.done+=file.size;continue;}
    io.manifest(n,file.hash.toUpperCase());
    const local=await indexLocal(j.directory,[file],io.alive);
    const store=await openStore(managedRoot,{files:[file]},io.alive,local,false,folderKey(n),storeOpts(n));
    try {
      const todo=order({files:[file]}).map(([,i])=>i).filter(i=>!store.has(0,i));
      j.videoDone=file.size-todo.reduce((sum,i)=>sum+Math.min(CHUNK,file.size-i*CHUNK),0);
      j.done+=j.videoDone;
      let reader;
      while(todo.length) {
        await io.wait();
        if(j.threshold && !reader) reader=await io.reader(n,store,file,subs[n]);
        const preferred=reader?.priority()??-1;
        const [i]=todo.splice(Math.max(0,todo.indexOf(preferred)),1);
        const data=await io.fetch(info.episodes[n].offset,i,file);
        io.alive();
        await store.put(0,i,data);
        j.done+=data.length;
        j.videoDone+=data.length;
        j.episodePercent=Math.floor(100*j.videoDone/file.size);
        io.progress(n);
        reader?.refresh();
      }
      const paths=[...await store.finish(),...subs[n]];
      io.alive();
      completed.set(n,{file,paths});
      io.ready(n,paths,[...store.created(),...created[n]]);
    } finally {await store.close();}
  }
  return completed.get(m.start).paths;
}

// The receiver requests the next manifest only after publishing the previous
// episode. Retain the current promise across reconnects, never re-run a swap.
async function advance(j,n,resolve,progress,peerId) {
  check(Number.isInteger(n) && n>=0 && n<j.count);
  if(j.cursor===n) {check(j.prepared);return j.prepared;}
  check(n===(j.cursor+1)%j.count && n!==j.start);
  j.cursor=n;
  j.prepared=(async()=>{
    const item=j.items[n],offset=j.episodes[n].offset;
    const preview=j.files[offset];
    const prepareNext=async()=>{
      const source=item.lazy?await resolve(n):item.paths[0];
      const {files:[file]}=await prepare([source],progress,[preview.name]);
      return {source,file};
    };
    const {source,file}=await (j.shared?j.shared.next(peerId,n,prepareNext):prepareNext());
    j.total+=file.size-preview.size;
    j.adjustment=(j.adjustment??0)+file.size-preview.size;
    check(j.total<=512*1024**3);
    j.paths[offset]=source;
    j.files[offset]=file;
    j.episodes[n].hash=file.hash.toUpperCase();
    return file;
  })();
  return j.prepared;
}
module.exports={advance,prepareSeason,receiveSeason,summary,LIMIT};
