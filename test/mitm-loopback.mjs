import {once} from 'node:events'
import {createHash} from 'node:crypto'
import {createServer} from 'node:http'
import {request} from 'node:https'
import {getCACertificates,setDefaultCACertificates} from 'node:tls'
import {setTimeout as sleep} from 'node:timers/promises'
import assert from 'node:assert/strict'
import {startGateway} from '../probe/mitm.mjs'

const marker='COROXY_PRIVATE_TEST_SENTINEL'
const model='gpt-example'
const usage={input_tokens:300,output_tokens:72,total_tokens:372,input_tokens_details:{cached_tokens:120},
  output_tokens_details:{reasoning_tokens:22}}
const frame=(type,id)=>JSON.stringify({type:'response.'+type,response:{id,model,
  usage:type==='completed'?usage:null,output:[{text:marker+' 한글'}]}})
const message=(id)=>JSON.stringify({type:'response.output_text.delta',response_id:id,delta:marker})
const sse=[': hello\r\n\r\n','data: '+frame('created','fixture-sse')+'\r\n\r\n',
  'data: '+message('fixture-sse')+'\n\n','data: '+frame('completed','fixture-sse')+'\n\n','data: [DONE]\n\n']
const events=[]
async function until(pred) {
  for(let i=0;i<160;i++){if(pred())return;await sleep(25)}
  throw new Error('missing-live-event')
}
function wsFrame(data) {
  const b=Buffer.from(data)
  return Buffer.concat([b.length<=125?Buffer.from([129,b.length]):Buffer.from([129,126,b.length>>8,b.length&255]),b])
}
const accepted=[]
let hold,finish
const gate=new Promise(r=>{hold=r})
const wsGate=new Promise(r=>{finish=r})
const clients=new Set()
const origin=createServer(async(req,res)=>{
  accepted.push(req.url)
  req.resume()
  res.writeHead(200,{'content-type':'text/event-stream','cache-control':'no-cache','connection':'close'})
  const first=Buffer.from(sse[0]+sse[1])
  const off=first.indexOf(Buffer.from('한'))+1
  res.write(first.subarray(0,off))
  await sleep(30)
  res.write(first.subarray(off))
  await gate
  res.end(sse.slice(2).join(''))
})
origin.on('connection',s=>{clients.add(s);s.on('close',()=>clients.delete(s));s.on('error',()=>{})})
origin.on('upgrade',async(req,socket)=>{
  accepted.push(req.url)
  const accept=createHash('sha1').update(req.headers['sec-websocket-key']+'258EAFA5-E914-47DA-95CA-C5AB0DC85B11').digest('base64')
  socket.write('HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: '+accept+'\r\n\r\n')
  socket.write(wsFrame(frame('created','fixture-ws')))
  await wsGate
  socket.write(wsFrame(message('fixture-ws')))
  socket.write(wsFrame(frame('completed','fixture-ws')))
  socket.end(Buffer.from([136,2,3,232]))
})
origin.listen(0,'127.0.0.1')
await once(origin,'listening')
const root=getCACertificates('system')
setDefaultCACertificates(root)
let gateway
function read(path) {
  return new Promise((resolve,reject)=>{
    const req=request(path,{method:'POST',ca:root,family:4,agent:false,headers:{'x-fixture':marker}},res=>{
      const chunks=[]
      res.on('data',d=>chunks.push(d))
      res.on('end',()=>resolve({status:res.statusCode,text:Buffer.concat(chunks).toString()}))
    })
    req.on('error',()=>reject(new Error('local-request-error')))
    req.setTimeout(8000,()=>req.destroy())
    req.end(marker)
  })
}
try {
  gateway=await startGateway(process.argv[2],{fixturePort:origin.address().port,onEvent:e=>events.push(e)})
  const blocked=await read(gateway.base+'/other')
  assert.equal(blocked.status,403)
  assert.equal(accepted.length,0)
  const reply=read(gateway.base+'/responses')
  await until(()=>events.some(e=>e.kind==='created'&&e.transport==='sse'))
  assert.equal(events.some(e=>e.kind==='completed'),false)
  hold()
  const received=await reply
  assert.equal(received.status,200)
  assert.equal(received.text===sse.join(''),true)
  await until(()=>events.some(e=>e.kind==='completed'&&e.transport==='sse'))
  const ws=new WebSocket(gateway.base.replace('https:','wss:')+'/responses')
  const messages=[]
  ws.addEventListener('message',e=>messages.push(e.data))
  await until(()=>events.some(e=>e.kind==='created'&&e.transport==='ws'))
  assert.equal(events.some(e=>e.kind==='completed'&&e.transport==='ws'),false)
  finish()
  await until(()=>events.some(e=>e.kind==='completed'&&e.transport==='ws')&&messages.length===3)
  assert.equal(messages[2]===frame('completed','fixture-ws'),true)
  assert.ok(accepted.every(u=>u==='/backend-api/codex/responses'))
  assert.equal(accepted.length,2)
  for (const [i,transport] of ['sse','ws'].entries()) {
    gateway.hook({response:'fixture-'+transport,status:'completed',attempt:1},'Q'+i)
  }
  const report=gateway.bind({issues:[],calls:['Q0','Q1'].map(request=>({request,attempt:1,status:'completed',
    requestedModel:'gpt-requested',usage:{input:300,output:72,total:372}}))})
  assert.ok(report.calls.every(c=>c.modelComparison==='different'&&c.wireUsageMatch===true))
  const result=JSON.stringify({stats:gateway.stats,report,events})
  assert.ok(!result.includes(marker)&&!result.includes('fixture-')&&!result.includes('/probe-'))
  assert.equal(gateway.stats.invalid,0)
  assert.ok(gateway.stats.streams.every(s=>s.firstText&&s.created&&s.usage.cachedInput===120&&s.usage.reasoningOutput===22))
  console.log(JSON.stringify({source:'loopback-synthetic',tls:gateway.stats.localTls,
    transports:['sse','ws'],observedBeforeCompletion:true,unmodified:true,unrelatedPathBlocked:true,
    linked:gateway.stats.streams.length,rawMarkerAbsent:true}))
} catch(e) {
  console.error('Local mitm test failed',/^[a-zA-Z_-]{1,80}$/.test(e.message)?e.message:'fixture-assertion',
    gateway?.stats.events??{},events.map(e=>e.kind))
  process.exitCode=1
} finally {
  hold();finish()
  await gateway?.close()
  for(const s of clients)s.destroy()
  origin.close()
}
