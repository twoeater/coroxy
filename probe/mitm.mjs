import {spawn} from 'node:child_process'
import {createInterface} from 'node:readline'
import {randomBytes,createHmac} from 'node:crypto'
import {fileURLToPath} from 'node:url'
import {existsSync} from 'node:fs'
import {join} from 'node:path'
import {connect,getCACertificates} from 'node:tls'
import {once} from 'node:events'
import {timestamp,model} from './events.mjs'

const addon=fileURLToPath(new URL('mitm_stats.py',import.meta.url))
const counters=new Set(['endpoint','catalog','ws','sse','blocked','encoded','non_sse','transport_error','parse_error',
  'oversize','unreadable','missing_id','http_error','client_tls_error','upstream_tls_error'])
const terminal=new Set(['completed','failed','cancelled','incomplete'])
const fields=['input','output','total','cachedInput','cacheWriteInput','reasoningOutput']
const parseUsage=u=>{
  const values=Object.fromEntries(fields.map(k=>[k,Number.isSafeInteger(u?.[k])&&u[k]>=0?u[k]:null]))
  return values.input!=null&&values.output!=null?values:null
}
const cleanModel=m=>model(m)&&/^(?:gpt|chatgpt|codex|o[0-9]|text-)/.test(m)?m:null
const digest=(key,id)=>createHmac('sha256',key).update(id).digest('hex')

// Only an exact response ID binds a wire event to an app-server hook. The
// opaque tags and the random HMAC key are held in memory for a single trial.
export function observations(key,onEvent=()=>{}) {
  const raw=new Map(), hooks=new Map(), conflicts=new Set()
  const stats={mode:'mitmdump-reverse',scope:'local-test-client',events:{},streams:[],invalid:0}
  function record(o) {
    if(counters.has(o?.kind)) {
      stats.events[o.kind]=(stats.events[o.kind]??0)+1
      if (['endpoint','catalog','blocked'].includes(o.kind)&&Number.isSafeInteger(o.ms)) {
        const activity=stats.activity??=[]
        if(activity.length<128) activity.push({ms:o.ms,kind:o.kind})
      }
      if(o.kind==='http_error'&&Number.isInteger(o.code)&&o.code>=100&&o.code<=599) stats.lastStatus=o.code
      return
    }
    if(!['created','first_tool','first_text',...terminal].includes(o?.kind) ||
       typeof o.ref!=='string'||!/^[a-f0-9]{64}$/.test(o.ref)||!['sse','ws'].includes(o.transport)||
       !Number.isSafeInteger(o.ms)||o.ms<1||o.ms>8640000000000000) {stats.invalid++;return}
    if(!raw.has(o.ref)) {
      if(raw.size>=100){stats.invalid++;return}
      const stream={label:'S'+(raw.size+1),transport:o.transport,created:null,createdModel:null,
        firstText:null,firstTool:null,end:null,status:'open',responseModel:null,usage:null,linked:false}
      raw.set(o.ref,stream)
      stats.streams.push(stream)
    }
    const s=raw.get(o.ref)
    const at=timestamp(o.ms)
    if(s.transport!==o.transport||s.end||(o.kind==='created'&&s.created)) {
      conflicts.add(o.ref);stats.invalid++;return
    }
    switch(o.kind) {
      case 'created': s.created=at;s.createdModel=cleanModel(o.model);break
      case 'first_text': s.firstText??=at;break
      case 'first_tool': s.firstTool??=at;break
      default: s.end=at;s.status=o.kind;s.responseModel=cleanModel(o.model);s.usage=parseUsage(o.usage)
    }
    onEvent({at,kind:o.kind,label:s.label,transport:s.transport,model:s.responseModel??s.createdModel})
  }
  function hook(event,label) {
    if(!event.response || event.status!=='completed') return
    const hash=digest(key,event.response)
    if(hooks.has(hash)) conflicts.add(hash)
    hooks.set(hash,{request:label,attempt:event.attempt})
  }
  function bind(report) {
    for (const row of stats.streams)row.linked=false
    for(const [hash,ref] of hooks) {
      const stream=raw.get(hash)
      if(!stream||stream.status!=='completed'||conflicts.has(hash))continue
      const row=report.calls.find(c=>c.request===ref.request&&c.attempt===ref.attempt&&c.status==='completed')
      if(!row)continue
      stream.linked=true
      row.stream=stream.label
      row.responseModel=stream.responseModel
      row.modelComparison=!row.requestedModel||!row.responseModel?'unknown':
        row.requestedModel===row.responseModel?'same':'different'
      if(row.usage&&stream.usage) {
        const comparable=fields.filter(k=>row.usage[k]!=null&&stream.usage[k]!=null)
        row.wireUsageFields=comparable
        row.wireUsageMatch=comparable.every(k=>row.usage[k]===stream.usage[k])
        if(!row.wireUsageMatch)report.issues.push('wire-usage-mismatch')
      }
      row.wireStartBeforeEnd=!!stream.created&&stream.created<stream.end&&
        row.start<=stream.created&&stream.end<=row.end
    }
    return report
  }
  return {stats,record,hook,bind}
}

export function safeEnv() {
  const picked={}
  for(const [k,v] of Object.entries(process.env)) {
    if(/^(?:SystemRoot|windir|SystemDrive|COMSPEC|PATH|PATHEXT|ProgramData|ProgramFiles|USERPROFILE|HOMEDRIVE|HOMEPATH|USERNAME|LOCALAPPDATA|APPDATA|TEMP|TMP|OS|PROCESSOR_ARCHITECTURE)$/i.test(k)) picked[k]=v
  }
  return picked
}

export async function startGateway(exe,{fixturePort=null,onEvent,lifetime=210}={}) {
  if(process.platform!=='win32'||!exe||!process.env.USERPROFILE)throw new Error('Windows-mitmdump-required')
  if(['config.yaml','config.yml'].some(n=>existsSync(join(process.env.USERPROFILE,'.mitmproxy',n))))
    throw new Error('custom-mitmproxy-configuration')
  if(fixturePort!==null&&(!Number.isInteger(fixturePort)||fixturePort<1024||fixturePort>65535))throw new Error('invalid-fixture-port')
  const origin=fixturePort?'http://127.0.0.1:'+fixturePort:'https://chatgpt.com'
  const scope=randomBytes(18).toString('hex'),key=randomBytes(32)
  const collector=observations(key,onEvent)
  const child=spawn(exe,['-q','--mode','reverse:'+origin+'@127.0.0.1:0',
    '--set','connection_strategy=lazy','--set','upstream_cert=false','--set','ssl_insecure=false',
    '--set','flow_detail=0','--set','rawtcp=false','--set','store_streamed_bodies=false','-s',addon],
    {stdio:['ignore','pipe','pipe'],env:{...safeEnv(),COROXY_SCOPE:scope,COROXY_MATCH:key.toString('hex'),
      COROXY_LIFETIME:String(lifetime),PYTHONDONTWRITEBYTECODE:'1'},windowsHide:true})
  const lines=createInterface({input:child.stdout,crlfDelay:Infinity})
  const errors=createInterface({input:child.stderr,crlfDelay:Infinity})
  let problem='startup',stopping=false
  const exited=new Promise(resolve=>{
    child.once('exit',()=>{if(!stopping)collector.stats.unexpectedExit=true;resolve()})
    child.once('error',()=>{problem='spawn';resolve()})
  })
  async function close() {
    stopping=true
    if(child.pid&&child.exitCode==null)child.kill()
    await exited
    lines.close();errors.close()
  }
  let timer
  try{
    const port=await new Promise((resolve,reject)=>{
      const failure=()=>reject(new Error('mitmdump-'+problem))
      exited.then(failure)
      timer=setTimeout(failure,16000)
      errors.on('line',line=>{
        const type=line.match(/\b(?:PermissionError|FileNotFoundError|ValueError|ModuleNotFoundError|TypeError|AttributeError|ImportError|SyntaxError|KeyError|OSError)\b/)
        if(type)problem=type[0]
      })
      lines.on('line',line=>{
        if(!line.startsWith('COROXY ')||line.length>1024)return
        try {
          const obj=JSON.parse(line.slice(7))
          if(obj.kind==='ready'&&Number.isInteger(obj.port)&&obj.port>=1024&&obj.port<=65535)resolve(obj.port)
          else collector.record(obj)
        }catch{collector.stats.invalid++}
      })
    })
    clearTimeout(timer)
    // Check the normal localhost name and system trust before any signed-in
    // client is started. Never disable either side's certificate validation.
    const socket=connect({host:'127.0.0.1',port,servername:'localhost',ca:getCACertificates('system')})
    socket.setTimeout(6000,()=>socket.destroy(new Error('local-tls-timeout')))
    try {
      await once(socket,'secureConnect')
      if(!socket.authorized)throw new Error('localhost-trust')
      collector.stats.localTls=socket.getProtocol()
      socket.setTimeout(600,()=>socket.destroy())
      socket.end()
      await once(socket,'close')
    } catch(e) {
      const code=/^[A-Z_]{3,60}$/.test(e.code)?e.code:'failed'
      throw new Error('localhost-trust-'+code)
    } finally {socket.destroy()}
    const base='https://localhost:'+port+'/probe-'+scope+'/backend-api/codex'
    return {...collector,base,port,close}
  }catch(e){clearTimeout(timer);await close();throw e}
}
