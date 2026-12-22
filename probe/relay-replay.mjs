import {readFileSync} from 'node:fs'
import {assessCodex} from './assess.mjs'
import {confirmed} from './secure-check.mjs'
import {summarize} from './proxy-metrics.mjs'

export function codexMetrics(run) {
  const result=assessCodex(run)
  const markers=run.proxy.marks
  const mark=(at,event)=>{
    const found=markers.filter(m=>m.at===at&&m.event===event)
    if(found.length!==1) throw new Error('missing-or-ambiguous-mark')
    return found[0]
  }
  const attempts=result.calls.map(c=>{
    const a=mark(c.start,'PreModelRequest'), b=mark(c.end,'PostModelRequest')
    const sent=b.sent-a.sent,received=b.received-a.received
    if (![sent,received].every(x=>Number.isSafeInteger(x)&&x>=0)) throw new Error('invalid-counters')
    return {...c,sent,received}
  })
  return {paired:result.paired,agree:result.valuesAgree,tunnels:result.bidirectional,
    requests:new Set(attempts.map(a=>a.request)).size,attempts,
    responseModels:attempts.filter(c=>c.status==='completed'&&c.responseModel).length}
}

export function desktopMetrics(doc) {
  const entries=doc.entries.filter(e=>confirmed(e,'ChatGPT'))
  const windows=doc.turns.map(t=>{
    if(t.start<doc.begin||t.end>doc.end)throw new Error('turn-outside-observation')
    const w=summarize(entries,t.start,t.end)
    const closed=entries.filter(e=>e.closed>=t.start&&e.closed<t.end).length
    return {trial:t.trial,appStatus:t.appStatus,closed,...w}
  })
  const between=doc.between?summarize(entries,doc.between.start,doc.between.end):null
  const reused=windows.length<2?[]:windows[0].rows.filter(r=>windows.every(w=>
    w.rows.some(x=>x.id===r.id&&x.preexisting&&x.held))).map(r=>r.id)
  const observations=doc.observations.reduce((sum,it)=>sum+it.count,0)
  const active=doc.observations.filter(it=>it.state==='active').reduce((sum,it)=>sum+it.count,0)
  return {tunnels:entries.length,windows,between,reused,observations,active}
}

if (import.meta.main) {
  const read=filename=>JSON.parse(readFileSync(new URL('../evidence/'+filename,import.meta.url),'utf8'))
  const g=desktopMetrics(read('https-chatgpt.json'))
  const clock=t=>new Date(t).toISOString().slice(11,23)
  for(const scheme of ['http','https']) {
    const c=codexMetrics(read(scheme+'-codex.json').run)
    console.log('Codex · %s · UTC · 소유자 확인 연결 %d개 · 요청 %d개 · 시도 %d건',scheme.toUpperCase(),c.tunnels,c.requests,c.attempts.length)
    console.table(c.attempts.map(a=>({request:a.request,attempt:a.attempt,status:a.status,
      requested:a.requestedModel,returned:a.responseModel,start:clock(a.start),end:clock(a.end),
      input:a.usage?.input??null,output:a.usage?.output??null,tps:a.tps,sent:a.sent,received:a.received})))
  }
  console.log('ChatGPT · UTC · 소유자 확인 연결 %d개 · 앱 조회 %d회 · 진행 중 %d회',g.tunnels,g.observations,g.active)
  console.table([...g.windows,...(g.between?[g.between]:[])].sort((a,b)=>a.from-b.from).map(w=>({trial:w.trial??'between',
    start:clock(w.from),end:clock(w.to),ms:w.ms,wholeSeconds:w.wholeSeconds,opens:w.opens,
    active:w.rows.length,sent:w.sent,received:w.received})))
  console.log('전송량은 확인된 연결에서 집계한 송수신 바이트입니다. 모델별 집계에는 호출 이벤트가 필요합니다.')
  console.log('일반 ChatGPT의 호출별 실시간 관측과 양쪽 실제 응답 모델은 미확인입니다.')
}
