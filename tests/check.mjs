// Run with Node 22+ and a published relay DLL. All requests stay on loopback.
import {spawn} from 'node:child_process';
import {createHash} from 'node:crypto';
import {once} from 'node:events';
import {strict as assert} from 'node:assert';
import {setTimeout as delay} from 'node:timers/promises';
const dll=process.argv[2];
if(!dll)throw new Error('Usage: node tests/check.mjs <path to NggRelayWeb.dll>');
const fakeCommit='abcde123'.repeat(5);
const digest=s=>createHash('sha256').update(s).digest('hex').slice(0,32).toUpperCase();
const normalize=s=>digest('NGG room phrase v1\0'+s.trim().replace(/\s+/g,' ').toUpperCase());
const label='Amber Heron', key='ABCD23456789';
const named=(role,room=label,token=key)=>'NGGR4'+role+normalize(room)+digest('NGG relay proof v4\0'+normalize(room.trim()+'#'+token));
const legacy=role=>'NGGR3'+role+normalize(label);
const timeout=(ms,reason)=>new Promise((_,reject)=>setTimeout(()=>reject(Error(reason)),ms).unref());

async function run(overrides,fn){
 const child=spawn(process.env.DOTNET_EXE||'dotnet',[dll],{windowsHide:true,env:{
   ...process.env,NGG_WEB_BIND:'127.0.0.1',NGG_WEB_CERT_FILE:'',PORT:'0',
   NGG_MAX_ROOMS:'2',NGG_MAX_CLIENTS:'32',NGG_PER_IP_CLIENTS:'32',
   NGG_PAIR_TIMEOUT_MS:'2500',NGG_HANDSHAKE_TIMEOUT_MS:'1200',NGG_IDLE_TIMEOUT_MS:'6000',
   NGG_PUBLIC_REPO:'',RENDER_GIT_COMMIT:fakeCommit,...overrides}});
 const exited=once(child,'exit');
 let log='';
 const ready=new Promise((resolve,reject)=>{
   child.once('error',reject);
   child.once('exit',()=>reject(Error('Relay exited before listening')));
   child.stderr.on('data',x=>log+=x);
   child.stdout.on('data',x=>{
     log+=x;
     const port=log.match(/NGG WebSocket relay ready: http:\/\/127\.0\.0\.1:(\d+)\s/);
     if(port)resolve(port[1]);
   });
 });
 const clients=[];
 try{
   const port=await Promise.race([ready,timeout(20000,'Relay startup timeout')]);
   async function open(){
     const ws=new WebSocket('ws://127.0.0.1:'+port+'/relay','ngg-relay-v3');
     clients.push(ws);ws.binaryType='arraybuffer';
     const data=[];let wake;
     ws.onmessage=event=>{data.push(...new Uint8Array(event.data));wake?.()};
     ws.onclose=()=>wake?.();
     await Promise.race([new Promise((resolve,reject)=>{ws.onopen=resolve;ws.onerror=()=>reject(Error('WebSocket rejected'))}),timeout(5000,'No upgrade')]);
     return {
       send:bytes=>ws.send(Buffer.from(bytes)), close:()=>ws.close(),
       async get(count=1){
         let stop;
         while(data.length<count){
           if(ws.readyState===WebSocket.CLOSED)throw Error('Closed too soon');
           stop??=timeout(6000,'Timed out waiting for relay');
           await Promise.race([new Promise(resolve=>wake=resolve),stop]);
         }
         return Buffer.from(data.splice(0,count));
       },
       async ends(){
         if(ws.readyState===WebSocket.CLOSED)return;
         const stop=timeout(6000,'Expected session to end');
         while(ws.readyState!==WebSocket.CLOSED)await Promise.race([new Promise(resolve=>wake=resolve),stop]);
       }
     };
   }
   const admit=async (packet,want)=>{
     const client=await open();
     client.send(packet);assert.equal((await client.get())[0],want);
     return client;
   };
   await fn({open,admit,http:'http://127.0.0.1:'+port,output:()=>log});
 }finally{
   clients.forEach(ws=>ws.close());
   if(child.exitCode===null&&child.pid)child.kill();
   if(child.pid)await exited;
   for(const secret of [key,label,normalize(label),named('H').slice(-32)])assert(!log.includes(secret),'Sensitive log value');
 }
}
await run({},async({http,open,admit,output})=>{
 const health=await (await fetch(http+'/healthz')).json();
 assert.equal(health.protocol,'NGGR4');assert.equal(health.revision,null);
 assert(!(await (await fetch(http)).text()).includes(fakeCommit));
 assert.equal((await fetch(http+'/relay')).status,400);
 await (await admit('NGGR3P'+'0'.repeat(32),3)).ends();
 await (await admit('NGGR4H'+'Z'.repeat(32),9)).ends();
 await (await admit(named('J','Missing Room'),6)).ends();
 assert(!output().includes(' ended'),'Unpaired probes logged as room disconnects');
 const host=await open();
 const header=named('H');
 host.send(header.slice(0,12));host.send(header.slice(12));assert.equal((await host.get())[0],0);
 await admit(named('H','AMBER   heron','ZYXWVUTSRQPN'),4);
 await admit(named('H'),10);
 await admit(named('J',label,'ZYXWVUTSRQPN'),6);
 const second=await admit(legacy('H'),0);
 await admit(named('H','Quiet Kite'),5);
 const join=await admit(named('J',' amber HERON '),1);assert.equal((await host.get())[0],1);
 await admit(named('J'),7);
 const old=await admit(legacy('J'),1);assert.equal((await second.get())[0],1);
 await admit(legacy('J'),2);
 host.send([11,22]);second.send([33,44]);
 assert.deepEqual(await join.get(2),Buffer.from([11,22]));
 assert.deepEqual(await old.get(2),Buffer.from([33,44]));
 join.send([55,66]);assert.deepEqual(await host.get(2),Buffer.from([55,66]));
 host.close();second.close();await Promise.all([join.ends(),old.ends()]);
 assert(output().includes(' ended'),'Missing paired disconnect diagnostics');
 const race=await Promise.all([open(),open()]);
 race.forEach((ws,i)=>ws.send(named('H','Race Room',i?key:'ZYXWVUTSRQPN')));
 const answers=await Promise.all(race.map(async ws=>(await ws.get())[0]));
 assert.deepEqual([...answers].sort(),[0,4]);
 race.forEach(ws=>ws.close());
 await delay(400);
 const again=await admit(named('H'),0);
 assert.equal((await again.get())[0],8);
 await admit(named('J'),6);
});
await run({NGG_PAIR_TIMEOUT_MS:'18000'},async({admit})=>{
 // The first correction is free. Repeated failures for one role/name affect
 // neither unrelated rooms nor existing connections. Early clicks never extend the wait.
 const a=await admit(named('H','QuietPine','P7K'),0);
 await admit(named('J','QuietPine','P7A'),6);
 await admit(named('J','quietpine','P7B'),6);
 await admit(named('J','QuietPine','P7K'),11);
 const b=await admit(named('H','OtherPlace','V3J'),0);
 await admit(named('J','OtherPlace','V3J'),1);assert.equal((await b.get())[0],1);
 await delay(1100);
 await admit(named('J','QuietPine','P7C'),6);
 await admit(named('J','QuietPine','P7D'),12);
 await delay(2100);
 await admit(named('J','QuietPine','P7D'),6);
 await admit(named('J','QuietPine','P7D'),14);
 await delay(4100);
 await admit(named('J','QuietPine','P7D'),6);
 await admit(named('J','QuietPine','P7D'),15);
 await delay(5100);
 await admit(named('J','QuietPine','P7K'),1);assert.equal((await a.get())[0],1);
 await admit(named('J','QuietPine','P7K'),7);
 await admit(named('J','QuietPine','P7K'),7);
});
await run({},async({admit})=>{
 for(const name of ['CoolBrook','SnowyHill']){
   const host=await admit(named('H',name),0);host.close();
   await host.ends();await delay(320);
 }
 await admit(named('H','AzureGlen'),11);
 await admit(named('J','AzureGlen'),6);
 await delay(1100);
 await admit(named('H','AzureGlen'),0);
});
await run({NGG_PUBLIC_REPO:'example/relay',NGG_PER_IP_CLIENTS:'2'},async({http,open,admit})=>{
 const page=await fetch(http);
 assert(page.headers.get('content-security-policy').includes("default-src 'none'"));
 assert((await page.text()).includes('https://github.com/example/relay/tree/'+fakeCommit));
 const a=await admit(named('H'),0),b=await admit(named('J'),1);
 assert.equal((await a.get())[0],1);
 await assert.rejects(open,/WebSocket rejected/);
 b.send([1]);assert.equal((await a.get())[0],1);
});
await run({NGG_RATE_BYTES_PER_SECOND:'1024',NGG_HANDSHAKE_TIMEOUT_MS:'500',NGG_IDLE_TIMEOUT_MS:'1200'},async({open,admit})=>{
 const incomplete=await open();
 incomplete.send('NGGR4H');await incomplete.ends();
 const a=await admit(named('H'),0),b=await admit(named('J'),1);
 assert.equal((await a.get())[0],1);
 b.send(Buffer.alloc(2048));await Promise.all([a.ends(),b.ends()]);
 const c=await admit(named('H'),0),d=await admit(named('J'),1);
 assert.equal((await c.get())[0],1);
 await Promise.all([c.ends(),d.ends()]);
});
console.log('PASS • private and public metadata, legacy and named pairs, separation, duplicate hosts, wrong invites, 1/2/4/5 s cooldowns, rapid host cancellation, full rooms, capacity, expiry, re-use, timeouts, rate and per-address limits and log hygiene.');
