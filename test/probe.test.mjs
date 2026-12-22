import {localEvidence} from './local-evidence.mjs'
import test from 'node:test'
import assert from 'node:assert/strict'
import {readFileSync} from 'node:fs'
import {Ledger,projectHook,usage} from '../probe/events.mjs'
import {allowed} from '../probe/connect-check.mjs'
import {assessCodex,assessChat,decide} from '../probe/assess.mjs'

const {replay:trialTest, compare:reportTest, json:fixture}=localEvidence(
  'report.html','codex','desktop','chatgpt','control','desktop-proxy')
const tokens = {input_tokens:13,cached_input_tokens:4,output_tokens:7,reasoning_output_tokens:2,total_tokens:20}
const raw = {kind:'sampling',request_id:'q',attempt_number:1,thread_id:'tid-private',turn_id:'turn-private',model:'gpt-probe'}
function hook(end,extra={}) {
  return projectHook({...raw,hook_event_name:end?'PostModelRequest':'PreModelRequest',
    ...(end?{response_id:'rid-private',status:'completed',token_usage:tokens}:{}),...extra})
}

test('the transport strips unrelated metadata, content, auth and error strings',()=>{
  const h=hook(true,{error:'secret',transcript_path:'secret',cwd:'secret',cookie:'secret',text:'secret',
    authorization:'secret',token_usage:{...tokens,content:'secret'}})
  assert.ok(!JSON.stringify(h).includes('secret'))
  const book=new Ledger()
  book.ingest(hook(false),100)
  book.ingest(h,200)
  const exported=JSON.stringify(book.report())
  assert.doesNotMatch(exported,/secret|private/)
  assert.equal(book.report().calls[0].responseModel,null)
})
test('reject absent IDs, attempt zero, unexpected states and unrelated events',()=>{
  for (const fields of [{attempt_number:0},{turn_id:null},{request_id:''},{status:'other'},{kind:'tool'},{hook_event_name:'PostToolUse'}]) {
    assert.equal(hook(true,fields),null)
  }
})
test('snake_case and camelCase usage agree, missing values remain unknown',()=>{
  assert.deepEqual(usage(tokens),usage({inputTokens:13,cachedInputTokens:4,outputTokens:7,reasoningOutputTokens:2,totalTokens:20}))
  assert.equal(usage(tokens).output,7)
  assert.equal(usage({inputTokens:0,outputTokens:0}).output,0)
  assert.equal(usage({inputTokens:3}),null)
  assert.equal(usage({inputTokens:3,outputTokens:-1}),null)
})
test('parallel attempts complete in reverse order and reconcile by response ID',()=>{
  const l=new Ledger(), b={request_id:'q2',response_id:'r2'}
  l.ingest(hook(false),10)
  l.ingest(hook(false,b),20)
  l.observeUsage(raw.thread_id,raw.turn_id,'r2',tokens)
  l.ingest(hook(true,b),30)
  assert.equal(l.report().linkedMultiple,false)
  l.ingest(hook(true),40)
  l.observeUsage(raw.thread_id,raw.turn_id,'rid-private',tokens)
  const r=l.report()
  assert.equal(r.linkedMultiple,true)
  assert.deepEqual(r.calls.map(c=>c.usageMatch),[true,true])
  assert.ok(r.calls[0].end>r.calls[1].end)
})
test('retry of the same request does not prove multiple generations',()=>{
  const l=new Ledger()
  l.ingest(hook(false),1)
  l.ingest(hook(true,{status:'failed',response_id:null,token_usage:null}),2)
  l.ingest(hook(false,{attempt_number:2}),3)
  l.ingest(hook(true,{attempt_number:2}),4)
  const r=l.report()
  assert.deepEqual(r.calls.map(c=>[c.request,c.attempt,c.status]),[['Q1',1,'failed'],['Q1',2,'completed']])
  assert.equal(r.linkedMultiple,false)
})
test('same turn ID in two chats is isolated',()=>{
  const l=new Ledger()
  for(const n of ['a','b']){
    const extra={thread_id:n,request_id:n,response_id:n}
    l.ingest(hook(false,extra),1)
    l.ingest(hook(true,extra),2)
  }
  assert.equal(l.report().linkedMultiple,false)
  assert.notEqual(l.report().calls[0].turn,l.report().calls[1].turn)
})
test('duplicates do not copy token counts',()=>{
  const l=new Ledger()
  for(const q of ['a','b']){
    l.ingest(hook(false,{request_id:q}),1)
    l.ingest(hook(true,{request_id:q}),2)
  }
  const r=l.report()
  assert.ok(r.issues.includes('duplicate-response'))
  assert.equal(r.calls[1].usage,null)
  assert.equal(r.linkedMultiple,false)
})
test('missing, late and duplicated events cannot pass',()=>{
  for(const [sequence,issue] of [[[false],'missing-end'],[[true],'end-without-start'],[[true,false],'late-start'],
    [[false,false,true],'duplicate-start'],[[false,true,true],'duplicate-end']]){
    const l=new Ledger()
    sequence.forEach((end,i)=>l.ingest(hook(end),i+1))
    assert.ok(l.report().issues.includes(issue))
    assert.equal(l.report().linkedMultiple,false)
  }
})
test('a conflicting usage record or another turn cannot confirm a response',()=>{
  const l=new Ledger()
  l.ingest(hook(false),1)
  l.ingest(hook(true),2)
  l.observeUsage(raw.thread_id,'other-turn','rid-private',tokens)
  assert.equal(l.report().calls[0].usageMatch,false)
  l.observeUsage(raw.thread_id,raw.turn_id,'rid-private',tokens)
  assert.ok(l.report().issues.includes('conflicting-usage'))
})
test('CONNECT destination is exact and port-limited',()=>{
  assert.equal(allowed('chatgpt.com:443'),true)
  for(const site of ['127.0.0.1:443','chatgpt.com:80','chatgpt.com:443/','chatgpt.com.example:443','chatgpt.com@localhost:443']) {
    assert.equal(allowed(site),false)
  }
})
trialTest('observed Codex cancellation can finish after its turn, without carrying over prior usage',()=>{
  const live=fixture('codex'), result=assessCodex(live)
  assert.equal(result.paired,true)
  assert.equal(result.valuesAgree,true)
  assert.deepEqual(result.calls.map(c=>c.tps),[8.5,2.8,null])
  assert.deepEqual(live.turns[1].usageUpdates[0],live.turns[0].usageUpdates.at(-1))
  assert.equal(result.calls.at(-1).usage,null)
  assert.ok(result.calls.at(-1).end>live.turns.at(-1).end)
  assert.equal(result.bidirectional,25)
})
trialTest('desktop usage-only evidence cannot satisfy a call-start check',()=>{
  const r=fixture('desktop')
  const finished=r.turns.filter(t=>t.ends===1)
  assert.equal(finished.length,8)
  assert.equal(finished.reduce((s,t)=>s+t.uniqueResponses,0),98)
  assert.ok(finished.every(t=>t.starts===1&&t.sumMatchesTurn&&t.usageRecords===t.uniqueResponses))
  assert.ok(r.newResponseIds>0)
})
trialTest('observed ChatGPT activity, including manual stop, does not establish a call',()=>{
  const result=assessChat(fixture('chatgpt'))
  assert.deepEqual(result.rows.map(c=>c.active),[4,6,4])
  assert.equal(result.rows.at(-1).status,'completed')
  assert.ok(result.rows.every(r=>r.linkedCount===0 && r.liveTurns===0))
  assert.deepEqual(decide(assessCodex(fixture('codex')),result),{mayContinue:false,blockers:['chatgpt']})
})
trialTest('simulated complete paired metadata clears the rule, repeated response does not',()=>{
  const chat=fixture('chatgpt')
  for(const row of chat.cases){
    const cancelled=row.scenario==='user-stopped'
    row.calls=(cancelled?[1]:[1,2]).map(n=>({observedLive:true,turn:row.id,request:'Q'+n,attempt:1,
      response:cancelled?null:'R'+n,start:row.history.turnStart,end:row.history.turnEnd,status:cancelled?'cancelled':'completed'}))
  }
  assert.equal(assessChat(chat).paired,true)
  for(const row of chat.cases) if(row.calls.length>1) row.calls[1].response='R1'
  assert.equal(assessChat(chat).paired,false)
})
trialTest('dynamic-only control has turn data but no proof of call boundaries',()=>{
  const control=fixture('control')
  assert.ok(control.isolatedDynamicTools)
  assert.ok(control.notifications['thread/tokenUsage/updated']>0)
  assert.equal(control.calls.length,0)
  assert.equal(assessCodex(control).paired,false)
})
reportTest('the offline report agrees with observed UTC times, durations and token counts',()=>{
  const html=readFileSync(new URL('../report.html',import.meta.url),'utf8')
  const expected=s=>new Date(Date.parse(s)+9*3600000).toISOString().slice(11,23)
  const parts=[...html.matchAll(/<tbody>([\s\S]*?)<\/tbody>/g)].map(body=>
    [...body[1].matchAll(/<tr>(.*?)<\/tr>/g)].map(row=>row[1].replaceAll(/<\/td>/g,'|').replaceAll(/<[^>]+>/g,'').split('|')))
  const chat=assessChat(fixture('chatgpt'))
  const codex=assessCodex(fixture('codex'))
  assert.equal(parts.length,2)
  assert.equal(parts[0].length,chat.rows.length)
  assert.equal(parts[1].length,codex.calls.length)
  for(const [i,r] of chat.rows.entries()) {
    assert.deepEqual(parts[0][i].slice(1,5),[expected(r.start),expected(r.end),r.active+' / '+r.observations,r.status])
  }
  for(const [i,c] of codex.calls.entries()) {
    assert.deepEqual(parts[1][i].slice(1,8),[expected(c.start),expected(c.end),(c.ms/1000).toFixed(3),
      ...['input','cachedInput','output'].map(k=>c.usage?.[k]?.toLocaleString('en-US')??'—'),c.tps?.toFixed(1)??'—'])
  }
})
trialTest('saved evidence has no message values, raw IDs, cookies or credential fields',()=>{
  for(const key of ['chatgpt','desktop','control','codex','desktop-proxy']) {
    const saved=JSON.stringify(fixture(key))
    assert.doesNotMatch(saved,/"(?:authorization|cookie|headers|cwd|preview|content|text|title|threadId|turn_id|response_id|request_id|transcript_path)":/i)
    assert.doesNotMatch(saved,/[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-|resp_[a-z0-9]{6,}|bearer\s+|[a-z]:\\\\/i)
  }
})
