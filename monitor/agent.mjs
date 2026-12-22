import {Stats,directory} from './store.mjs'
import {History} from './history.mjs'
import {Collector,startRelay} from './engine.mjs'
import {join,dirname} from 'node:path'
import {fileURLToPath} from 'node:url'
import {readFileSync,existsSync,renameSync,writeFileSync} from 'node:fs'
import {setTimeout as sleep} from 'node:timers/promises'
import {execFileSync} from 'node:child_process'

const data=join(process.env.LOCALAPPDATA,'Coroxy','Data')
const home=join(process.env.USERPROFILE,'.codex')
const key=directory(data)
const s=new Stats(join(data,'coroxy.sqlite'),key)
const history=new History(s,home)
const collector=new Collector(s)
const path=join(data,'health.json')
let relay
let closing=false,lastBeat=0,lastScan=0,lastCheck=0,config
const writeState=()=>{
  const summary={beat:Date.now(),pid:process.pid,mode:process.argv.includes('--service')?'service':'user'}
  if(relay)summary.regular=relay.pid
  s.health('mode',summary.mode)
  s.health('regular',relay?'ready':'offline')
  s.beat()
  writeFileSync(path+'.new',JSON.stringify(summary))
  renameSync(path+'.new',path)
}
function app(){
  const script=join(dirname(fileURLToPath(import.meta.url)),'verify.ps1')
  const ps=join(process.env.SystemRoot,'System32','WindowsPowerShell','v1.0','powershell.exe')
  // Windows PowerShell must not load incompatible PowerShell 7 security modules.
  const env={...process.env,PSModulePath:join(dirname(ps),'Modules')}
  return JSON.parse(execFileSync(ps,['-NoLogo','-NoProfile','-NonInteractive','-File',script],
    {env,windowsHide:true,timeout:35000,stdio:['ignore','pipe','ignore']}).toString().trim().replace(/^\uFEFF/,''))
}
async function listen(){
  while(!closing){
    try{
      if(!config)throw new Error()
      const worker=await startRelay(config,collector)
      if(closing){await worker.close();return}
      relay=worker
      await worker.exit
    }catch{
      s.health('regularError','failed')
    }finally{relay=null}
    if(!closing)await sleep(5000)
  }
}
async function halt(){
  if(closing)return
  closing=true
  await relay?.close()
  s.health('regular','offline')
  s.health('beat',0);s.close();process.exit(0)
}
process.once('SIGINT',halt);process.once('SIGTERM',halt)
s.health('boot',Date.now());writeState()
try{config=app()}catch{s.health('prerequisites','missing')}
void listen()
while(!closing){
  try{
    const now=Date.now()
    if(now-lastCheck>=60000){s.prune();lastCheck=now;if(!config)try{config=app()}catch{}}
    if(now-lastScan>=900){history.tick();lastScan=now}
    if(now-lastBeat>=800){writeState();lastBeat=now}
    const flag=join(data,'stop-agent')
    if(existsSync(flag)&&readFileSync(flag,'utf8').trim()===String(process.pid)&&!process.argv.includes('--service'))await halt()
  }catch{try{s.health('agentError','collection')}catch{}}
  await sleep(300)
}
