import assert from 'node:assert/strict'
import {createServer, request} from 'node:http'
import {createGzip,constants} from 'node:zlib'
import {createHash,randomBytes} from 'node:crypto'
import {once} from 'node:events'
import {setTimeout as sleep} from 'node:timers/promises'
import {forwardProxy} from '../probe/forward-desktop.mjs'

const marker='PRIVATE_TEST_SENTINEL'
const chat='11111111-0000-4000-8000-000000000000'
const match=String(BigInt('0x'+chat.replaceAll('-',''))%9007199254740881n)
const model='gpt-example'
const msg=JSON.stringify({conversation_id:chat,message:{id:marker,author:{role:'assistant'},
  content:{parts:[marker]},metadata:{model_slug:model,default_model_slug:'auto'}}})
const packet=type=>JSON.stringify({type:'response.'+type,response:{id:marker,model,
  usage:type==='completed'?{input_tokens:150,output_tokens:25,total_tokens:175}:null}})
const data=x=>'data: '+x+'\r\n\r\n'
const uncompressed=data(msg)+data(packet('created'))+data(packet('completed'))+data('[DONE]')
const clients=new Set()
let resume
const gate=new Promise(r=>resume=r)
const origin=createServer(async(req,res)=>{
  req.resume()
  res.writeHead(200,{'Content-Type':'text/event-stream','Content-Encoding':'gzip','connection':'close'})
  const gz=createGzip()
  gz.pipe(res)
  gz.write(data(msg).slice(0,10))
  gz.flush(constants.Z_SYNC_FLUSH)
  await sleep(35)
  gz.write(data(msg).slice(10)+data(packet('created')))
  gz.flush(constants.Z_SYNC_FLUSH)
  await gate
  gz.end(data(packet('completed'))+data('[DONE]'))
})
origin.on('connection',s=>{clients.add(s);s.on('close',()=>clients.delete(s));s.on('error',()=>{})})
origin.on('upgrade',(req,s)=>{
  const accept=createHash('sha1').update(req.headers['sec-websocket-key']+'258EAFA5-E914-47DA-95CA-C5AB0DC85B11').digest('base64')
  s.write('HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: '+accept+'\r\n\r\n')
  const b=Buffer.from(JSON.stringify({payload:{conversation_id:chat,data:packet('created')}}))
  s.write(Buffer.concat([Buffer.from([129,126,b.length>>8,b.length&255]),b]))
})
origin.listen(0,'127.0.0.1')
await once(origin,'listening')
const fixture=origin.address().port
const proxy=forwardProxy(process.argv[2],{fixture,match})
const events=proxy.counters.events
async function until(pred){
  for(let i=0;i<180;i++){
    if(pred())return
    await sleep(30)
  }
  throw new Error('missing-live-event')
}
let sock
try{
  const {browser:port}=await proxy.listen()
  const base='http://127.0.0.1:'+fixture
  const params={host:'127.0.0.1',port,agent:false}
  const reply=new Promise((resolve,reject)=>{
    const req=request({...params,path:base+'/backend-api/f/conversation',method:'POST',
      headers:{host:'127.0.0.1:'+fixture,'content-type':'application/json','x-fixture':marker}},res=>{
        const chunks=[]
        res.on('data',d=>chunks.push(d))
        res.on('end',()=>resolve(Buffer.concat(chunks)))
      })
    req.on('error',()=>reject(new Error('local-request-error')))
    req.end(JSON.stringify({model:'auto',conversation_id:chat,messages:[marker]}))
  })
  reply.catch(()=>{})
  await until(()=>events.some(e=>e.signal==='created'&&e.stream==='sse'))
  assert.ok(events.some(e=>e.target&&e.requestedModel==='auto'))
  assert.ok(events.some(e=>e.target&&e.slug===model))
  assert.ok(!events.some(e=>e.signal==='completed'))
  resume()
  const {gunzipSync}=await import('node:zlib')
  assert.equal(gunzipSync(await reply).toString(),uncompressed)
  await until(()=>events.some(e=>e.signal==='completed'&&e.input===150&&e.output===25))
  const start=events.find(e=>e.signal==='created')
  const finish=events.find(e=>e.signal==='completed')
  assert.ok(start.response&&start.response===finish.response&&start.received<finish.ms)
  const req=request({...params,path:base+'/ws',headers:{host:'127.0.0.1:'+fixture,Upgrade:'websocket',
    Connection:'Upgrade','Sec-WebSocket-Version':'13','Sec-WebSocket-Key':randomBytes(16).toString('base64')}})
  req.on('upgrade',(_res,s)=>{sock=s;s.on('error',()=>{})})
  req.on('error',()=>{})
  req.end()
  await until(()=>events.some(e=>e.stream==='ws'&&e.signal==='created'&&e.target))
  const stats=JSON.stringify([proxy.counters,proxy.entries])
  for(const v of [marker,chat,match,base,'x-fixture','messages'])assert.ok(!stats.includes(v))
  assert.equal(proxy.counters.invalid+proxy.counters.addonErrors+proxy.counters.overflow,0)
  assert.ok(proxy.entries.every(e=>e.owner==='fixture'))
  console.log(JSON.stringify({fixture:true,gzipSseBeforeEnd:true,websocket:true,redaction:true,unchanged:true}))
}catch(e){
  console.error(JSON.stringify({counters:proxy.counters,entries:proxy.entries}).slice(0,2400))
  throw e
}finally{
  resume()
  sock?.destroy()
  await proxy.close()
  for(const client of clients)client.destroy()
  origin.close()
}
