import {spawn} from 'node:child_process'
import {createInterface} from 'node:readline'
import {fileURLToPath} from 'node:url'
import {createHash} from 'node:crypto'
import {readFileSync} from 'node:fs'

const quote = JSON.stringify
const names = ['PreModelRequest','PostModelRequest']
const reviewed = {
  'hook.mjs':'10e4ec646ac0e19f0932cde3648246855675fa5bd0075c90bd79278aab80ee66',
  'events.mjs':'7279fea3f1121170c8e27ef07b44903e3041456dfe32352ae171d9427ece4170'
}
export function checkHooks(hooks, command, expected) {
  for (const [name,digest] of Object.entries(reviewed)) {
    const code = readFileSync(new URL(name,import.meta.url),'utf8').replaceAll('\r\n','\n')
    if (createHash('sha256').update(code).digest('hex') !== digest) throw new Error('unreviewed-code')
  }
  if (hooks.length !== 2) throw new Error('unexpected-hook-set')
  const entries = names.map(name=>{
    const h = hooks.find(x=>x.eventName === name[0].toLowerCase()+name.slice(1))
    if (!h || h.source !== 'sessionFlags' || h.handlerType !== 'command' || h.async !== false ||
        h.command !== command || h.matcher != null || h.timeoutSec !== 5 || h.trustStatus !== expected ||
        !h.enabled || !/^sha256:[a-fA-F0-9]{64}$/.test(h.currentHash)) throw new Error('unverified-'+name+'-'+expected)
    return quote(h.key)+'={trusted_hash='+quote(h.currentHash)+'}'
  })
  return ['hooks.state={'+entries.join(',')+'}']
}
export function makeConfig(key) {
  if (!/^[a-f0-9]{32}$/.test(key) || process.platform !== 'win32') throw new Error('windows-key')
  const exe = process.execPath
  const script = fileURLToPath(new URL('hook.mjs', import.meta.url))
  if ([exe,script].some(x=>!/^([a-zA-Z]:\\)[\p{L}\d ._()\\-]+$/u.test(x))) throw new Error('unsupported-path')
  // Codex on Windows invokes command hooks via the configured shell.
  const command = '"' + exe + '" "' + script + '" ' + key
  const overrides = names.map(name => 'hooks.'+name+'=[{hooks=[{type="command",command='+quote(command)+',timeout=5}]}]')
  return {command,overrides}
}

export class Server {
  #child
  get pid() { return this.#child.pid }
  #id = 0
  #pending = new Map()
  onNote = () => {}
  onRequest = () => ({success:false, contentItems:[]})
  constructor(exe,overrides,extraEnv={}) {
    const args = ['app-server','--stdio', ...overrides.flatMap(v=>['-c',v])]
    this.#child = spawn(exe,args,{windowsHide:true,stdio:['pipe','pipe','ignore'],env:{...process.env,...extraEnv}})
    this.#child.stdin.on('error',()=>{})
    this.#child.on('error',()=>this.#fail())
    this.#child.once('exit',()=>this.#fail())
    const rl = createInterface({input:this.#child.stdout,crlfDelay:Infinity})
    rl.on('line',line=>{
      let msg
      try { msg = JSON.parse(line) } catch { return }
      if (msg.method) {
        if (msg.id != null) {
          const result = this.onRequest(msg.method, msg.params)
          this.send(result ? {id:msg.id,result} : {id:msg.id,error:{code:-32601,message:'unsupported'}})
        } else this.onNote(msg.method,msg.params)
        return
      }
      const p = this.#pending.get(msg.id)
      if (!p) return
      this.#pending.delete(msg.id)
      clearTimeout(p.timer)
      if (msg.error) {
        const hint = String(msg.error.message).match(/\b(?:isolatedDynamicTools|isolated_dynamic_tools|approvalPolicy|threadSource|approval_policy|sandbox|baseInstructions|developerInstructions|config|ephemeral|dynamicTools|experimental|serviceName|read-only|unsupported|environments|requires|requires?d|incompatible|disabled|invalid|only|cannot|allowed|unavailable|enabled|permissions|empty|tools|none|policy|model|login|initialization)\b/gi) ?? []
        p.reject(new Error(p.method + ':rpc-' + Number(msg.error.code)+ (hint.length ? ':'+hint.slice(0,5).join('-') : '')))
      }
      else p.resolve(msg.result)
    })
  }
  #fail() {
    for (const p of this.#pending.values()) {
      clearTimeout(p.timer)
      p.reject(new Error(p.method+':exited'))
    }
    this.#pending.clear()
  }
  send(obj) { this.#child.stdin.write(JSON.stringify(obj)+'\n') }
  request(method,params) {
    const id = ++this.#id
    return new Promise((resolve,reject)=>{
      const timer = setTimeout(()=>{
        this.#pending.delete(id)
        reject(new Error(method+':timeout'))
      },30000)
      this.#pending.set(id,{resolve,reject,method,timer})
      this.send({id,method,params})
    })
  }
  async init() {
    await this.request('initialize',{clientInfo:{name:'coroxy_probe',title:'Coroxy Probe',version:'0.1.0'},capabilities:{experimentalApi:true}})
    this.send({method:'initialized'})
  }
  async hooks() {
    const list = await this.request('hooks/list',{cwds:[process.cwd()]})
    return list.data.flatMap(d=>d.hooks)
  }
  async close() {
    if (this.#child.exitCode != null || !this.#child.pid) return
    await new Promise(resolve=>{
      const timer = setTimeout(()=>this.#child.kill(),4000)
      this.#child.once('exit',()=>{clearTimeout(timer);resolve()})
      this.#child.stdin.end()
    })
  }
}
