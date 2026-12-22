// Opt-in experiment. The target is always a newly created, ephemeral test
// thread, never an existing thread or one supplied by a caller.
import {setTimeout as wait} from 'node:timers/promises'
import {Server} from './server.mjs'

const client = new Server(process.argv[2], [])
const start = Date.now()
const kinds = new Set(['userMessage','agentMessage','reasoning','contextCompaction'])
const events = new Set(['turn/started','turn/completed','thread/compacted',
  'item/started','item/completed','thread/tokenUsage/updated','rawResponse/completed',
  'rawResponseItem/completed','model/rerouted','error'])
const integer = n => Number.isSafeInteger(n) && n>=0 ? n : undefined
let thread, phase, completed, compacted, active
function report(event,fields={}) {
  console.log(JSON.stringify({at:Date.now(),elapsed:Date.now()-start,phase,event,...fields}))
}
client.onRequest = () => null
client.onNote = (method,p) => {
  if (!thread || p?.threadId !== thread || !events.has(method)) return
  const kind = p.item?.type
  const fields = {}
  if (method==='turn/started') active=p.turn?.id
  if (method==='turn/completed' && p.turn?.id===active) {
    completed = p.turn.status==='completed'?'completed':'unsuccessful'
    fields.status=completed
    active=null
  }
  if (method==='item/completed' && kind==='contextCompaction') compacted=true
  if (kinds.has(kind)) fields.item=kind
  const u = p.tokenUsage?.last ?? p.usage
  if (u) Object.assign(fields,{input:integer(u.inputTokens),output:integer(u.outputTokens),
    total:integer(u.totalTokens),window:integer(p.tokenUsage?.modelContextWindow)})
  report(method,fields)
}
async function finish(timeout) {
  const end=Date.now()+timeout
  while (!completed && Date.now()<end) await wait(100)
  if (completed!=='completed') throw new Error(completed??'timeout')
  await wait(350)
}
try {
  phase='setup'
  await client.init()
  const account=await client.request('account/read',{refreshToken:false})
  if (account?.account?.type!=='chatgpt') throw new Error('account')
  const isolated=await client.request('thread/start',{cwd:process.cwd(),ephemeral:true,environments:[],
    sandbox:'read-only',approvalPolicy:'on-request',isolatedDynamicTools:true,dynamicTools:[],
    baseInstructions:'Answer this synthetic test only. No external actions or tools.',
    developerInstructions:'Do not use tools. Reply briefly.'})
  if (!isolated.thread?.ephemeral || isolated.sandbox?.type!=='readOnly' || !isolated.isolatedDynamicTools ||
      isolated.thread.modelProvider!=='openai' || !isolated.thread.id) throw new Error('isolation')
  thread=isolated.thread.id
  phase='sample'
  report('trial.start')
  const input=[{type:'text',text:'Coroxy test. Remember the words red and blue. Reply only OK.',text_elements:[]}]
  const turn=await client.request('turn/start',{threadId:thread,input,effort:'low'})
  if (!completed) active=turn.turn.id
  await finish(60000)
  phase='compact'
  completed=null
  report('thread/compact/start')
  await client.request('thread/compact/start',{threadId:thread})
  await finish(120000)
  report('trial.end',{compacted:!!compacted})
  if (!compacted) process.exitCode=1
} catch(e) {
  report('trial.failed',{reason:/^[\w/.:_-]{1,100}$/.test(e.message)?e.message:'probe-error'})
  if (active && thread) await client.request('turn/interrupt',{threadId:thread,turnId:active}).catch(()=>{})
  process.exitCode=1
} finally {
  await client.close()
}
