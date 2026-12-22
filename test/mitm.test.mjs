import {localEvidence} from './local-evidence.mjs'
import {test} from 'node:test'
import assert from 'node:assert/strict'
import {createHmac,randomBytes} from 'node:crypto'
import {readFileSync} from 'node:fs'
import {observations} from '../probe/mitm.mjs'
import {estimate,replay,desktopEvidence} from '../probe/mitm-replay.mjs'
import {withoutTrialGateway} from '../probe/desktop-run.mjs'

const {replay:trialTest, compare:reportTest, json}=localEvidence('mitm-report.html','mitm-codex','mitm-desktop')
const live=json('mitm-codex')?.run
const desktop=json('mitm-desktop')
const makeTrial=()=>{
  const key=randomBytes(32),trace=observations(key)
  const id='one-use-id'
  const ref=createHmac('sha256',key).update(id).digest('hex')
  const usage={input:100,cachedInput:80,output:2,cacheWriteInput:0,total:102}
  const base={transport:'ws',ref,model:'gpt-6.3-astra',unexpected:'unsafe-raw-text'}
  trace.record({...base,kind:'created',ms:110})
  trace.record({...base,kind:'first_text',ms:120})
  const done={...base,kind:'completed',ms:130,usage}
  const hook={attempt:2,status:'completed',response:id}
  const row={attempt:2,request:'Q1',status:'completed',usage,start:new Date(100).toISOString(),end:new Date(140).toISOString(),requestedModel:'gpt-other'}
  const result=()=>trace.bind({calls:[{...row}],issues:[]})
  return {done,trace,hook,result}
}

test('response attribution requires an exact ID, not timing or token proximity',()=>{
  const {done,trace,hook,result}=makeTrial()
  trace.record(done)
  trace.hook({...hook,response:'another'},'Q1')
  assert.equal(result().calls[0].stream,undefined)
  assert.equal(trace.stats.streams[0].linked,false)
  trace.hook(hook,'Q1')
  const row=result().calls[0]
  assert.equal(row.stream,'S1')
  assert.equal(row.modelComparison,'different')
  assert.equal(row.wireUsageMatch,true)
  assert.equal(row.wireStartBeforeEnd,true)
  const encoded=JSON.stringify({row,stats:trace.stats})
  for(const forbidden of ['unsafe-raw-text',hook.response,done.ref])assert.ok(!encoded.includes(forbidden))
})

test('ambiguous response IDs and duplicate completion events are not attributed twice',()=>{
  for(const duplicate of ['end','hook']){
    const {trace,done,hook,result}=makeTrial()
    trace.record(done);trace.hook(hook,'Q1')
    assert.equal(result().calls[0].stream,'S1')
    if(duplicate==='end')trace.record(done)
    else trace.hook(hook,'Q2')
    assert.equal(result().calls[0].stream,undefined)
    assert.equal(trace.stats.streams[0].linked,false)
  }
})

test('an absent terminal model never inherits the requested or creation model',()=>{
  const {trace,done,hook,result}=makeTrial()
  trace.hook(hook,'Q1')
  trace.record({...done,model:null})
  const row=result().calls[0]
  assert.equal(row.modelComparison,'unknown')
  assert.equal(row.responseModel,null)
  assert.equal(estimate({...row,requestedModel:'gpt-6.3-astra'}).basis,'requested')
})

test('a genuine usage conflict is flagged and excluded from pricing',()=>{
  const {trace,done,hook,result}=makeTrial()
  trace.hook(hook,'Q1')
  trace.record({...done,usage:{...done.usage,output:9}})
  const report=result()
  assert.deepEqual(report.issues,['wire-usage-mismatch'])
  assert.equal(estimate(report.calls[0]),null)
})

trialTest('Codex trial matched wire usage to the two completions in one WebSocket',()=>{
  const r=replay(live)
  assert.equal(live.proxy.events.ws,1)
  assert.ok(r.paired)
  assert.deepEqual([r.matched,r.unlinked],[2,1])
  assert.deepEqual(r.calls.map(c=>[c.ms,c.wireMs,c.tps,c.firstTextMs]),[
    [2122,1251,8.5,null],[2065,1636,2.4,1966],[815,null,null,null]])
  assert.ok(r.calls.slice(0,2).every(c=>c.wireUsageFields.length===6&&c.wireUsageMatch&&
    c.wireStartBeforeEnd&&c.responseModel==='gpt-6.3-astra'&&c.modelComparison==='same'))
  assert.equal(r.calls[2].price,null)
  assert.equal(live.proxy.streams[2].end,null)
  assert.equal(live.proxy.streams[2].linked,false)
  assert.deepEqual(r.totals,{input:31528,cachedInput:15740,output:23,usd:0.13352,requestedUsd:0,priced:2,unpriced:1})
})

trialTest('a tampered replay does not pass and no duplicate usage is silently summed',()=>{
  const tampered=structuredClone(live)
  tampered.proxy.streams[1].usage.output++
  assert.throws(()=>replay(tampered),/inconsistent-usage/)
  const duplicate=structuredClone(live)
  duplicate.calls[1].stream=duplicate.calls[0].stream
  assert.throws(()=>replay(duplicate),/invalid-stream-link/)
})

test('Standard short and long rates count cached input once and reject incomplete usage',()=>{
  const call={status:'completed',responseModel:'gpt-6.3-astra',usage:{cacheWriteInput:0}}
  const cost=fields=>estimate({...call,usage:{...call.usage,input:272000,output:0,cachedInput:0,...fields}})
  assert.equal(cost({}).usd,2.176)
  assert.equal(cost({input:272001}).usd,4.352016)
  assert.equal(cost({input:272001,cachedInput:272001}).usd,.2176008)
  for(const bad of [{input:1,cachedInput:2},{output:-1},{cacheWriteInput:7},{cachedInput:null}])assert.equal(cost(bad),null)
  assert.equal(estimate({...call,responseModel:'gpt-unknown'}),null)
  assert.equal(estimate({...call,status:'failed'}),null)
})

trialTest('desktop trial had no gateway streams during the selected normal chat',()=>{
  const result=desktopEvidence(desktop)
  assert.deepEqual([result.before,result.overlap,result.unknown,result.priorGapMs],[4,0,0,8967])
  assert.ok(!result.chatLinked)
  assert.deepEqual([result.window.ms,result.window.rows.length,result.verified,result.window.wholeSeconds],[3524,5,14,2])
  assert.equal(result.recordLagMs,42264)
  const overlap=structuredClone(desktop)
  overlap.gateway.streams[3].end=new Date(desktop.turn.start+50).toISOString()
  assert.equal(desktopEvidence(overlap).overlap,1)
  assert.ok(!desktopEvidence(overlap).chatLinked)
})

test('trial cleanup accounts for reordered TOML and preserves unrelated values',()=>{
  const base='https://localhost:41729/probe-'+'b'.repeat(36)+'/backend-api/codex'
  const lines='other = 2\r\nopenai_base_url = "'+base+'"\r\n[settings]\r\nok = true'
  assert.equal(withoutTrialGateway(lines,base),'other = 2\r\n[settings]\r\nok = true')
  assert.equal(withoutTrialGateway(lines,base.replace('41729','41728')),lines)
})

trialTest('trial reports contain no raw IDs, paths, prompts, authentication data or messages',()=>{
  for(const data of [live,desktop]){
    assert.doesNotMatch(JSON.stringify(data),/"(?:content|prompt|text|email|user|body|delta|ref|headers|preview|itemid|request_id|response_id|thread_id|conversation_id|authorization|cookie|access_token|arguments)"\s*:|resp_[a-zA-Z0-9_-]{8}|[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}|[a-f0-9]{64}|\/probe-|[A-Z]:\\\\Users|bearer\s/i)
  }
})

reportTest('HTML tables reproduce the hook, stream and ordinary chat timestamps, counts and estimates',()=>{
  const html=readFileSync(new URL('../mitm-report.html',import.meta.url),'utf8')
  const sets=Array.from(html.matchAll(/<tbody>([\s\S]*?)<\/tbody>/g),part=>
    Array.from(part[1].matchAll(/<tr>(.*?)<\/tr>/g),row=>
      Array.from(row[1].matchAll(/<td[^>]*>(.*?)<\/td>/g),c=>c[1])))
  const time=t=>t?new Date((typeof t==='number'?t:Date.parse(t))+9*3600000).toISOString().slice(11,23):'—'
  const n=v=>v==null?'—':v.toLocaleString('en-US')
  const report=replay(live)
  assert.equal(sets.length,3)
  assert.deepEqual(sets[0],report.calls.map(c=>[c.request,c.status==='completed'?'완료':'취소',time(c.start),time(c.end),
    n(c.usage?.input),n(c.usage?.cachedInput),n(c.usage?.output),n(c.tps),c.price?'$'+c.price.usd.toFixed(6):'—']))
  assert.deepEqual(sets[1],live.proxy.streams.map(s=>[s.label,s.createdModel,time(s.created),time(s.end),
    s.responseModel??'—',report.calls.find(c=>c.stream===s.label)?.request??'—']))
  assert.deepEqual(sets[2].slice(0,-1),desktop.gateway.streams.map((s,i)=>[
    '게이트웨이 '+(i+1),s.responseModel,time(s.created),time(s.end),'제외']))
  assert.deepEqual(sets[2].at(-1),['일반 채팅','미확인',time(desktop.turn.start),time(desktop.turn.end),'미산정'])
  assert.ok(html.includes('$'+report.totals.usd.toFixed(6)))
  assert.ok(html.includes((desktopEvidence(desktop).priorGapMs/1000)+'초'))
  assert.doesNotMatch(html,/<script|<iframe|<img|<link/i)
})
