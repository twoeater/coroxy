import {readFileSync} from 'node:fs'
import {assessCodex} from './assess.mjs'
import {verified,summarize} from './proxy-metrics.mjs'

// Standard text rates per million tokens, in tenths of a dollar.
// Snapshot 2026-12-22 https://developers.openai.com/api/docs/pricing
// Only this exact model has been verified in the current experiment.
export function estimate(call) {
  if(call.status!=='completed'||call.wireUsageMatch===false)return null
  const model=call.responseModel??call.requestedModel
  if(model!=='gpt-6.3-astra')return null
  const {input,cachedInput,cacheWriteInput,output}=call.usage??{}
  if(![input,cachedInput,output].every(n=>Number.isSafeInteger(n)&&n>=0)||
    cachedInput>input||cacheWriteInput!==0)return null
  // A write with no TTL cannot be priced from the available statistics.
  const long=input>272000
  const [fresh,read,out]=long?[160,8,600]:[80,4,400]
  const units=(input-cachedInput)*fresh+cachedInput*read+output*out
  if(!Number.isSafeInteger(units))return null
  return {model,basis:call.responseModel?'response':'requested',tier:'standard',
    context:long?'long':'short',usd:units/1e7}
}

export function replay(run) {
  const result=assessCodex(run)
  const seen=new Set()
  const totals={input:0,cachedInput:0,output:0,usd:0,requestedUsd:0,priced:0,unpriced:0}
  const calls=result.calls.map(c=>{
    const stream=run.proxy.streams.find(s=>s.label===c.stream)
    const ms=stream?.created&&stream.end?Date.parse(stream.end)-Date.parse(stream.created):null
    const textMs=stream?.firstText?Date.parse(stream.firstText)-Date.parse(c.start):null
    if(stream){
      if(!stream.linked||seen.has(stream.label)||!c.response||stream.responseModel!==c.responseModel||
          stream.status!=='completed'||c.status!=='completed') throw new Error('invalid-stream-link')
      seen.add(stream.label)
      if(c.wireUsageMatch&&(!c.wireUsageFields?.includes('input')||!c.wireUsageFields.includes('output')||
        c.wireUsageFields.some(k=>!Number.isSafeInteger(stream.usage?.[k])||stream.usage[k]!==c.usage?.[k])))
        throw new Error('inconsistent-usage')
    }
    const price=result.paired?estimate(c):null
    if (price) {
      for(const k of ['input','cachedInput','output'])totals[k]+=c.usage[k]
      const target=price.basis==='response'?'usd':'requestedUsd'
      totals[target]=Math.round((totals[target]+price.usd)*1e7)/1e7
      totals.priced++
    } else totals.unpriced++
    return {...c,wireMs:ms,firstTextMs:textMs,price}
  })
  if(run.proxy.streams.filter(s=>s.linked).length!==seen.size) throw new Error('unmatched-link')
  return {calls,totals,issues:result.issues,paired:result.paired,
    matched:seen.size,unlinked:run.proxy.streams.length-seen.size}
}

export function desktopEvidence(doc) {
  const {start,end,firstObserved}=doc.turn
  if(!(doc.begin<=start&&end<=doc.end))throw new Error('outside-trial')
  const window=summarize(doc.entries,start,end)
  const windows=doc.gateway.streams.map(s=>{
    const from=Date.parse(s.created),to=Date.parse(s.end)
    if(!Number.isFinite(from)||!Number.isFinite(to)||to<from)return 'unknown'
    return to<start?'before':from>end?'after':'overlap'
  })
  const previous=doc.gateway.streams.map(s=>Date.parse(s.end)).filter(t=>t<start)
  return {window,verified:doc.entries.filter(verified).length,recordLagMs:firstObserved-end,
    before:windows.filter(t=>t==='before').length,overlap:windows.filter(t=>t==='overlap').length,
    unknown:windows.filter(t=>t==='unknown').length,
    priorGapMs:previous.length?start-Math.max(...previous):null,
    // No call attribution without an ID, even when intervals overlap.
    chatLinked:false}
}

if(import.meta.main){
  const doc=JSON.parse(readFileSync(new URL('../evidence/mitm-codex.json',import.meta.url),'utf8'))
  const {calls,totals,matched,unlinked}=replay(doc.run)
  const kst=t=>new Date(Date.parse(t)+9*3600000).toISOString().slice(11,23)
  console.log('Coroxy · mitmproxy '+doc.mitmproxy+' · Codex '+doc.cliVersion+' · KST')
  console.table(calls.map(c=>({request:c.request,attempt:c.attempt,stream:c.stream??null,status:c.status,
    requested:c.requestedModel,reported:c.responseModel,start:kst(c.start),end:kst(c.end),
    input:c.usage?.input??null,cached:c.usage?.cachedInput??null,output:c.usage?.output??null,
    tps:c.tps,usd:c.price?.usd??null,basis:c.price?.basis??null})))
  console.log('응답 ID 일치 %d건 · 미연결 스트림 %d건',matched,unlinked)
  console.log('Standard 가상 비용(USD) · 응답 모델 $%s · 요청 모델 추정 $%s · 미산정 %d건',
    totals.usd.toFixed(6),totals.requestedUsd.toFixed(6),totals.unpriced)
  const desktop=JSON.parse(readFileSync(new URL('../evidence/mitm-desktop.json',import.meta.url),'utf8'))
  const d=desktopEvidence(desktop)
  console.log('일반 ChatGPT · %d ms · 질문 이전 응답 %d건 · 겹친 응답 %d건 · 채팅 연결 미확인',
    d.window.ms,d.before,d.overlap)
}
