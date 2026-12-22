import {spawn} from 'node:child_process'
import {createInterface} from 'node:readline'
import {fileURLToPath} from 'node:url'
import {existsSync} from 'node:fs'
import {join} from 'node:path'
import {safeEnv} from './mitm.mjs'
import {runDesktop} from './desktop-run.mjs'

const script=fileURLToPath(new URL('forward_stats.py',import.meta.url))
const allowed=String.raw`^(?i:chatgpt\.com|(?:www|ws)\.chatgpt\.com|(?:desktop\.)?chat\.openai\.com|api\.openai\.com):443$`
const set=s=>new Set(s.split(/\s+/))
const enums={
  kind:set('open close up upError connect tls clientTlsError serverTlsError guardError denied request headers selection requestUnreadable signal end error wsStart wsEnd frame unreadable capped count'),
  owner:set('desktop native fixture'),group:set('chat ws desktop api fixture other'),
  stream:set('sse ws json other'),codec:set('gzip deflate br zstd identity other'),
  route:set('conversation conversationOther stop resume prepare turn responses codex socket other'),
  role:set('assistant tool user system'),state:set('finished_successfully interrupted cancelled stopped in_progress'),
  signal:set('created progress completed failed cancelled incomplete textDelta streamComplete messageStart messageEnd modelStart modelEnd turnStart turnEnd routing routingHint parsed unparsed parseError decodeError unsupported capped tooDeep metadata status completeFlag endTurn usageField tokenField contentDelta target done callField timingField numericToken switcherSetting switchField packets latest')
}
const models=set('requestedModel model slug defaultSlug responseModel modelName selectedModel actualModel resolvedModel')
const bools=set('post h2 binary target reset rejected')
const ints=set('ms conn channel response request message turn call modelRequest input output total cached reasoning status packets')

export function sanitize(event){
  if(!enums.kind.has(event?.kind)||!Number.isSafeInteger(event.ms))return null
  const accepted={}
  for(const [field,v] of Object.entries(event)){
    if((Object.hasOwn(enums,field)&&enums[field].has(v)) ||
      (ints.has(field)&&Number.isSafeInteger(v)&&v>=0) ||
      (bools.has(field)&&typeof v==='boolean') ||
      (models.has(field)&&typeof v==='string'&&/^(?:auto|default|gpt|chatgpt|codex|o[0-9]|text-|openai-)[a-zA-Z0-9_.:-]{0,80}$/.test(v)))accepted[field]=v
  }
  return accepted
}

export function forwardProxy(exe,{fixture=0,match=process.env.COROXY_TRIAL_MATCH??'',onTrial}={}){
  const entries=[],byPort=new Map()
  const chats=new Set(),verified=new Set()
  const counters={mode:'regular',scopeCheck:!!match,events:[],invalid:0,addonErrors:0,overflow:0}
  let child,lines,errors,port,exited,closing=false
  function identify(matches){
    for(const row of matches){
      const entry=byPort.get(row.key)
      if(entry&&['net','app','native','renderer','utility'].includes(row.role))entry.sampleRole=row.role
    }
  }
  function record(raw){
    const event=sanitize(raw)
    if(!event){counters.invalid++;return}
    if(event.kind==='open'){
      byPort.set(port+'-'+raw.port,event)
      entries.push(event)
      return
    }
    if(counters.events.length>=16000){counters.overflow++;return}
    if(event.kind==='signal')event.received=Date.now()
    counters.events.push(event)
    if(event.kind==='request'&&event.route==='conversation'&&event.post)chats.add(event.channel)
    if(event.kind==='selection'&&event.target&&chats.has(event.channel))verified.add(event.channel)
    if(verified.has(event.channel)&&(event.kind!=='signal'||event.target))onTrial?.(event)
  }
  async function close(){
    closing=true
    if(child?.pid&&child.exitCode==null)child.kill()
    await exited
    lines?.close();errors?.close()
  }
  async function listen(){
    if(process.platform!=='win32'||!exe||!process.env.USERPROFILE||!/^\d{1,16}$/.test(match))throw new Error('invalid-test-settings')
    if(fixture&&(!Number.isInteger(fixture)||fixture<1024||fixture>65535))throw new Error('invalid-fixture-port')
    if(['config.yaml','config.yml'].some(n=>existsSync(join(process.env.USERPROFILE,'.mitmproxy',n))))
      throw new Error('custom-mitmproxy-configuration')
    const env={...safeEnv(),PYTHONDONTWRITEBYTECODE:'1',COROXY_RUNNER:String(process.pid),
      COROXY_TRIAL_MATCH:match,COROXY_FIXTURE:String(fixture)}
    const args=['--mode','regular@127.0.0.1:0','--set','connection_strategy=lazy',
      '--set','ssl_insecure=false','--set','flow_detail=0','--set','store_streamed_bodies=false',
      '--set','termlog_verbosity=error','--allow-hosts',fixture?'^127\\.0\\.0\\.1:'+fixture+'$':allowed,
      '-s',script]
    child=spawn(exe,args,{env,stdio:['ignore','pipe','pipe'],windowsHide:true})
    lines=createInterface({input:child.stdout,crlfDelay:Infinity})
    errors=createInterface({input:child.stderr,crlfDelay:Infinity})
    let problem='startup',timer
    exited=new Promise(resolve=>{
      child.once('exit',()=>{if(!closing)counters.unexpectedExit=true;resolve()})
      child.once('error',()=>{problem='spawn';resolve()})
    })
    function diagnostic(line){
      // Drop error text, URLs, exception arguments and any flow output.
      const type=line.match(/\b(?:PermissionError|FileNotFoundError|ValueError|ModuleNotFoundError|TypeError|AttributeError|ImportError|SyntaxError|KeyError|OSError|RuntimeError|IndexError|NameError)\b/)
      if(type){problem=type[0];counters.addonErrors++;counters.errorType=problem}
    }
    try{
      port=await new Promise((resolve,reject)=>{
        const fail=()=>reject(new Error('forward-'+problem))
        exited.then(fail)
        timer=setTimeout(fail,16000)
        errors.on('line',diagnostic)
        lines.on('line',line=>{
          if(!line.startsWith('COROXY ')){diagnostic(line);return}
          if(line.length>2048){counters.invalid++;return}
          try{
            const o=JSON.parse(line.slice(7))
            if(o.kind==='ready'&&Number.isInteger(o.port)&&o.port>=1024&&o.port<=65535)resolve(o.port)
            else record(o)
          }catch{counters.invalid++}
        })
      })
      return {browser:port,runtime:port,proxyUrl:'http://127.0.0.1:'+port}
    }catch(e){await close();throw e}finally{clearTimeout(timer)}
  }
  return {listen,close,counters,entries,identify}
}

if(import.meta.main){
  const [exe,app,shell,version]=process.argv.slice(2)
  try {
    const onTrial=e=>console.log(JSON.stringify(e))
    console.log(JSON.stringify(await runDesktop(app,shell,version,600,null,null,forwardProxy(exe,{onTrial}))))
  }catch(e){
    console.error(/^[A-Za-z0-9_-]{1,60}$/.test(e.message)?e.message:'probe-failed')
    process.exitCode=1
  }
}
