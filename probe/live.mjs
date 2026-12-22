import {randomBytes} from 'node:crypto'
import {createServer} from 'node:net'
import {setTimeout as delay} from 'node:timers/promises'
import {Server,makeConfig,checkHooks} from './server.mjs'
import {startCheck} from './connect-check.mjs'
import {startMeasuredCheck} from './secure-check.mjs'
import {startGateway} from './mitm.mjs'
import {estimate} from './mitm-replay.mjs'
import {assessCodex} from './assess.mjs'
import {Ledger,model,timestamp,usage,projectHook} from './events.mjs'

export async function runLive(cli,{test=false,isolated=false,tls=null,shell=null,plain=false,mitmdump=null}={}) {
  const ordinals=new Map()
  const ledger = new Ledger()
  const key = randomBytes(16).toString('hex')
  const config = makeConfig(key)
  const info = {source:'bundled-app-server',ephemeral:true,isolatedDynamicTools:isolated,proxy:'not-tested',turns:[],routes:[],notifications:{}}
  let thread, active, server, tunnel
  const log = (at,msg) => process.stderr.write(timestamp(at)+' '+msg+'\n')
  function stopTrial() {
    const current = active
    if (!current?.cancel || !current.id || current.done || current.row.interruptAt) return
    current.row.interruptAt = timestamp(Date.now())
    server.request('turn/interrupt',{threadId:thread,turnId:current.id}).catch(()=>{current.row.interruptError = true})
  }

  function receive(data) {
    const event = projectHook({
      hook_event_name:data.event,kind:data.kind,thread_id:data.thread,turn_id:data.turn,
      request_id:data.request,attempt_number:data.attempt,model:data.requestedModel,
      status:data.status,response_id:data.response,
      token_usage:Object.fromEntries(Object.entries(data.usage ?? {}).map(([name,v])=>[name+'Tokens',v]))
    })
    if (!event || event.thread !== thread) return
    const at=Date.now()
    ledger.ingest(event,at)
    tunnel?.mark?.(timestamp(at),event.event)
    const label=JSON.stringify([event.thread,event.turn,event.request])
    if (!ordinals.has(label)) ordinals.set(label,'Q'+(ordinals.size+1))
    tunnel?.hook?.(event,ordinals.get(label))
    const counts=event.usage
    log(at,[event.event,ordinals.get(label),'attempt='+event.attempt,'requested='+(event.requestedModel??'?'),
      event.status??'open',...(counts?['in='+counts.input,'out='+counts.output,'total='+(counts.total??'?')]:[])].join(' '))
    if(mitmdump&&event.status==='completed') {
      const current=tunnel.bind(ledger.report())
      const call=current.calls.find(c=>c.request===ordinals.get(label)&&c.attempt===event.attempt)
      if(call?.wireUsageMatch&&call.start&&call.end) {
        const interval=Date.parse(call.end)-Date.parse(call.start)
        const price=estimate(call)
        log(at,[call.request,'linked='+call.stream,'reported='+(call.responseModel??'?'),
          'comparison='+call.modelComparison,'avgTPS='+(interval>0?(1000*call.usage.output/interval).toFixed(1):'?'),
          'estimatedUSD='+(price?price.usd.toFixed(6):'?'),'basis='+(price?.basis??'?')].join(' '))
      }
    }
    if (active?.cancel && active.id === event.turn && !event.status) {
      // Wait until after the pre-hook returns before interrupting the isolated turn.
      const current = active
      setTimeout(()=>{if (active === current) stopTrial()},750).unref()
    }
  }

  const inbox = createServer(socket=>{
    let data = ''
    socket.setEncoding('utf8')
    socket.setTimeout(2500,()=>socket.destroy())
    socket.on('error',()=>socket.destroy())
    socket.on('data',part=>{
      if (data.length+part.length>8192) {socket.destroy();return}
      data+=part
      if (!data.includes('\n')) return
      try { receive(JSON.parse(data)) } catch { info.transportError = true }
      socket.end()
    })
  })

  function notification(method,p) {
    if (['turn/started','turn/completed','thread/tokenUsage/updated','model/rerouted','hook/started','hook/completed','rawResponse/completed','error','item/started','item/completed'].includes(method)) {
      info.notifications[method] = (info.notifications[method] ?? 0)+1
    }
    if (p?.threadId !== thread || !active) return
    const row = active.row
    if (method === 'turn/started') {
      active.id = p.turn.id
      row.start = timestamp(Date.now())
    }
    if (p.turnId && active.id && p.turnId !== active.id) return
    if (method === 'rawResponse/completed') ledger.observeUsage(thread,p.turnId,p.responseId,p.usage)
    if (method === 'model/rerouted') info.routes.push({turn:info.turns.length,from:model(p.fromModel),to:model(p.toModel)})
    if (method === 'thread/tokenUsage/updated') {
      const last = usage(p.tokenUsage?.last)
      if (last) row.usageUpdates.push(last)
    }
    if (method === 'hook/completed' && ['preModelRequest','postModelRequest'].includes(p.run?.eventName)) {
      row.hookRuns.push([p.run.eventName, ['completed','failed','blocked','stopped','succeeded'].includes(p.run.status) ? p.run.status : 'other'])
    }
    if (method === 'turn/completed' && p.turn.id === active.id) {
      row.end = timestamp(Date.now())
      row.status = ['completed','interrupted','failed'].includes(p.turn.status) ? p.turn.status : 'unknown'
      active.done = true
    }
  }
  async function trial(cancel) {
    const row = {test:cancel?'interrupt':'normal',start:null,end:null,status:'pending',toolCalls:0,hookRuns:[],usageUpdates:[]}
    info.turns.push(row)
    active = {row,cancel,id:null,done:false}
    const text = cancel ? 'Count from 1 through 350 in English words, one per line. Do not use tools.' :
      'Call coroxy_ping exactly once, then reply only with its return value.'
    const {turn} = await server.request('turn/start',{threadId:thread,input:[{type:'text',text,text_elements:[]}],effort:'low'})
    if (active.id && active.id !== turn.id) throw new Error('turn-conflict')
    active.id = turn.id
    const started = Date.now()
    while (!active.done && Date.now()-started < 60000) {
      if (cancel && Date.now()-started>2500) stopTrial()
      await delay(60)
    }
    if (!active.done) {
      active.cancel = true
      stopTrial()
      throw new Error('turn-timeout')
    }
    await delay(650)
    active = null
  }
  async function run() {
    // Only the two exact session-scoped commands reviewed in server.mjs may run.
    const discover = new Server(cli,config.overrides)
    let state
    try {
      await discover.init()
      state = checkHooks(await discover.hooks(),config.command,'untrusted')
      if (mitmdump) {
        if (!test||plain||tls||isolated) throw new Error('invalid-mitm-settings')
        const account=await discover.request('account/read',{refreshToken:false})
        if (account.account?.type!=='chatgpt') throw new Error('chatgpt-account-required')
      }
    } finally { await discover.close() }
    await new Promise((resolve,reject)=>{
      inbox.once('error',reject)
      inbox.listen('\\\\.\\pipe\\coroxy-'+key,resolve)
    })
    if (test && (plain || tls)) {
      if (tls && (!shell || plain)) throw new Error('invalid-relay-settings')
      tunnel = shell ? await startMeasuredCheck(tls,shell) : await startCheck()
      info.proxy = tunnel.stats
    }
    const settings=[...config.overrides,...state]
    if (mitmdump) {
      tunnel=await startGateway(mitmdump,{onEvent:e=>{
        log(Date.parse(e.at),[e.transport,e.label,e.kind,'reported='+(e.model??'?')].join(' '))
      }})
      settings.push('openai_base_url='+JSON.stringify(tunnel.base))
      info.proxy=tunnel.stats
    }
    server = new Server(cli,settings,tunnel?.env)
    tunnel?.track?.(server.pid)
    server.onNote = notification
    server.onRequest = (method,p)=>{
      if (method==='item/tool/call' && active && active.id===p.turnId && p.threadId===thread &&
          p.tool==='coroxy_ping' && !active.cancel && active.row.toolCalls===0) {
        active.row.toolCalls++
        return {success:true,contentItems:[{type:'inputText',text:'OK'}]}
      }
      return null
    }
    await server.init()
    checkHooks(await server.hooks(),config.command,'trusted')
    info.hookConfig = 'verified-in-process'
    if (!test) return
    const started = await server.request('thread/start',{
      cwd:process.cwd(), ephemeral:true, environments:[], isolatedDynamicTools:isolated, approvalPolicy:'on-request',
      baseInstructions:'Respond to the test input using only the supplied test tool if requested.',
      developerInstructions:'Keep answers literal. No external actions.',
      sandbox:'read-only', dynamicTools:[{type:'function',name:'coroxy_ping',
        description:'Returns the string OK. No external effects.',deferLoading:false,
        inputSchema:{type:'object',properties:{},additionalProperties:false}}]
    })
    if ((isolated && !started.isolatedDynamicTools) || !started.thread.ephemeral || started.sandbox?.type !== 'readOnly') throw new Error('isolation-not-confirmed')
    thread = started.thread.id
    if (mitmdump&&started.thread.modelProvider!=='openai') throw new Error('built-in-provider-required')
    info.projectLinked = !!started.thread.projectId
    info.threadModel = model(started.model)
    await trial(false)
    if (info.turns[0].status === 'completed') await trial(true)
  }
  try {
    await run()
  } catch (e) {
    info.error = /^[\w/:.-]{1,75}$/.test(e.message) ? e.message : 'probe-error'
  } finally {
    if (!mitmdump) await tunnel?.close()
    try { if (server) await server.close() }
    finally { if (mitmdump) await tunnel?.close() }
    inbox.close()
  }
  const report=ledger.report()
  return {...info,...(tunnel?.bind?.(report)??report)}
}

if (import.meta.main) {
  const test=process.argv.includes('--trial')
  const plain=process.argv.includes('--tunnel')
  const shell=plain&&process.argv.includes('--owner-check')?process.argv[process.argv.indexOf('--owner-check')+1]:null
  const mitmdump=process.argv.includes('--mitmdump')?process.argv[process.argv.indexOf('--mitmdump')+1]:null
  const evidence=await runLive(process.argv[2],{test,plain,shell,mitmdump,isolated:process.argv.includes('--dynamic-only')})
  console.log(JSON.stringify(evidence,null,2))
  if (evidence.error) process.exitCode=1
  if (test) {
    const result = assessCodex(evidence)
    if (!result.paired || (plain && !result.bidirectional)) process.exitCode = 1
    if (mitmdump&&(evidence.proxy?.unexpectedExit||evidence.proxy?.invalid||
        result.calls.some(c=>c.status==='completed'&&(!c.stream||!c.wireStartBeforeEnd||!c.wireUsageMatch)))) process.exitCode=1
  }
}
