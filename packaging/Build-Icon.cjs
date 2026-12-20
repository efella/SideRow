// Render the two filled polygons and rounded tile from app-icon.svg with Node 24.
const fs=require('node:fs'),path=require('node:path'),z=require('node:zlib');
const dir=path.join(__dirname,'../src/WatchTogether.Desktop/Assets');
const svg=fs.readFileSync(path.join(dir,'app-icon.svg'),'utf8');
const colors=[...svg.matchAll(/fill="#(\w{6})"/g)].map(m=>Buffer.from(m[1],'hex'));
const [rim,base,amber]=colors;
const echo=base.map((v,i)=>Math.round(v+.66*(amber[i]-v)));
const shapes=[...svg.matchAll(/d="M([\d ]+)Z"/g)].map(m=>m[1].split(' ').map(Number));
function inside(p,x,y){
  let on=false;
  for(let i=0,j=p.length-2;i<p.length;j=i,i+=2)
    if((p[i+1]>y)!==(p[j+1]>y) && x<(p[j]-p[i])*(y-p[i+1])/(p[j+1]-p[i+1])+p[i]) on=!on;
  return on;
}
function u32(n){const b=Buffer.alloc(4);b.writeUInt32BE(n);return b;}
function chunk(type,data){
  const payload=Buffer.concat([Buffer.from(type),data]);
  return Buffer.concat([u32(data.length),payload,u32(z.crc32(payload))]);
}
function png(size,square=false){
  const stride=1+size*4, buf=Buffer.alloc(size*stride), samples=size>256?4:12;
  for(let y=0;y<size;y++) for(let x=0;x<size;x++){
    let count=0,r=0,g=0,b=0;
    for(let i=0;i<samples;i++) for(let j=0;j<samples;j++){
      const X=64*(x+(i+.5)/samples)/size,Y=64*(y+(j+.5)/samples)/size;
      const d=Math.max(0,Math.abs(X-32)-18)**2+Math.max(0,Math.abs(Y-32)-18)**2;
      if(!square && d>196) continue;
      const c=!square && d>169?rim:inside(shapes[1],X,Y)?amber:inside(shapes[0],X,Y)?echo:base;
      count++;r+=c[0];g+=c[1];b+=c[2];
    }
    const p=y*stride+1+4*x;
    if(count) buf.set([Math.round(r/count),Math.round(g/count),Math.round(b/count),Math.round(255*count/samples**2)],p);
  }
  return Buffer.concat([Buffer.from('89504e470d0a1a0a','hex'),
    chunk('IHDR',Buffer.concat([u32(size),u32(size),Buffer.from([8,6,0,0,0])])),
    chunk('IDAT',z.deflateSync(buf)),chunk('IEND',Buffer.alloc(0))]);
}
const sizes=[16,24,32,48,64,128,256],header=Buffer.alloc(6+16*sizes.length);
header[2]=1;header[4]=sizes.length;
let offset=header.length;
const frames=sizes.map((size,i)=>{
  const data=png(size),p=6+16*i;
  header[p]=header[p+1]=size%256;header[p+4]=1;header[p+6]=32;
  header.writeUInt32LE(data.length,p+8);header.writeUInt32LE(offset,p+12);
  offset+=data.length;return data;
});
fs.writeFileSync(path.join(dir,'WatchTogether.ico'),Buffer.concat([header,...frames]));
fs.writeFileSync(path.join(dir,'app-icon-1024.png'),png(1024,true));
