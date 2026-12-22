import {localEvidence} from './local-evidence.mjs'
import {test} from 'node:test'
import assert from 'node:assert/strict'
import {readFileSync} from 'node:fs'
import {assess,evidence} from '../probe/forward-replay.mjs'
import {sanitize} from '../probe/forward-desktop.mjs'

const {replay:trialTest, compare:reportTest, read}=localEvidence('forward-report.html','mitm-forward')
const text=read('mitm-forward')
const runs=text===undefined ? [] : JSON.parse(text).runs
const trials=runs.flatMap(run=>run.exchanges)
const rows=runs.flatMap(run=>run.exchanges.map(x=>assess(x,run.samples)))

trialTest('ordinary live SSE records show the model slug while streaming on the test network service',()=>{
  assert.equal(trials.length,3)
  assert.ok(trials.every(t=>t.process==='desktop'&&t.windowsSample==='net'))
  assert.ok(rows.every(x=>x.requested==='gpt-6-2'&&x.assistantSlugs.join()==='gpt-6-2'&&
    x.modelWhileStreaming&&x.firstModel<x.firstContent&&x.parseGaps===0))
  assert.deepEqual(rows.map(x=>x.elapsed),[11822,6478,3919])
  assert.deepEqual(rows.map(x=>x.firstModel-x.request),[5206,3626,1379])
  assert.equal(rows[2].packets,21)
})

trialTest('a transport error also follows both [DONE] markers and cannot prove a user cancellation',()=>{
  assert.deepEqual(rows.map(x=>x.until),['[DONE]','error','[DONE]'])
  assert.ok(rows.every(x=>x.transportKind==='error'))
  assert.ok(rows[0].done<rows[0].transportEnd&&rows[2].done<rows[2].transportEnd)
  assert.equal(rows[1].streamComplete,null)
  assert.equal(trials[1].action,'user-stop')
  assert.ok(runs.every(d=>d.observations.observations.at(-1).turns.every(t=>t.status==='completed')))
})

trialTest('a conversation request with multiple turn labels is not two model calls',()=>{
  assert.ok(rows.every(x=>x.requestLabels===1&&x.turnLabels===2&&x.responseLabels===0&&x.paired===0))
  assert.ok(rows.every(x=>x.numericTokens===0&&x.usageObjects===0&&!x.explicitRouting&&x.lifecycleEvents===0))
  for(const run of runs){
    assert.deepEqual(run.transport.unboundNumericUsage,0)
    assert.ok(run.transport.unboundUsage.length>0)
    assert.ok(run.transport.unboundUsage.every(n=>n<run.exchanges[0].stream[0].ms))
    assert.ok(!run.extra.some(e=>e.input!=null||e.output!=null))
  }
})

function sampleExchange() {
  const stream=[
    {kind:'request',route:'conversation',post:true},
    {kind:'selection',target:true},
    {kind:'headers',stream:'sse',status:200},
    {kind:'signal',signal:'target',target:true},
    {kind:'signal',signal:'done',target:true},
    {kind:'end'}
  ].map((event,i)=>({...event,channel:1,ms:i*500,received:i*500+1}))
  return {process:'desktop',stream}
}

test('gateway labels or untagged streams cannot bind a different chat',()=>{
  for(const change of [x=>{x.stream[0].route='codex'},x=>{x.stream[1].target=false},
    x=>{x.stream.find(e=>e.signal==='target').target=false},x=>{x.stream[4].channel++}]){
    const x=sampleExchange()
    change(x)
    assert.throws(()=>assess(x),/missing-chat-binding/)
  }
  assert.throws(()=>evidence({proxy:{mode:'regular',scopeCheck:false}}),/unverified-test-state/)
})

test('paired usage needs the same response ID and an observed live beginning',()=>{
  const x=sampleExchange()
  const data=x.stream.find(e=>e.signal==='target')
  const start={...data,signal:'created',response:1}
  const end={...data,signal:'completed',ms:data.ms+200,response:1,responseModel:'gpt-test',input:100,output:2}
  x.stream.splice(-2,0,start,end)
  assert.equal(assess(x).paired,1)
  end.response=2
  assert.equal(assess(x).paired,0)
  end.response=1
  start.received=end.ms+1
  assert.equal(assess(x).paired,0)
  start.received=data.received
  delete end.input
  assert.equal(assess(x).paired,0)
})

trialTest('each direct connection statistic is limited to its observation window',()=>{
  assert.deepEqual(runs.map(r=>r.transport.samples),[47,48])
  assert.deepEqual(runs.map(r=>r.transport.samplesDirect),[45,0])
  assert.deepEqual(rows.map(x=>[x.samples,x.peakDirect]),[[4,1],[3,1],[1,0]])
  assert.ok(runs[1].samples.every(s=>s.directNode===0&&s.direct===0))
  for(const r of runs){
    assert.equal(r.transport.tlsFailedInChat,0)
    assert.equal(r.transport.tlsFailed,3)
    assert.equal(r.addonErrors+r.invalid+r.overflow,0)
    assert.ok(r.transport.peakUdpSockets>0)
  }
  assert.equal(assess(trials[0],[]).peakDirect,null)
})

test('redaction keeps only enumerated metadata values and synthetic counters',()=>{
  if(text!==undefined)assert.doesNotMatch(text,/[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}|authorization|cookie|bearer|http[s]?:\/\/|C:\\|"content"|"text"|"body"|"prompt"|"port"|"pid"/i)
  const input={kind:'signal',ms:1,model:'unknown value',response:'not-an-index',slug:'gpt-test',
    raw:'private',port:1234,target:true,token:'sensitive',role:'custom',input:-1,authorization:'secret'}
  assert.deepEqual(sanitize(input),{kind:'signal',ms:1,slug:'gpt-test',target:true})
  assert.equal(sanitize({kind:'unexpected',ms:4}),null)
})

reportTest('the offline report uses the actual KST timeline and transport samples',()=>{
  const html=readFileSync(new URL('../forward-report.html',import.meta.url),'utf8')
  const tables=Array.from(html.matchAll(/<tbody>([\s\S]*?)<\/tbody>/g),part=>
    Array.from(part[1].matchAll(/<tr>(.*?)<\/tr>/g),row=>
      Array.from(row[1].matchAll(/<td>(.*?)<\/td>/g),cell=>cell[1])))
  const kst=ms=>new Date(ms+32400000).toISOString().slice(11,23)
  assert.deepEqual(tables[0],rows.map((x,i)=>['0'+(i+1),kst(x.request),kst(x.firstModel),
    kst(x.firstContent),kst(x.done??x.transportEnd)]))
  for(const row of rows)assert.ok(html.includes((row.elapsed/1000).toFixed(3)+'초'))
  assert.deepEqual(tables[1].map(row=>row.slice(1)),runs.map(({transport:t})=>
    [t.samplesDirect+' / '+t.samples,t.sse+'건',t.ws+'개',t.frames+'개']))
  assert.doesNotMatch(html,/<script|<iframe|<img|<link/i)
})
