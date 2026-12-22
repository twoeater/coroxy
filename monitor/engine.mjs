import {spawn} from 'node:child_process'
import {createInterface} from 'node:readline'
import {existsSync} from 'node:fs'
import {fileURLToPath} from 'node:url'
import {join} from 'node:path'
import {name,number,title} from './store.mjs'

const addon=fileURLToPath(new URL('relay.py',import.meta.url))
const valid=v=>typeof v==='string'&&/^[a-f0-9]{32}$/.test(v)
const counters=new Set(['gap','denied','tlsClientError','tlsServerError'])
const statuses=new Set(['live','done','error','stopped','lost','partial'])
const modes=e=>({effort_request:e.effort_request,effort_report:e.effort_report,
  tier_request:e.tier_request,tier_report:e.tier_report})
export class Collector{
  constructor(s){this.s=s;this.counts={};this.projects=new Map()}
  count(key){
    this.counts[key]=(this.counts[key]??0)+1
    this.s.health(key,this.counts[key])
  }
  feed(e){
    const s=this.s
    if(counters.has(e?.type)){
      this.count(e.type)
      return
    }
    if(!valid(e?.ref)||!number(e.at)||e.at<s.floor||e.at>s.now()+300000)return
    if(e.type==='chat')this.chat(e)
    if(e.type==='call')this.call(e)
  }
  chat(e){
    const s=this.s,old=s.get(e.ref)
    if(!old&&e.state!=='live')return
    const chat=valid(e.conversation)?e.conversation:old?.chat??s.id('chat-new',e.ref)
    if(valid(e.project))this.projects.set(e.ref,e.project)
    const prev=s.q('SELECT * FROM chats WHERE id=?').get(chat)
    const project=this.projects.get(e.ref)??prev?.groupkey??s.id('default','ChatGPT')
    const alias=old&&old.chat!==chat?s.q('SELECT label FROM chats WHERE id=?').get(old.chat)?.label:null
    s.chat(chat,'ChatGPT',project===s.id('default','ChatGPT')?'일반 채팅':'프로젝트 '+project.slice(0,6),
      project,title(e.label)??alias)
    const state=statuses.has(e.state)?e.state:old?.state
    s.put({id:e.ref,kind:'turn',chat,state,...modes(e),start:old?.start??e.at,
      finish:state==='live'?null:old?.finish??e.at,first:e.first&&!old?.first?e.at:null,
      requested:name(e.requested),actual:name(e.actual),heading:title(e.heading),wire:1,routed:e.routed?1:null})
    if(state!=='live')this.projects.delete(e.ref)
    if(e.state==='live')this.count('chatCount')
    s.health('chatLast',e.at)
  }
  call(e){
    const s=this.s,old=s.get(e.ref)
    if(!old&&!e.state)return
    if(!old?.chat){
      const loose=s.id('default','unbound')
      s.chat(loose,'Codex','연결 대기',loose,'세션 미확인 호출')
    }
    const state=statuses.has(e.state)?e.state:old?.state
    const row={id:e.ref,kind:'call',chat:old?.chat??s.id('default','unbound'),wire:1,...modes(e),
      requested:name(e.requested)??old?.requested,actual:name(e.actual),
      first:e.first&&!old?.first?e.at:null}
    if(e.state==='live'){row.start=old?.start??e.at;if(!old?.wire)this.count('callCount')}
    if(state!=='live'&&e.state)row.finish=e.at
    if(e.state)row.state=old?.state==='done'&&e.state==='lost'?'done':state
    for(const k of ['inp','out','cache','writes','reason'])row[k]=number(e[k])
    s.put(row)
    s.health('callLast',e.at)
  }
}

function environment(){
  return Object.fromEntries(Object.entries(process.env).filter(([k])=>/^(SystemRoot|windir|SystemDrive|COMSPEC|PATH|PATHEXT|ProgramData|ProgramFiles|USERPROFILE|HOMEDRIVE|HOMEPATH|USERNAME|LOCALAPPDATA|APPDATA|TEMP|TMP|OS|PROCESSOR_ARCHITECTURE)$/i.test(k)))
}
export async function startRelay(config,collector,fixture=0){
  if(process.platform!=='win32')throw new Error('platform')
  if(fixture&&(!Number.isInteger(fixture)||fixture<1024||fixture>65535))throw new Error('fixture')
  const home=join(process.env.USERPROFILE,'.mitmproxy')
  if(['config.yaml','config.yml'].some(n=>existsSync(join(home,n)))||!existsSync(join(home,'mitmproxy-ca-cert.pem')))throw new Error('configuration')
  const port=fixture?0:18765
  const env={...environment(),COROXY_KEY:collector.s.key.toString('hex'),
    COROXY_RUNNER:String(process.pid),COROXY_LISTEN:String(port),COROXY_SID:config.sid,
    COROXY_EXE:config.exe,COROXY_CLI:config.cli,COROXY_FIXTURE:fixture?String(fixture):'',PYTHONDONTWRITEBYTECODE:'1'}
  const args=['--mode','regular@127.0.0.1:'+port,
    '--set','connection_strategy=lazy','--set','ssl_insecure=false','--set','flow_detail=0',
    '--set','store_streamed_bodies=false','--set','termlog_verbosity=error','-s',addon]
  args.push('--allow-hosts',fixture?'^127\\.0\\.0\\.1:'+fixture+'$':'^(?i:chatgpt\\.com|www\\.chatgpt\\.com|chat\\.openai\\.com):443$')
  const child=spawn(config.mitm,args,{env,windowsHide:true,stdio:['ignore','pipe','pipe']})
  const lines=createInterface({input:child.stdout,crlfDelay:Infinity})
  const errors=createInterface({input:child.stderr,crlfDelay:Infinity})
  let problem='startup',timer,up=false
  const exit=new Promise(res=>{child.once('exit',res);child.once('error',()=>res(-1))})
  const error=line=>{
    const type=line.match(/\b(ImportError|AttributeError|ModuleNotFoundError|NameError|TypeError|SyntaxError|ValueError|PermissionError|KeyError|OSError|RuntimeError|IndexError)\b/)
    if(type){problem=type[0];if(up)collector.count('addonErrors')}
  }
  async function close(){if(child.pid&&child.exitCode===null)child.kill();await exit;lines.close();errors.close()}
  try{
    const bound=await new Promise((resolve,reject)=>{
      const fail=()=>reject(new Error(problem))
      timer=setTimeout(fail,15000);exit.then(fail)
      errors.on('line',error)
      lines.on('line',line=>{
        if(!line.startsWith('COROXY ')){error(line);return}
        if(line.length>2048)return
        try{
          const e=JSON.parse(line.slice(7))
          if(e.type==='ready'&&Number.isInteger(e.port)&&(e.port===port||fixture)&&e.port>1023&&e.port<=65535){up=true;resolve(e.port)}
          else collector.feed(e)
        }catch{collector.count('malformed')}
      })
    })
    return {port:bound,exit,close,pid:child.pid}
  }catch(e){await close();throw e}finally{clearTimeout(timer)}
}
