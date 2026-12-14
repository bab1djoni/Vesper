// Emulator test only. Run with a temporary cert/key for 127.0.0.1 and adb reverse tcp:18443.
import {readFileSync} from 'node:fs';
import {createServer as http} from 'node:http';
import {createServer as https} from 'node:https';
import {once} from 'node:events';
import {createGateway} from '../../../../gateway/gateway.mjs';

const length=20*1024**3, host='127.0.0.1', hash='a'.repeat(40);
let prefix,moov,settings={CacheSize:0},streams=0,drops=0,bytes=0,interrupt=false;
const pad=Buffer.alloc(64*1024);
// The muxer puts moov after mdat. Insert an extended-size free atom before
// the sample table. Media3 must seek beyond 32 bits to find it and back to play.
function languages(second){
  const codes=['eng',second];
  let at=0;
  while((at=moov.indexOf('mdhd',at))!==-1){
    const handler=moov.indexOf('hdlr',at);
    if(moov.toString('ascii',handler+12,handler+16)==='soun'){
      const [a,b,c]=[...codes.shift()].map(ch=>ch.charCodeAt(0)-96);
      moov.writeUInt16BE(a*1024+b*32+c,at+(moov[at+4]===1?36:24));
    }
    at+=4;
  }
  if(codes.length)throw Error('Two audio tracks required');
}
function sparse(mp4){
  const index=mp4.lastIndexOf('moov')-4;
  if(index<0||index+mp4.readUInt32BE(index)!==mp4.length)throw Error('Missing final moov');
  moov=mp4.subarray(index);
  languages("rus");
  const header=Buffer.alloc(16);
  header.writeUInt32BE(1);header.write('free',4);
  header.writeBigUInt64BE(BigInt(length-mp4.length),8);
  prefix=Buffer.concat([mp4.subarray(0,index),header]);
}
async function media(req,res){
  const [,start,last]=req.headers.range.match(/^bytes=(\d+)-(\d+)$/).map(Number);
  console.log('Range',start,last);
  res.writeHead(206,{'Content-Length':last-start+1,'Content-Range':'bytes '+start+'-'+last+'/'+length});
  const tail=length-moov.length;
  let at=start;
  while(!res.destroyed&&at<=last){
    const data=at<prefix.length?prefix.subarray(at,at+65536):at<tail?pad.subarray(0,tail-at):moov.subarray(at-tail);
    const block=data.subarray(0,last-at+1);
    at+=block.length;bytes+=block.length;
    if(!res.write(block))await once(res,'drain',{signal:AbortSignal.timeout(2000)});
  }
  res.end();
}
const backend=http(async(req,res)=>{
  try{
    const url=new URL(req.url,'http://localhost');
    if(url.pathname==='/stream/video')return await media(req,res);
    const json=data=>res.end(JSON.stringify(data));
    if(url.pathname.startsWith('/api/'))return json({Results:[{
      InfoHash:hash,Title:'Река (2024) 1080p H.264 | Русский дубляж',Size:length,Seeders:64
    }]});
    const chunks=[];
    for await(const chunk of req)chunks.push(chunk);
    const cmd=JSON.parse(Buffer.concat(chunks));
    if(url.pathname==='/settings')return json(settings=cmd.sets||settings);
    if(cmd.action==='rem'){
      console.log('Released',++drops,'of',streams,'bytes sent',bytes);
      return json({});
    }
    if(cmd.action==='add')streams++;
    return json({hash,file_stats:[{id:1,length,path:'movie.mp4'}]});
  }catch{res.destroy();}
});
backend.listen(0,host);
await once(backend,'listening');
const origin='http://'+host+':'+backend.address().port;
const gateway=createGateway({jackettURL:origin,torrURL:origin,jackettKey:'fixture',token:'fixture_only_for_local_emulator_0123456789'});
const listener=https({cert:readFileSync(process.argv[2]),key:readFileSync(process.argv[3])},async(req,res)=>{
  if(req.url==='/fixture/foreign'){
    languages('ukr');res.writeHead(204);return res.end();
  }
  if(req.url==='/fixture/drop'){
    interrupt=true;res.writeHead(204);return res.end();
  }
  if(interrupt&&req.method==='GET'&&req.url.startsWith('/v1/stream/')){
    console.log('Interrupted HTTPS read');
    res.writeHead(206,{'Content-Range':'bytes 0-'+(length-1)+'/'+length,'Content-Length':length});
    res.write(prefix.subarray(0,512));
    return setTimeout(()=>res.destroy(),40);
  }
  if(req.url!=='/fixture')return gateway.handle(req,res);
  interrupt=false;
  try{
    if(!(Number(req.headers['content-length'])<=64*1024*1024))return res.destroy();
    const chunks=[];
    for await(const chunk of req)chunks.push(chunk);
    sparse(Buffer.concat(chunks));
    res.writeHead(204);res.end();
  }catch{res.writeHead(400);res.end();}
});
listener.listen(18443,host,()=>console.log('Ready'));
setTimeout(async()=>{
  listener.close();listener.closeAllConnections();
  await gateway.close();
  backend.close();backend.closeAllConnections();
},300000).unref();
