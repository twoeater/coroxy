import {readFileSync} from 'node:fs'
import {sanitize} from './forward-desktop.mjs'

const called=new Set(['created','completed','failed','cancelled','incomplete','modelStart','modelEnd'])
const gaps=new Set(['unsupported','parseError','decodeError','unparsed','tooDeep','capped'])
const tokens=['input','output','cached','total','reasoning']
const first=(events,k)=>events.find(x=>x.signal===k)
const unique=arr=>[...new Set(arr.filter(v=>v!=null))]
const peak=(arr,key)=>arr.length?Math.max(...arr.map(s=>s[key])):null

// Select only the tagged ordinary chat. No payloads, per-session check values,
// original identifiers, file paths, local addresses or unrelated flows survive.
export function evidence(run){
  const {events,invalid,addonErrors,overflow,mode,scopeCheck,unexpectedExit}=run.proxy
  if(mode!=='regular'||!scopeCheck||run.phase!=='app-exited'||!run.end||unexpectedExit)
    throw new Error('unverified-test-state')
  const count=(name,cond=()=>true)=>events.filter(e=>e.kind===name&&cond(e)).length
  const tagged=events.filter(e=>e.kind==='request'&&e.route==='conversation'&&e.post&&
    events.some(v=>v.kind==='selection'&&v.target===true&&v.channel===e.channel))
  const exchanges=tagged.map(request=>{
    const owner=run.entries.find(e=>e.conn===request.conn)
    const stream=events.filter(e=>e.channel===request.channel).map(e=>{
      const s=sanitize(e)
      if(!s)throw new Error('unrecognized-event')
      if(Number.isSafeInteger(e.received))s.received=e.received
      return s
    })
    return {process:owner?.owner,windowsSample:owner?.sampleRole??null,stream}
  })
  const extra=events.filter(e=>e.kind==='signal'&&e.target&&
    !tagged.some(r=>r.channel===e.channel)).map(sanitize)
  return {version:run.version,begin:run.begin,appStarted:run.appStarted,end:run.end,
    mode,nodeEnvProxy:!!run.nodeEnvProxy,scopeCheck,invalid,addonErrors,overflow,
    transport:{accepted:run.entries.length,denied:count('denied'),connect:count('connect'),
      tunnelOther:count('connect',e=>e.group==='other'),tls:count('tls'),tlsFailed:count('clientTlsError'),
      tlsFailedInChat:count('clientTlsError',e=>tagged.some(t=>t.conn===e.conn)),
      serverTlsFailed:count('serverTlsError'),requests:count('request'),headers:count('headers'),
      sse:count('headers',e=>e.stream==='sse'),ws:count('wsStart'),frames:count('frame'),
      wsBinary:count('frame',e=>e.binary),taggedWs:count('signal',e=>e.stream==='ws'&&e.target),
      unboundUsage:events.filter(e=>e.stream==='ws'&&e.signal==='usageField'&&!e.target).map(e=>e.ms),
      unboundNumericUsage:count('signal',e=>e.stream==='ws'&&!e.target&&tokens.some(k=>e[k]!=null)),
      samples:run.ownershipChecks,sampleErrors:run.ownerErrors,peakDirect:peak(run.network,'direct'),
      samplesDirect:run.network.filter(s=>s.direct>0).length,peakUdpSockets:peak(run.network,'udp')},
    samples:run.network.map(({at,direct,direct443,proxied,udp,directNode})=>({at,direct,direct443,proxied,udp,directNode})),
    exchanges,extra}
}

export function assess(exchange,samples=[]){
  const events=exchange.stream
  const req=events.find(e=>e.kind==='request')
  const choice=events.find(e=>e.kind==='selection')
  const headers=events.find(e=>e.kind==='headers')
  const target=first(events,'target')
  if(!req||!req.post||req.route!=='conversation'||!choice?.target||!target?.target||
    headers?.status!==200||headers?.stream!=='sse'||events.some(e=>e.channel!==req.channel)||
    exchange.process!=='desktop')throw new Error('missing-chat-binding')
  const signals=events.filter(e=>e.kind==='signal'&&e.target)
  const done=first(signals,'done')
  const terminal=events.find(e=>e.kind==='error'||e.kind==='end')
  const stop=done??terminal
  if(!stop||stop.ms<headers.ms||headers.ms<req.ms)throw new Error('incomplete-exchange')
  const models=signals.filter(e=>e.role==='assistant'&&e.slug)
  const during=models.filter(e=>e.ms>=req.ms&&e.ms<stop.ms&&e.received<stop.ms)
  const candidates=signals.filter(e=>called.has(e.signal))
  const paired=[]
  for(const start of candidates.filter(e=>e.signal==='created'&&e.response)){
    const pair=candidates.filter(e=>e.signal==='completed'&&e.response===start.response)
    if(pair.length===1&&start.received<pair[0].ms&&start.ms<=pair[0].ms&&
      pair[0].ms<=stop.ms&&pair[0].responseModel&&
      Number.isSafeInteger(pair[0].input)&&Number.isSafeInteger(pair[0].output)&&
      candidates.filter(e=>e.signal==='created'&&e.response===start.response).length===1)
        paired.push(start.response)
  }
  const inWindow=samples.filter(s=>s.at>=req.ms&&s.at<=stop.ms)
  return {
    requested:choice.requestedModel??null,assistantSlugs:unique(models.map(e=>e.slug)),
    firstModel:during[0]?.ms??null,modelWhileStreaming:during.length>0,
    request:req.ms,headers:headers.ms,firstContent:first(signals,'contentDelta')?.ms??null,
    endTurn:first(signals,'endTurn')?.ms??null,streamComplete:first(signals,'streamComplete')?.ms??null,
    done:done?.ms??null,transportEnd:terminal?.ms??null,transportKind:terminal?.kind??null,
    elapsed:stop.ms-req.ms,until:done?'[DONE]':terminal.kind,
    requestLabels:unique(signals.map(e=>e.request)).length,turnLabels:unique(signals.map(e=>e.turn)).length,
    messages:unique(signals.filter(e=>e.role==='assistant').map(e=>e.message)).length,
    explicitRouting:signals.some(e=>e.signal==='routing'),responseLabels:unique(signals.map(e=>e.response)).length,
    lifecycleEvents:candidates.length,paired:paired.length,usageObjects:signals.filter(e=>e.signal==='usageField').length,
    numericTokens:signals.filter(e=>tokens.some(k=>e[k]!=null)||e.signal==='numericToken').length,
    packets:events.find(e=>e.kind==='count')?.packets??null,
    parseGaps:events.filter(e=>gaps.has(e.signal)||gaps.has(e.kind)).length,
    peakDirect:peak(inWindow,'direct'),samples:inWindow.length}
}

if(import.meta.main){
  const doc=JSON.parse(readFileSync(new URL('../evidence/mitm-forward.json',import.meta.url),'utf8'))
  const time=ms=>ms?new Date(ms+32400000).toISOString().slice(11,23):'—'
  const rows=[]
  for(const run of doc.runs)for(const trial of run.exchanges){
    const a=assess(trial,run.samples)
    rows.push({trial:trial.action,start:time(a.request),requested:a.requested,slug:a.assistantSlugs.join(','),
      seen:time(a.firstModel),until:a.until,end:time(a.done??a.transportEnd),
      ms:a.elapsed,direct:a.peakDirect,tokenSignals:a.numericTokens,callPairs:a.paired,parseGaps:a.parseGaps})
  }
  console.log('일반 ChatGPT · 정방향 mitmproxy · KST · 시간은 클라이언트 요청과 스트림 기준')
  console.table(rows)
  console.log('callPairs는 응답 ID, 모델, 사용량, 시작과 완료가 모두 연결된 건수입니다.')
}
