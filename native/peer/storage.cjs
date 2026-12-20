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
const videoTypes=new Map([
  ['.mp4','video/mp4'],['.mkv','video/x-matroska'],['.mov','video/quicktime'],
  ['.m4v','video/mp4'],['.webm','video/webm'],['.avi','video/x-msvideo'],['.ts','video/mp2t']
]);
const videoType=name=>videoTypes.get(path.extname(name).toLowerCase());
const isSubtitle=name=>/\.(srt|ass|ssa|vtt)$/i.test(name);
function safeName(name, i) {
  requireOk(typeof name==='string' && Buffer.byteLength(name)<=180 && name===name.normalize('NFC') &&
    !/[<>:"/\\|?*\x00-\x1f\x7f-\x9f\u202a-\u202e\u2066-\u2069]/u.test(name) &&
    !/^[. ]|[. ]$|^(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³]|conin\$|conout\$) *\./i.test(name) &&
    (i ? isSubtitle(name) : videoType(name)),'Unsafe or unsupported filename');
}
function validate(m,listing=false) {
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
    requireOk(Number.isSafeInteger(f.size) && f.size>0 && f.size <= (i?16*1024**2:64*1024**3) &&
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
async function prepare(paths,progress=()=>{},names=[],listing=false) {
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
      requireOk(size>0 && size<=(i?16*1024**2:64*1024**3),'Unsupported file size');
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
async function openStore(directory,m,check=()=>{},reuse=new Map(),listing=false,folderKey=null) {
  validate(m,listing);
  const base=await fs.realpath(directory);
  const id=sha(JSON.stringify(folderKey??m));
  const folder=path.join(base,'Watch Together '+id.slice(0,20));
  try { await fs.mkdir(folder,{mode:0o700}); } catch(e) { if(e.code!=='EEXIST') throw e; }
  requireOk((await metadata(folder)).isDirectory() && await fs.realpath(folder)===folder,'Unsafe destination folder');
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
    finally { await fs.unlink(lock); }
  }
  try {
    let remaining=0;
    for(const [f,file] of m.files.entries()) {
      if(listing && !f) { entries.push({}); continue; }
      const local=path.join(folder,file.name);
      requireOk(path.dirname(local)===folder);
      const dest=(await metadata(local)) ? local : reuse.get((f?"sub:":"video:")+file.hash)??local;
      const part=path.join(folder,'.'+f+'.part'), journal=part+'.map';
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
      const entry={dest,part,journal,file,bits:Buffer.alloc(file.chunks.length),done:!!done,owned:false};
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
          requireOk((await metadata(e.part)).isFile() && await fs.realpath(folder)===folder);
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
module.exports={videoType,isSubtitle,CHUNK,validate,prepare,openStore,order,sha,readAt,sizeOf,requireOk,safeName};
