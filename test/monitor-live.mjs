import {createServer,request} from 'node:http'
import {createHash,randomBytes} from 'node:crypto'
import {once} from 'node:events'
import {setTimeout as delay} from 'node:timers/promises'
import assert from 'node:assert/strict'
import {Stats} from '../monitor/store.mjs'
import {Collector,startRelay} from '../monitor/engine.mjs'

const config={mitm:process.argv[2],sid:'test',exe:'test',cli:'test'}
const s=new Stats(':memory:',randomBytes(32))
const c=new Collector(s)
const secret='SENSITIVE_FIXTURE'
const clients=new Set()
const model='gpt-6.3-astra'
const payload=(id,stage)=>JSON.stringify({type:'response.'+stage,response:{id,model,output:[{text:secret}],
  reasoning:{effort:'medium'},service_tier:id==='websocket'?'fast':'default',
  usage:stage==='completed'?{input_tokens:40,output_tokens:16,input_tokens_details:{cached_tokens:20,cache_write_tokens:0}}:null}})
const msg={conversation_id:'test-ordinary',message:{author:{role:'assistant'},metadata:{model_slug:'gpt-6-2',thinking_effort:'extended',service_tier:'priority'},content:{parts:[secret]}}}
const data=x=>'data: '+x+'\n\n'
const firstChat=data(JSON.stringify(msg))
const finishChat=data(JSON.stringify({type:'message_stream_complete'}))+data('[DONE]')
const server=createServer((req,res)=>{
  req.resume()
  const chat=req.url.includes('/conversation')
  res.writeHead(200,{'Content-Type':'text/event-stream','connection':'close'})
  res.write(chat?firstChat:data(payload('sse','created')))
  setTimeout(()=>res.end(chat?finishChat:data(payload('sse','completed'))+data('[DONE]')),550)
})
server.on('connection',s=>{clients.add(s);s.on('close',()=>clients.delete(s));s.on('error',()=>{})})
server.on('upgrade',(req,socket)=>{
  const key=createHash('sha1').update(req.headers['sec-websocket-key']+'258EAFA5-E914-47DA-95CA-C5AB0DC85B11').digest('base64')
  socket.write('HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: '+key+'\r\n\r\n')
  const send=stage=>{const b=Buffer.from(payload('websocket',stage));socket.write(Buffer.concat([Buffer.from([129,126,b.length>>8,b.length&255]),b]))}
  socket.once('data',()=>{send('created');setTimeout(()=>{send('completed');socket.end(Buffer.from([136,2,3,232]))},550)})
})
async function until(ok){
  for(let i=0;i<220;i++){if(ok())return;await delay(25)}
  throw new Error('event missing')
}
server.listen(0,'127.0.0.1')
await once(server,'listening')
const port=server.address().port,base='127.0.0.1:'+port
let proxy,ws
try{
  proxy=await startRelay(config,c,port)
  const via={host:'127.0.0.1',port:proxy.port,agent:false}
  const doPost=chat=>new Promise((resolve,reject)=>{
    const req=request({...via,method:'POST',
      path:'http://'+base+(chat?'/backend-api/f/conversation':'/backend-api/codex/responses'),
      headers:{'content-type':'application/json',host:base}},res=>{
        let str='';res.on('data',d=>str+=d);res.on('end',()=>resolve(str))
      })
    req.on('error',reject)
    req.end(JSON.stringify({model:chat?'auto':model,conversation_id:'test-ordinary',messages:[secret],
      ...chat?{thinking_effort:'light',fast_mode:true}:{reasoning:{effort:'xhigh',summary:secret},service_tier:'fast'}}))
  })
  const chat=doPost(true),reply=doPost(false)
  const getRows=()=>s.q('select * from presentation').all()
  await until(()=>getRows().filter(e=>e.state==='live'&&e.actual).length===2)
  await until(()=>getRows().some(e=>e.state==='live'&&e.effort_request==='xhigh'&&e.tier_report==='default'))
  assert.ok((await chat)===firstChat+finishChat)
  assert.ok((await reply)===data(payload('sse','created'))+data(payload('sse','completed'))+data('[DONE]'))
  // Use an absolute-form Upgrade on the same forward proxy as both SSE requests.
  const req=request({...via,path:'http://'+base+'/backend-api/codex/responses',
    headers:{host:base,Upgrade:'websocket',Connection:'Upgrade','Sec-WebSocket-Version':'13',
      'Sec-WebSocket-Key':randomBytes(16).toString('base64')}})
  const upgrade=once(req,'upgrade',{signal:AbortSignal.timeout(6000)})
  req.end()
  const [response,socket,head]=await upgrade
  assert.equal(response.statusCode,101)
  ws=socket
  const received=[head]
  ws.on('data',chunk=>received.push(chunk))
  const frame=Buffer.from(JSON.stringify({type:'response.create',model,reasoning:{effort:'high'},service_tier:'priority'}))
  assert.ok(frame.length<126)
  const mask=randomBytes(4)
  for(let i=0;i<frame.length;i++)frame[i]^=mask[i%4]
  ws.write(Buffer.concat([Buffer.from([129,128|frame.length]),mask,frame]))
  await until(()=>getRows().some(e=>e.kind==='call'&&e.state==='live'))
  await until(()=>getRows().filter(e=>e.state==='done').length===3&&Buffer.concat(received).includes(payload('websocket','completed')))
  assert.ok(Buffer.concat(received).includes(payload('websocket','created')))
  const rows=getRows()
  assert.ok(rows.every(e=>e.wire&&e.start<e.finish))
  assert.equal(rows.filter(e=>e.cost>0&&e.inp===40&&e.out===16).length,2)
  const modes=e=>[e.effort_request,e.effort_report,e.tier_request,e.tier_report]
  const standard=rows.find(e=>e.tier_report==='default'),fast=rows.find(e=>e.tier_report==='fast')
  assert.deepEqual(modes(rows.find(e=>e.kind==='turn')),['light','extended','fast','priority'])
  assert.deepEqual(modes(standard),['xhigh','medium','fast','default'])
  assert.deepEqual(modes(fast),['high','medium','priority','fast'])
  assert.equal(fast.cost,standard.cost*2)
  assert.ok(!JSON.stringify(rows).includes(secret)&&!JSON.stringify(rows).includes('test-ordinary'))
  console.log('PASS | one forward proxy | ChatGPT SSE, Codex SSE and WebSocket | live start, end, rate, no text, unchanged forwarding')
}catch(e){
  console.log(c.counts,s.q("select state,kind,actual,count(*) n from events group by state,kind,actual").all())
  throw e
}finally{ws?.destroy();await proxy?.close();for(const cl of clients)cl.destroy();server.close();s.close()}
