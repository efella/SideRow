'use strict';
const fs = require('node:fs/promises');
const {constants:C} = require('node:fs');
const path = require('node:path');
const {createHash} = require('node:crypto');
const CHUNK = 4*1024*1024;
const sha = bytes => createHash('sha256').update(bytes).digest('hex');
const digest = s => typeof s === 'string' && /^[a-f0-9]{64}$/.test(s);
const sizeOf = (file,i) => Math.min(CHUNK,file.size-i*CHUNK);
function requireOk(ok, reason='Invalid transfer metadata') { if (!ok) throw Error(reason); }
const MARKER_FILE='.watchtogether-library.json';
const MARKER_CONTENT=JSON.stringify({app:'WatchTogether',version:1})+'\n';
const videoTypes=new Map([
  ['.mp4','video/mp4'],['.mkv','video/x-matroska'],['.mov','video/quicktime'],
  ['.m4v','video/mp4'],['.webm','video/webm'],['.avi','video/x-msvideo'],['.ts','video/mp2t']
]);
const videoType=name=>videoTypes.get(path.extname(name).toLowerCase());
const isSubtitle=name=>/\.(srt|ass|ssa|vtt)$/i.test(name);
const MAX_SUBTITLE_SHARE_SIZE = 25 * 1024 * 1024;
const isAudio=name=>/\.(aac|ac3|eac3|dts|flac|m4a|mka|mp3|ogg|opus|wav|wma|aiff|aif|alac)$/i.test(name);
const EPISODE_RE=/(?<![\p{L}\p{N}])(?:(?:s(?<season>[0-9]{1,3})[ ._-]*e|(?<season>[0-9]{1,3})x|e(?:p(?:isode)?[ ._-]*)?)(?<number>[0-9]{1,4}))(?:(?:[ ._]*e|[ ._]*-[ ._]*e?)(?<last>[0-9]{1,4}))?(?![\p{L}\p{N}])/iu;
const RELEASE_TAG_RE=/(?<![\p{L}\p{N}])(?:[0-9]{3,4}[pi]|4k|uhd|hdr10\+?|hdr|dolby[ ._-]?vision|dv|web[ ._-]?(?:dl|rip)|blu[ ._-]?ray|bdrip|brrip|hdtv|dvd(?:rip)?|remux|(?:[xh][ ._-]?)26[45]|hevc|avc|av1|aac|dts(?:[ ._-]?hd)?|truehd|(?:e?ac3|ddp?|atmos)|10[ ._-]?bit|proper|repack|multi|dual[ ._-]?audio)(?![\p{L}\p{N}])/iu;
const RESERVED_RE=/^(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³]|conin\$|conout\$)$/i;
function safeName(name, i) {
  requireOk(typeof name==='string' && Buffer.byteLength(name)<=180 && name===name.normalize('NFC') &&
    !/[<>:"/\\|?*\x00-\x1f\x7f-\x9f\u202a-\u202e\u2066-\u2069]/u.test(name) &&
    !/^[. ]|[. ]$|^(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³]|conin\$|conout\$) *\./i.test(name) &&
    (i ? (isSubtitle(name) || isAudio(name)) : videoType(name)),'Unsafe or unsupported filename');
}
function safeSubtitleName(name) {
  requireOk(typeof name==='string' && Buffer.byteLength(name)<=180 && name===name.normalize('NFC') &&
    !name.includes('..') &&
    !/[<>:"/\\|?*\x00-\x1f\x7f-\x9f\u202a-\u202e\u2066-\u2069]/u.test(name) &&
    !/^[. ]|[. ]$|^(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³]|conin\$|conout\$)(?: *\..*)?$/i.test(name) &&
    isSubtitle(name) && path.basename(name, path.extname(name)).trim().length > 0,
    'Unsafe or unsupported subtitle filename');
}
function sanitizeSegment(text,fallback='Media') {
  if(typeof text!=='string') return fallback;
  let clean=text.normalize('NFC')
    .replace(/^(?:\[[^\]]+\][ ._-]*)+/,'');
  const tag=clean.match(RELEASE_TAG_RE);
  if(tag && tag.index>0) clean=clean.slice(0,tag.index);
  clean=clean.replace(/(?:[ ._-]*\[[^\]]+\])+$/,'')
    .replace(/[<>:"/\\|?*\x00-\x1f\x7f-\x9f\u202a-\u202e\u2066-\u2069]/gu,' ')
    .replace(/[\s._-]+/g,'_')
    .replace(/^[._-]+|[._-]+$/g,'');
  while(Buffer.byteLength(clean)>80) {
    const chars=Array.from(clean);
    chars.pop();
    clean=chars.join('').replace(/[._-]+$/g,'');
  }
  if(!clean || clean==='.' || clean==='..' || RESERVED_RE.test(clean)) return fallback;
  return clean;
}
function cleanText(text) {
  let clean=String(text||'').trim().replace(/^(?:\[[^\]]+\][ ._-]*)+/,'');
  const tag=clean.match(RELEASE_TAG_RE);
  if(tag) clean=clean.slice(0,tag.index);
  return clean.replace(/(?:[ ._-]*\[[^\]]+\])+$/,'')
    .replace(/[._\s]+/g,' ').replace(/^[ \-[({]+|[ \-[({]+$/g,'');
}
function parseVideoMeta(filename) {
  const ext=path.extname(filename).toLowerCase();
  const stem=path.basename(filename,path.extname(filename));
  const match=stem.match(EPISODE_RE);
  if(!match) {
    const title=cleanText(stem);
    return {isEpisode:false,series:'',season:null,number:null,last:null,token:'',cleanTitle:title||stem,ext};
  }
  const g=match.groups||{};
  const season=g.season?Number.parseInt(g.season,10):null;
  const number=Number.parseInt(g.number,10);
  const last=g.last?Number.parseInt(g.last,10):null;
  const series=cleanText(stem.slice(0,match.index));
  const token=(season!=null?`S${String(season).padStart(2,'0')}`:'')+`E${String(number).padStart(2,'0')}`+(last!=null?`E${String(last).padStart(2,'0')}`:'');
  const title=cleanText(stem.slice(match.index+match[0].length));
  return {isEpisode:true,series,season,number,last,token,cleanTitle:title||series||token,ext};
}
function companionSuffix(name,videoStem) {
  const ext=path.extname(name).toLowerCase();
  const stem=path.basename(name,path.extname(name));
  let tail=stem;
  if(stem.toLowerCase().startsWith(videoStem.toLowerCase()+'.')) tail=stem.slice(videoStem.length+1);
  else {
    const parts=stem.split('.');
    if(parts.length>=2 && /^[0-9]+$/.test(parts[parts.length-2])) tail=parts.slice(-1)[0];
    else if(parts.length>=3 && /^(forced|sdh|cc)$/i.test(parts[parts.length-1])) tail=parts.slice(-3).join('.');
    else if(parts.length>=2) tail=parts.slice(-2).join('.');
  }
  tail=tail.replace(/^\d+[ ._-]+/,'');
  const tokens=tail.split(/[._\s\[\]()]+/).filter(Boolean);
  let lang='',forced=false,sdh=false;
  for(let i=tokens.length-1;i>=0;i--) {
    const t=tokens[i].toLowerCase();
    if(t==='forced') forced=true;
    else if(t==='sdh' || t==='cc') sdh=true;
    else if(/^[a-z]{2,3}$/.test(t) && !lang) { lang=t; }
    else if(lang) break;
  }
  const bits=[];
  if(lang) bits.push(lang);
  if(forced) bits.push('forced');
  if(sdh) bits.push('sdh');
  return {suffix:bits.length?'.'+bits.join('.'):'',ext};
}
function planTargetPaths(managedRoot,videoName,companionNames=[],options={}) {
  const meta=parseVideoMeta(videoName);
  const rawVideoStem=path.basename(videoName,path.extname(videoName));
  const isSeries=meta.isEpisode || options.isSeason===true;
  let folder,videoStem,segments;
  if(isSeries) {
    const cleanSeries=sanitizeSegment(meta.series || options.seriesHint || meta.cleanTitle,'Series');
    const seasonNum=meta.season ?? options.seasonHint ?? 1;
    const seasonFolder=`${cleanSeries}_Season_${seasonNum}`;
    segments=['Series',cleanSeries,seasonFolder];
    folder=path.join(managedRoot,...segments);
    videoStem=meta.token
      ? `${cleanSeries}_${meta.token}`
      : Number.isInteger(options.episodeIndex)
        ? `${sanitizeSegment(meta.cleanTitle,'Episode')}_E${String(options.episodeIndex+1).padStart(2,'0')}`
        : sanitizeSegment(meta.cleanTitle,'Episode');
  } else {
    const cleanMovie=sanitizeSegment(meta.cleanTitle,'Movie');
    segments=['Movies',cleanMovie];
    folder=path.join(managedRoot,...segments);
    videoStem=cleanMovie;
  }
  const suffixTag=options.suffix?`_${options.suffix}`:'';
  const finalStem=videoStem+suffixTag;
  const videoDest=path.join(folder,finalStem+meta.ext);
  const used=new Set([videoDest.toUpperCase()]);
  const companions=companionNames.map(name=>{
    const audio=isAudio(name);
    const {suffix,ext}=companionSuffix(name,rawVideoStem);
    const targetDir=audio?path.join(folder,'Audio'):folder;
    let candidate=path.join(targetDir,`${finalStem}${suffix}${ext}`);
    let dup=2;
    while(used.has(candidate.toUpperCase())) {
      candidate=path.join(targetDir,`${finalStem}${suffix}.${dup}${ext}`);
      dup++;
    }
    used.add(candidate.toUpperCase());
    return {dest:candidate,dir:targetDir,audio};
  });
  return {isSeries,segments,folder,videoStem:finalStem,videoDest,companions};
}
const maxFileSize=(name,i)=>!i?64*1024**3:isAudio(name)?2*1024**3:16*1024**2;
function validate(m,listing=false) {
  if(m?.subOnly===true) {
    requireOk(Array.isArray(m.files) && m.files.length===1,'Invalid transfer metadata');
    const f=m.files[0];
    safeSubtitleName(f.name);
    requireOk(Number.isSafeInteger(f.size) && f.size>0 && f.size<=MAX_SUBTITLE_SHARE_SIZE &&
      digest(f.hash) && Array.isArray(f.chunks) && f.chunks.length===Math.ceil(f.size/CHUNK) && f.chunks.every(digest));
    return;
  }
  requireOk(Array.isArray(m?.files) && m.files.length>=1 && m.files.length<=33);
  const names = new Set();
  for(const [i,f] of m.files.entries()) {
    safeName(f.name,i);
    const key = f.name.toUpperCase();
    requireOk(!names.has(key),'Duplicate filenames');
    names.add(key);
    if(listing && !i) {
      requireOk(Number.isSafeInteger(f.size) && f.size>0 && f.size<=64*1024**3);
      continue;
    }
    requireOk(Number.isSafeInteger(f.size) && f.size>0 && f.size <= maxFileSize(f.name,i) &&
      digest(f.hash) && Array.isArray(f.chunks) && f.chunks.length===Math.ceil(f.size/CHUNK) && f.chunks.every(digest));
  }
}
function order(m) {
  const result=[];
  for(let f=1;f<m.files.length;f++) m.files[f].chunks.forEach((_,i)=>result.push([f,i]));
  const last = m.files[0].chunks.length-1;
  result.push([0,0]);
  if(last>0) result.push([0,last]);
  for(let i=1;i<last;i++) result.push([0,i]);
  return result;
}
async function readAt(handle,position,size) {
  const buf=Buffer.allocUnsafe(size);
  for(let n=0;n<size;) {
    const {bytesRead}=await handle.read(buf,n,size-n,position+n);
    requireOk(bytesRead>0,'File changed or truncated');
    n+=bytesRead;
  }
  return buf;
}
async function prepare(paths,progress=()=>{},names=[],listing=false,options={}) {
  if(options?.subOnly===true) {
    requireOk(Array.isArray(paths) && paths.length===1,'Invalid transfer metadata');
    const p=paths[0];
    const name=(names[0]??path.basename(p)).normalize('NFC');
    safeSubtitleName(name);
    requireOk(path.extname(p).toLowerCase()===path.extname(name).toLowerCase(),'Unsupported file extension');
    const handle=await fs.open(p,'r');
    try {
      const {size,mtimeMs}=await handle.stat();
      requireOk(size>0 && size<=MAX_SUBTITLE_SHARE_SIZE,'Unsupported file size');
      const hash=createHash('sha256'), chunks=[];
      for(let pos=0;pos<size;pos+=CHUNK) {
        progress(pos,size);
        const data=await readAt(handle,pos,Math.min(CHUNK,size-pos));
        hash.update(data);
        chunks.push(sha(data));
      }
      const after=await handle.stat();
      requireOk(size===after.size && mtimeMs===after.mtimeMs,'Source changed');
      const manifest={subOnly:true,files:[{name,size,hash:hash.digest('hex'),chunks}]};
      validate(manifest);
      return manifest;
    } finally { await handle.close(); }
  }
  requireOk(paths.length>=1 && paths.length<=33);
  const files=[];
  for(const [i,p] of paths.entries()) {
    const name=(names[i]??path.basename(p)).normalize('NFC');
    safeName(name,i);
    if(listing && !i) {
      const stat=await fs.stat(p);
      requireOk(stat.isFile() && videoType(p));
      files.push({name,size:stat.size,modified:stat.mtimeMs});
      continue;
    }
    requireOk(path.extname(p).toLowerCase()===path.extname(name).toLowerCase(),'Unsupported file extension');
    const handle=await fs.open(p,'r');
    try {
      const {size,mtimeMs}=await handle.stat();
      requireOk(size>0 && size<=maxFileSize(name,i),'Unsupported file size');
      const hash=createHash('sha256'), chunks=[];
      for(let pos=0;pos<size;pos+=CHUNK) {
        progress(pos,size);
        const data=await readAt(handle,pos,Math.min(CHUNK,size-pos));
        hash.update(data);
        chunks.push(sha(data));
      }
      const after=await handle.stat();
      requireOk(size===after.size && mtimeMs===after.mtimeMs,'Source changed');
      files.push({name,size,hash:hash.digest('hex'),chunks});
    } finally { await handle.close(); }
  }
  validate({files},listing);
  return {files};
}
async function metadata(p) {
  try {
    const s=await fs.lstat(p);
    requireOk(!s.isSymbolicLink(),'Unsafe link in destination');
    return s;
  } catch(e) { if(e.code==='ENOENT') return null; throw e; }
}
async function privateFile(p) {
  const prev=await metadata(p);
  requireOk(!prev || (prev.isFile() && prev.nlink===1),'Unsafe destination file');
  const h=await fs.open(p,C.O_RDWR | (C.O_NOFOLLOW||0) | (prev?0:C.O_CREAT|C.O_EXCL),0o600);
  const actual=await h.stat();
  if(actual.nlink!==1 || (prev && (prev.dev!==actual.dev || prev.ino!==actual.ino))) {
    await h.close(); throw Error('Destination changed');
  }
  return h;
}
async function isValidMarker(dir) {
  const markerPath=path.join(dir,MARKER_FILE);
  try {
    const stat=await metadata(markerPath);
    if(!stat || !stat.isFile() || stat.size>4096) return false;
    const raw=JSON.parse(await fs.readFile(markerPath,'utf8'));
    return raw?.app==='WatchTogether';
  } catch { return false; }
}
async function writeMarker(dir) {
  const markerPath=path.join(dir,MARKER_FILE);
  try {
    await fs.writeFile(markerPath,MARKER_CONTENT,{flag:'wx',mode:0o600});
  } catch(e) {
    if(e.code!=='EEXIST') throw e;
    requireOk(await isValidMarker(dir),'Destination folder already exists');
  }
}
async function ensureSafeDir(base,segments) {
  let current=base;
  for(const seg of segments) {
    current=path.join(current,seg);
    try { await fs.mkdir(current,{mode:0o700}); } catch(e) { if(e.code!=='EEXIST') throw e; }
    const stat=await metadata(current);
    requireOk(stat?.isDirectory() && await fs.realpath(current)===current,'Unsafe destination folder');
  }
  return current;
}
async function resolveManagedRoot(chosenDir,{create=false}={}) {
  const base=await fs.realpath(chosenDir);
  if(await isValidMarker(base)) return base;
  const candidates=['WatchTogether','WatchTogether-Downloads'];
  for(let n=2;n<=99;n++) candidates.push(`WatchTogether-${n}`);
  for(const name of candidates) {
    const candidate=path.join(base,name);
    const stat=await metadata(candidate);
    if(!stat) {
      if(!create) return candidate;
      try { await fs.mkdir(candidate,{mode:0o700}); }
      catch(e) {
        if(e.code!=='EEXIST') throw e;
        const after=await metadata(candidate);
        if(after?.isDirectory() && await isValidMarker(candidate)) return candidate;
        continue;
      }
      requireOk(await fs.realpath(candidate)===candidate,'Unsafe destination folder');
      await writeMarker(candidate);
      return candidate;
    }
    if(stat.isDirectory() && await isValidMarker(candidate)) {
      requireOk(await fs.realpath(candidate)===candidate,'Unsafe destination folder');
      return candidate;
    }
  }
  throw Error('Could not create a non-colliding WatchTogether download folder');
}
async function fileMatchesHash(filePath,expectedSize,expectedHash) {
  const stat=await metadata(filePath);
  if(!stat || !stat.isFile() || stat.size!==expectedSize) return false;
  let handle;
  try {
    handle=await fs.open(filePath,'r');
    const hash=createHash('sha256');
    for(let pos=0;pos<expectedSize;pos+=CHUNK)
      hash.update(await readAt(handle,pos,Math.min(CHUNK,expectedSize-pos)));
    return hash.digest('hex')===expectedHash;
  } catch { return false; }
  finally { await handle?.close(); }
}
async function openStore(directory,m,check=()=>{},reuse=new Map(),listing=false,folderKey=null,options={}) {
  validate(m,listing);
  const managedRoot=options.managedRoot?await fs.realpath(options.managedRoot):await resolveManagedRoot(directory,{create:true});
  const videoName=options.videoName??m.files[0].name;
  const companionNames=m.files.slice(1).map(f=>f.name);
  let plan=planTargetPaths(managedRoot,videoName,companionNames,options);
  if(!listing) {
    const videoFile=m.files[0];
    if(!reuse.has('video:'+videoFile.hash)) {
      for(let attempt=1;attempt<=99;attempt++) {
        const candPlan=attempt===1?plan:planTargetPaths(managedRoot,videoName,companionNames,{...options,suffix:String(attempt)});
        const existing=await metadata(candPlan.videoDest);
        if(!existing) { plan=candPlan; break; }
        if(existing.isFile() && existing.nlink===1 && existing.size===videoFile.size &&
          await fileMatchesHash(candPlan.videoDest,videoFile.size,videoFile.hash)) {
          plan=candPlan; break;
        }
        // Check crash recovery: existing hardlinked .part file matches destination inode.
        if(existing.isFile() && existing.nlink===2) {
          const partProbe=path.join(candPlan.folder,'.'+videoFile.hash.slice(0,12)+'.0.part');
          const pStat=await metadata(partProbe);
          if(pStat?.ino===existing.ino && pStat.dev===existing.dev) { plan=candPlan; break; }
        }
      }
    }
  }
  const folder=await ensureSafeDir(managedRoot,plan.segments);
  const needsAudioDir=plan.companions.some(c=>c.audio);
  if(needsAudioDir) await ensureSafeDir(folder,['Audio']);
  const lock=path.join(folder,'.owner');
  const previous=await metadata(lock);
  if(previous) {
    requireOk(previous.isFile() && previous.size<=12 && previous.nlink===1);
    const pid=Number(await fs.readFile(lock,'utf8'));
    requireOk(Number.isSafeInteger(pid) && pid>0,'Invalid download lock');
    try { process.kill(pid,0); throw Error('Download already open'); }
    catch(e) { if(e.code!=='ESRCH') throw e; }
    await fs.unlink(lock);
  }
  await fs.writeFile(lock,String(process.pid),{flag:'wx',mode:0o600});
  const entries=[];
  let closed=false;
  async function close() {
    if(closed) return;
    closed=true;
    try { await Promise.all(entries.flatMap(e=>[e.handle?.close(),e.map?.close()])); }
    finally { await fs.unlink(lock).catch(()=>{}); }
  }
  try {
    let remaining=0;
    for(const [f,file] of m.files.entries()) {
      if(listing && !f) { entries.push({}); continue; }
      const targetInfo=f===0?{dest:plan.videoDest,dir:folder,audio:false}:plan.companions[f-1];
      let local=targetInfo.dest;
      const targetDir=targetInfo.dir;
      requireOk(path.dirname(local)===targetDir);
      const reuseKey=(f===0?'video:':targetInfo.audio?'audio:':'sub:')+file.hash;
      const reused=reuse.get(reuseKey)??reuse.get((f?'sub:':'video:')+file.hash);
      if(f>0 && !(await metadata(local)) && !reused) {
        // Keep companion path clean; if colliding with different content below, handle cleanly.
      } else if(f>0 && !reused) {
        const existingComp=await metadata(local);
        if(existingComp && (existingComp.size!==file.size || !(await fileMatchesHash(local,file.size,file.hash)))) {
          const compExt=path.extname(local);
          const compStem=local.slice(0,-compExt.length);
          for(let n=2;n<=99;n++) {
            const alt=`${compStem}.${n}${compExt}`;
            const altStat=await metadata(alt);
            if(!altStat || (altStat.size===file.size && await fileMatchesHash(alt,file.size,file.hash))) {
              local=alt; break;
            }
          }
        }
      }
      const dest=(await metadata(local)) ? local : reused??local;
      const hashTag=file.hash.slice(0,12);
      const part=path.join(targetDir,`.${hashTag}.${f}.part`), journal=part+'.map';
      const done=await metadata(dest);
      if(dest!==local) requireOk(done?.isFile() && done.nlink===1 && await fs.realpath(dest)===dest,'Unsafe reused file');
      if(done?.isFile() && done.nlink===2) {
        // Recover a crash between publishing the link and dropping the temporary name.
        const partial=await metadata(part);
        if(partial?.ino===done.ino && partial.dev===done.dev) {
          await fs.unlink(part);
          done.nlink=1;
        }
      }
      requireOk(!done || (done.isFile() && done.size===file.size && done.nlink===1),'Destination already exists');
      const entry={dest,dir:targetDir,part,journal,file,bits:Buffer.alloc(file.chunks.length),done:!!done,owned:false};
      entries.push(entry);
      entry.handle=done ? await fs.open(dest,'r') : await privateFile(part);
      const {size}=await entry.handle.stat();
      requireOk(size<=file.size,'Unexpected partial file size');
      if(!done) {
        entry.map=await privateFile(journal);
        await entry.map.read(entry.bits,0,entry.bits.length,0);
      } else entry.bits.fill(1);
      for(let i=0;i<entry.bits.length;i++) {
        check();
        const length=sizeOf(file,i);
        if(entry.bits[i]!==1 || size<i*CHUNK+length ||
          sha(await readAt(entry.handle,i*CHUNK,length))!==file.chunks[i]) {
          requireOk(!done,'Existing completed file differs');
          entry.bits[i]=0; remaining+=length;
        }
      }
    }
    const space=await fs.statfs(folder);
    requireOk(space.bavail*space.bsize>=remaining+16*1024**2,'Insufficient disk space');
    return {
      close, has:(f,i)=>entries[f]?.bits[i]===1,
      folder, managedRoot,
      created:()=>entries.filter(e=>e.owned).map(e=>({path:e.dest,hash:e.file.hash,size:e.file.size})),
      async readMovie(i) {
        const e=entries[0];
        requireOk(e.bits[i]===1,'Missing movie data');
        // Independent, short-lived reader survives writer reconnects and final publication.
        let reader;
        try { reader=await fs.open(e.done?e.dest:e.part,'r'); }
        catch(error) {
          if(error.code!=='ENOENT') throw error;
          reader=await fs.open(e.dest,'r');
        }
        try {return await readAt(reader,i*CHUNK,sizeOf(e.file,i));}
        finally {await reader.close();}
      },
      async put(f,i,data) {
        const e=entries[f];
        requireOk(e && !e.done && Number.isInteger(i) && i>=0 && i<e.bits.length &&
          data.length===sizeOf(e.file,i) && sha(data)===e.file.chunks[i],'Chunk verification failed');
        if(e.bits[i]) return;
        for(let n=0;n<data.length;) {
          const {bytesWritten}=await e.handle.write(data,n,data.length-n,i*CHUNK+n);
          requireOk(bytesWritten>0,'Disk write failed');
          n+=bytesWritten;
        }
        await e.handle.datasync();
        await e.map.write(Buffer.from([1]),0,1,i);
        await e.map.datasync();
        e.bits[i]=1;
      },
      async finish(subtitlesOnly=false) {
        const selected=subtitlesOnly?entries.slice(1):entries;
        for(const e of selected) {
          requireOk(e.bits.every(b=>b===1),'Missing chunks');
          if(e.verified) continue;
          const hash=createHash('sha256');
          for(let pos=0;pos<e.file.size;pos+=CHUNK) {
            check();
            hash.update(await readAt(e.handle,pos,Math.min(CHUNK,e.file.size-pos)));
          }
          requireOk(hash.digest('hex')===e.file.hash,'Final file verification failed');
          e.verified=true;
        }
        for(const e of selected) {
          if(e.done) continue;
          await e.handle.close(); await e.map.close();
          check();
          requireOk((await metadata(e.part)).isFile() && await fs.realpath(e.dir)===e.dir);
          // Hard links publish without replacing any pre-existing file.
          try {
            await fs.link(e.part,e.dest);
            await fs.unlink(e.part);
          } catch(error) {
            if(!['ENOTSUP','EOPNOTSUPP','EPERM','ENOSYS'].includes(error.code)) throw error;
            // Filesystems without hard links still get exclusive no-overwrite publication.
            await fs.copyFile(e.part,e.dest,C.COPYFILE_EXCL);
            await fs.unlink(e.part);
          }
          e.done=true;
          e.owned=true;
          await fs.unlink(e.journal);
        }
        return selected.map(e=>e.dest);
      }
    };
  } catch(e) { await close(); throw e; }
}
async function openSubtitleStore(directory,m,check=()=>{}) {
  requireOk(m?.subOnly===true,'Invalid transfer metadata');
  validate(m);
  const file=m.files[0];
  try { await fs.mkdir(directory,{recursive:true,mode:0o700}); } catch(e) { if(e.code!=='EEXIST') throw e; }
  const dirStat=await metadata(directory);
  requireOk(dirStat?.isDirectory(),'Unsafe destination folder');
  const base=await fs.realpath(directory);
  let dest=path.join(base,file.name);
  const ext=path.extname(file.name);
  const stem=file.name.slice(0,-ext.length);
  for(let n=1;n<=99;n++) {
    const candidate=n===1?path.join(base,file.name):path.join(base,`${stem}.${n}${ext}`);
    const existing=await metadata(candidate);
    if(!existing) { dest=candidate; break; }
    if(existing.isFile() && existing.nlink===1 && existing.size===file.size &&
      await fileMatchesHash(candidate,file.size,file.hash)) {
      dest=candidate; break;
    }
    if(n===99) dest=path.join(base,`${stem}.${file.hash.slice(0,8)}${ext}`);
  }
  requireOk(path.dirname(dest)===base,'Unsafe destination folder');
  const hashTag=file.hash.slice(0,12);
  const part=path.join(base,`.${hashTag}.sub.part`), journal=part+'.map';
  const done=await metadata(dest);
  requireOk(!done || (done.isFile() && done.size===file.size && done.nlink===1),'Destination already exists');
  const bits=Buffer.alloc(file.chunks.length);
  let handle=done ? await fs.open(dest,'r') : await privateFile(part);
  let map=null;
  let closed=false;
  let isDone=!!done;
  let owned=false;
  let verified=false;
  async function close() {
    if(closed) return;
    closed=true;
    await Promise.all([handle?.close(),map?.close()]);
  }
  try {
    const {size}=await handle.stat();
    requireOk(size<=file.size,'Unexpected partial file size');
    if(!isDone) {
      map=await privateFile(journal);
      await map.read(bits,0,bits.length,0);
    } else bits.fill(1);
    for(let i=0;i<bits.length;i++) {
      check();
      const length=sizeOf(file,i);
      if(bits[i]!==1 || size<i*CHUNK+length ||
        sha(await readAt(handle,i*CHUNK,length))!==file.chunks[i]) {
        requireOk(!isDone,'Existing completed file differs');
        bits[i]=0;
      }
    }
    const space=await fs.statfs(base);
    requireOk(space.bavail*space.bsize>=file.size+1024**2,'Insufficient disk space');
    return {
      close,
      has:(f,i)=>f===0 && bits[i]===1,
      created:()=>owned?[{path:dest,hash:file.hash,size:file.size}]:[],
      async put(f,i,data) {
        requireOk(f===0 && !isDone && Number.isInteger(i) && i>=0 && i<bits.length &&
          data.length===sizeOf(file,i) && sha(data)===file.chunks[i],'Chunk verification failed');
        if(bits[i]) return;
        for(let n=0;n<data.length;) {
          const {bytesWritten}=await handle.write(data,n,data.length-n,i*CHUNK+n);
          requireOk(bytesWritten>0,'Disk write failed');
          n+=bytesWritten;
        }
        await handle.datasync();
        await map.write(Buffer.from([1]),0,1,i);
        await map.datasync();
        bits[i]=1;
      },
      async finish() {
        requireOk(bits.every(b=>b===1),'Missing chunks');
        if(!verified) {
          const hash=createHash('sha256');
          for(let pos=0;pos<file.size;pos+=CHUNK) {
            check();
            hash.update(await readAt(handle,pos,Math.min(CHUNK,file.size-pos)));
          }
          requireOk(hash.digest('hex')===file.hash,'Final file verification failed');
          verified=true;
        }
        if(!isDone) {
          await handle.close(); await map.close();
          handle=null; map=null;
          check();
          requireOk((await metadata(part)).isFile() && await fs.realpath(base)===base);
          try {
            await fs.link(part,dest);
            await fs.unlink(part);
          } catch(error) {
            if(!['ENOTSUP','EOPNOTSUPP','EPERM','ENOSYS'].includes(error.code)) throw error;
            await fs.copyFile(part,dest,C.COPYFILE_EXCL);
            await fs.unlink(part);
          }
          isDone=true;
          owned=true;
          await fs.unlink(journal).catch(()=>{});
        }
        return [dest];
      }
    };
  } catch(e) { await close(); throw e; }
}
module.exports={videoType,isSubtitle,isAudio,CHUNK,MAX_SUBTITLE_SHARE_SIZE,MARKER_FILE,validate,prepare,openStore,openSubtitleStore,order,sha,readAt,sizeOf,requireOk,safeName,safeSubtitleName,sanitizeSegment,parseVideoMeta,planTargetPaths,resolveManagedRoot,isValidMarker};
