import {localEvidence} from './local-evidence.mjs'
import assert from 'node:assert/strict'
import {readFileSync} from 'node:fs'
import net from 'node:net'
import vm from 'node:vm'
import test from 'node:test'
import {count,target,trace,pac} from '../probe/desktop-tunnel.mjs'
import {summarize,verified,compare} from '../probe/proxy-metrics.mjs'

const {replay:trialTest, compare:reportTest, json}=localEvidence('proxy-report.html','desktop-proxy')
const doc=json('desktop-proxy')

test('proxy policy sends only the selected secure hosts to loopback',()=>{
  const p=vm.createContext({})
  vm.runInContext(pac(43210),p)
  for(const [url,targeted] of [
    ['https://chatgpt.com/',true],['wss://ws.chatgpt.com/',true],
    ['http://chatgpt.com/',false],['https://chatgpt.com.evil.example/',false],
    ['https://mychatgpt.com/',false],['https://localhost/',false],
    ['https://auth.openai.com/',false],['https://example.org/',false]
  ]) {
    assert.equal(p.FindProxyForURL(url,new URL(url).hostname),targeted?'PROXY 127.0.0.1:43210; DIRECT':'DIRECT')
  }
  for(const x of ['chatgpt.com:8443','ws.chatgpt.com:80','127.0.0.1:443','name@chatgpt.com:443',null]) assert.equal(target(x),null)
  assert.throws(()=>pac(0))
})
test('temporary listener supplies only its designated PAC, rejects other targets and stops',async()=>{
  const t=trace()
  try{
    const ports=await t.listen()
    const reply=await fetch(ports.pacUrl)
    assert.equal(reply.status,200)
    assert.equal(await reply.text(),pac(ports.browser))
    const reject=await fetch(ports.proxyUrl+'/')
    assert.equal(reject.status,405)
    const received=await new Promise((resolve,reject)=>{
      const client=net.connect(ports.runtime,'127.0.0.1')
      client.setTimeout(2000,()=>client.destroy(new Error('timeout')))
      client.once('connect',()=>client.write('CONNECT localhost:443 HTTP/1.1\r\nHost: localhost:443\r\n\r\n'))
      client.once('error',reject)
      client.once('data',chunk=>{resolve(chunk.toString());client.destroy()})
    })
    assert.match(received,/^HTTP\/1\.1 403/)
    assert.equal(t.counters.rejected,2)
    assert.equal(t.entries.length,0)
  }finally{t.close()}
})
test('only timings, byte counts and a handshake indicator are retained',()=>{
  const entry={bytes:[0,0],seconds:{},handshake:[null,null]}
  const body=Buffer.concat([Buffer.from([22,3,1]),Buffer.from('DUMMY-PRIVATE-BODY')])
  count(entry,0,body,1234)
  count(entry,1,body,1478)
  count(entry,1,body,2934)
  assert.deepEqual(entry.handshake,[true,true])
  assert.deepEqual(entry.seconds,{1:[body.length,body.length],2:[0,body.length]})
  assert.ok(!JSON.stringify(entry).includes('DUMMY'))
})
test('port proximity alone never proves ownership, short intervals are not zero-byte samples',()=>{
  const entry={id:1,connected:1,closed:30000,host:'chatgpt.com',source:'pac',owner:'net',
    handshake:[true,true],bytes:[6,12],seconds:{1:[1,2],2:[2,4],3:[3,6]}}
  assert.ok(verified(entry))
  for (const more of [{source:'environment'},{owner:'pending'},{handshake:[true,null]},{bytes:[0,5]},{host:'other.example'}]) {
    assert.ok(!verified({...entry,...more}))
  }
  const w=summarize([entry],1500,3800)
  assert.equal(w.wholeSeconds,1)
  assert.equal(w.sent,2)
  assert.equal(w.received,4)
  assert.equal(summarize([entry],1570,1890).received,null)
  assert.throws(()=>summarize([entry],3000,2000))
})
trialTest('anonymized Windows proxy evidence balances and excludes unattributed connections',()=>{
  assert.equal(doc.entries.length,11)
  assert.equal(doc.allConnections,doc.entries.length+doc.unverified)
  assert.equal(doc.ownerErrors,0)
  for(const e of doc.entries){
    assert.ok(verified(e))
    assert.equal(e.closed>=e.connected,true)
    const sum=Object.values(e.seconds).reduce(([u,d],[tx,rx])=>[u+tx,d+rx],[0,0])
    assert.deepEqual(e.bytes,sum)
    assert.deepEqual(Object.keys(e).sort(),['id','source','host','owner','connected','closed','handshake','bytes','seconds'].sort())
  }
})
trialTest('app turns and cancellation reuse tunnels and the no-prompt interval has traffic',()=>{
  const result=compare(doc)
  assert.equal(result.verifiedConnections,11)
  assert.deepEqual(result.windows.map(w=>[w.ms,w.wholeSeconds,w.opens,w.rows.length,w.sent,w.received]),[
   [2878,2,0,6,410926,7001],[6558,5,0,4,7289,11895]])
  assert.ok(result.windows.every(w=>w.rows.every(r=>r.preexisting&&r.held)))
  assert.deepEqual(result.reused,[22,65,66])
  assert.deepEqual([result.between.wholeSeconds,result.between.rows.length,result.between.sent,result.between.received],[10,3,8894,3656])
  assert.equal(result.windows[1].status,'completed')
  assert.ok(result.between.from>result.windows[0].to && result.between.to<result.windows[1].from)
})
reportTest('offline proxy report reproduces local times and byte counts from anonymized evidence',()=>{
  const html=readFileSync(new URL('../proxy-report.html',import.meta.url),'utf8')
  const time=value=>new Date(value+9*3600000).toISOString().slice(11,23)
  const result=compare(doc)
  const intervals=[result.windows[0],result.between,result.windows[1]]
  const rows=[...html.matchAll(/<tr><td.*?<\/td>(.*?)<\/tr>/g)]
  assert.equal(rows.length,3)
  for (const [i,w] of intervals.entries()) {
    const cells=[...rows[i][1].matchAll(/<td>(.*?)<\/td>/g)].map(m=>m[1].replace(/<[^>]+>/g,''))
    assert.deepEqual(cells,[time(w.from),time(w.to),w.wholeSeconds+'초',String(w.opens),String(w.rows.length),w.sent.toLocaleString('en-US'),w.received.toLocaleString('en-US')])
  }
  const sample=doc.entries.find(e=>e.id===66)
  assert.ok(html.includes((sample.closed-sample.connected)/1000+'초 유지'))
  assert.ok(html.includes((sample.closed-result.windows[1].to)/1000+'초'))
})
