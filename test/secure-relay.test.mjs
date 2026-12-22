import {localEvidence} from './local-evidence.mjs'
import test from 'node:test'
import assert from 'node:assert/strict'
import {readFileSync} from 'node:fs'
import vm from 'node:vm'
import {trace,pac} from '../probe/desktop-tunnel.mjs'
import {confirmed,projectMarks} from '../probe/secure-check.mjs'
import {allowed} from '../probe/connect-check.mjs'
import {codexMetrics,desktopMetrics} from '../probe/relay-replay.mjs'

const {replay:trialTest, compare:reportTest, json}=localEvidence(
  'relay-report.html','https-chatgpt','http-codex','https-codex')
const chat=json('https-chatgpt'),http=json('http-codex')?.run,https=json('https-codex')?.run
test('HTTPS PAC selects localhost for secure allowlisted destinations with no DIRECT fallback',()=>{
  const env=vm.createContext({})
  vm.runInContext(pac(42112,true),env)
  for (const url of ['https://chatgpt.com','wss://ws.chatgpt.com','https://api.openai.com']) {
    assert.equal(env.FindProxyForURL(url,new URL(url).hostname),'HTTPS localhost:42112')
  }
  for (const url of ['https://auth.openai.com','http://chatgpt.com','https://chatgpt.com.example.com']) {
    assert.equal(env.FindProxyForURL(url,new URL(url).hostname),'DIRECT')
  }
})
test('native check does not offer PAC or serve plain requests',async()=>{
  const server=trace(null,allowed)
  try {
    const {browser,pacUrl,proxyUrl}=await server.listen({nativeOnly:true})
    assert.equal(browser,null)
    assert.equal(pacUrl,null)
    assert.equal((await fetch(proxyUrl)).status,405)
    assert.equal(server.entries.length,0)
  } finally {server.close()}
})
test('counter samples require a matching client, protocol, host and bidirectional TLS indicators',()=>{
  const peer={id:1,owner:'native',source:'environment',host:'chatgpt.com',handshake:[true,true],connected:4,
    bytes:[11,22],outerTls:'TLSv1.2'}
  const other={...peer,id:2,owner:'pending'}
  const marks=[{at:5,event:'PreModelRequest',bytes:[[1,2,3],[2,50,60]]}]
  assert.deepEqual(projectMarks([peer,other],marks),[{at:5,event:'PreModelRequest',sent:2,received:3}])
  assert.equal(confirmed(peer,'Codex','http'),false)
  assert.equal(confirmed({...peer,outerTls:null},'Codex','http'),true)
  for (const change of [{source:'pac'},{host:'localhost'},{outerTls:null},{handshake:[true,false]},{bytes:[0,5]}]) {
    assert.equal(confirmed({...peer,...change},'Codex'),false)
  }
})
trialTest('both Codex trials delivered correlated completions and cancellation, no returned model',()=>{
  for (const run of [http,https]) {
    const c=codexMetrics(run)
    assert.ok(c.paired&&c.agree)
    assert.equal(c.requests,3)
    assert.equal(c.responseModels,0)
    assert.deepEqual(run.routes,[])
    assert.equal(run.proxy.ownerErrors,0)
    assert.equal(run.proxy.marks.length,c.attempts.length*2)
    assert.ok(c.attempts.every(a=>a.requestedModel==='gpt-6.3-astra'&&a.responseModel===null&&a.start<a.end))
    const done=c.attempts.filter(a=>a.status==='completed')
    assert.equal(done.length,2)
    assert.ok(done.every(a=>a.sent>0&&a.received>0&&a.usage.input+a.usage.output===a.usage.total))
    const last=c.attempts.at(-1)
    assert.equal(last.status,'cancelled')
    assert.equal(last.usage,null)
    assert.equal(last.tps,null)
  }
})
trialTest('six unsuccessful HTTPS attempts belong to one request, no usage is imputed',()=>{
  const c=codexMetrics(https)
  assert.equal(c.tunnels,6)
  assert.equal(c.attempts.length,9)
  assert.deepEqual(c.attempts.slice(0,7).map(a=>a.attempt),[1,2,3,4,5,6,7])
  assert.ok(c.attempts.slice(0,6).every(a=>a.status==='failed'&&a.request==='Q1'&&!a.usage))
  assert.deepEqual(c.attempts.slice(6).map(a=>[a.ms,a.tps,a.sent,a.received]),
    [[2328,7.7,27567,14444],[3496,1.4,29340,12337],[813,null,0,0]])
})
trialTest('HTTP observation has no retries and the two completions are inside the same long-lived tunnel interval',()=>{
  const c=codexMetrics(http)
  assert.equal(c.tunnels,3)
  assert.deepEqual(c.attempts.map(a=>[a.attempt,a.ms,a.tps,a.sent,a.received]),
    [[1,2184,8.2,22872,3272],[1,1794,2.8,298,1447],[1,810,null,1085,790]])
  assert.ok(http.proxy.tunnels.some(t=>t.connectedAt<c.attempts[0].start&&t.closedAt>c.attempts[1].end))
  assert.deepEqual(http.turns[1].usageUpdates[0],http.turns[0].usageUpdates[1])
})
trialTest('ambiguous or missing process-level samples cannot be assigned to a call',()=>{
  const copy=structuredClone(http)
  const m=copy.proxy.marks.shift()
  assert.throws(()=>codexMetrics(copy),/ambiguous-mark/)
  copy.proxy.marks.push(m,m)
  assert.throws(()=>codexMetrics(copy),/ambiguous-mark/)
})
trialTest('ChatGPT turn records arrived after completion, with no call markers, including manual stop',()=>{
  const result=desktopMetrics(chat)
  assert.equal(chat.entries.length+chat.unverified,chat.allConnections)
  assert.deepEqual([result.tunnels,result.observations,result.active,chat.readErrors],[9,65,0,0])
  assert.deepEqual(result.reused,[35])
  assert.deepEqual(result.windows.map(w=>[w.ms,w.opens,w.closed,w.wholeSeconds,w.sent,w.received]),
    [[1888,0,0,1,35,6119],[8593,0,0,7,50671,16710]])
  assert.deepEqual(chat.turns.map(t=>t.firstObserved-t.end),[15142,47341])
  assert.ok(chat.turns.every(t=>t.appStatus==='completed'))
  assert.deepEqual(chat.signalFields,[])
  assert.ok(result.between.from>chat.turns[0].end&&result.between.to<chat.turns[1].start)
  assert.equal(result.between.sent+result.between.received,85341)
  for (const e of chat.entries) {
    assert.ok(confirmed(e,'ChatGPT'))
    const total=Object.values(e.seconds).reduce(([a,b],[x,y])=>[a+x,b+y],[0,0])
    assert.deepEqual(total,e.bytes)
  }
})
trialTest('saved relay samples contain only metadata, no original IDs, text fields or credentials',()=>{
  for (const obj of [chat,http,https]) {
    assert.doesNotMatch(JSON.stringify(obj),/\b(?:authorization|bearer|cookie|password|secret|session_id|threadId|responseId|request_id|chatId|conversationId)\b|[\da-f]{8}-[\da-f]{4}-[\da-f]{4}|"(?:text|prompt|content|command|headers|body|arguments|preview)"\s*:|[A-Z]:\\\\Users/i)
  }
})
reportTest('offline comparison tables match all live trials and retries in Korean local time',()=>{
  const html=readFileSync(new URL('../relay-report.html',import.meta.url),'utf8')
  const kst=t=>new Date(new Date(t).getTime()+9*3600000).toISOString().slice(11,23)
  const number=n=>n==null?'—':n.toLocaleString('en-US')
  const rows=Array.from(html.matchAll(/<tbody>([\s\S]*?)<\/tbody>/g),m=>
    Array.from(m[1].matchAll(/<tr>(.*?)<\/tr>/g),r=>Array.from(r[1].matchAll(/<td[^>]*>(.*?)<\/td>/g),c=>c[1])))
  assert.equal(rows.length,4)
  for(const [i,run] of [http,https].entries()) {
    const list=codexMetrics(run).attempts.filter(t=>t.status!=='failed')
    assert.deepEqual(rows[i],list.map(t=>[t.request+(t.attempt===1?'':' · '+t.attempt+'차'),
      t.status==='completed'?'완료':'취소',kst(t.start),kst(t.end),(t.ms/1000).toFixed(3)+'초',
      number(t.usage?.input),number(t.usage?.cachedInput),number(t.usage?.output),number(t.tps)]))
  }
  assert.deepEqual(rows[2],codexMetrics(https).attempts.filter(t=>t.status==='failed').map(t=>[
    String(t.attempt),kst(t.start),kst(t.end),t.ms+' ms']))
  const g=desktopMetrics(chat)
  assert.deepEqual(rows[3].map(r=>r.slice(1)),[g.windows[0],g.between,g.windows[1]].map(w=>[
    kst(w.from),kst(w.to),w.wholeSeconds+'초',String(w.opens),String(w.rows.length),number(w.sent),number(w.received)]))
  assert.doesNotMatch(html,/<script|<iframe|https?:\/\//i)
})
