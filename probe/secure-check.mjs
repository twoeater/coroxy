import {execFile} from 'node:child_process'
import {promisify} from 'node:util'
import {fileURLToPath} from 'node:url'
import {trace,target} from './desktop-tunnel.mjs'
import {verified} from './proxy-metrics.mjs'
import {allowed} from './connect-check.mjs'

const run=promisify(execFile)
const helper=fileURLToPath(new URL('owner.ps1',import.meta.url))

export function confirmed(e,kind,scheme='https') {
  if (scheme==='https') {
    if (!['TLSv1.2','TLSv1.3'].includes(e.outerTls)) return false
  } else if (scheme!=='http'||kind!=='Codex'||e.outerTls!=null) return false
  if (kind==='ChatGPT') return verified(e)
  return kind==='Codex' && e.owner==='native' && e.source==='environment' && target(e.host+':443')===e.host &&
    e.handshake?.length===2 && e.handshake.every(x=>x===true) &&
    Number.isSafeInteger(e.connected) && e.connected>0 && e.bytes?.length===2 && e.bytes.every(x=>Number.isSafeInteger(x)&&x>0)
}

// These are cumulative process-level counters at the hook boundaries.
// Even a positive difference does not identify a particular request on a socket.
export function projectMarks(entries,marks,scheme='https') {
  const accepted=new Set(entries.filter(e=>confirmed(e,'Codex',scheme)).map(e=>e.id))
  return marks.map(({at,event,bytes})=>{
    const totals=[0,0]
    for(const [id,sent,received] of bytes) {
      if (!accepted.has(id)) continue
      totals[0]+=sent
      totals[1]+=received
    }
    return {at,event,sent:totals[0],received:totals[1]}
  })
}

export async function startMeasuredCheck(tls,shell) {
  if (Object.entries(process.env).some(([k,v])=>/^(https?|all)_proxy$/i.test(k)&&v)) throw new Error('existing-proxy')
  const scheme=tls?'https':'http'
  const relay=trace(tls,allowed)
  const {runtime,proxyUrl}=await relay.listen({nativeOnly:true})
  const stats={mode:'child-'+scheme+'-connect',begin:Date.now(),counters:relay.counters,
    ownershipChecks:0,ownerErrors:0,maxDirect443:0,tunnels:[]}
  let timer,finished=false,pending
  const marks=[]
  return {
    stats,env:{HTTPS_PROXY:proxyUrl,NO_PROXY:'localhost,127.0.0.1,::1'},
    track(pid) {
      async function check() {
        try {
          const {stdout}=await run(shell,['-NoProfile','-NonInteractive','-File',helper,
            '-NativeOnly','-MainProcess',String(pid),'-BrowserPort','0','-RuntimePort',String(runtime)],
            {timeout:10000,windowsHide:true,maxBuffer:65536})
          const result=JSON.parse(stdout)
          relay.identify(result.matches)
          stats.ownershipChecks++
          stats.maxDirect443=Math.max(stats.maxDirect443,result.direct443)
        } catch { if (!finished) stats.ownerErrors++ }
        if (!finished) timer=setTimeout(()=>{pending=check()},250)
      }
      pending=check()
    },
    mark(at,event) {
      marks.push({at,event,bytes:relay.entries.map(e=>[e.id,...e.bytes])})
    },
    async close() {
      finished=true
      clearTimeout(timer)
      await pending
      stats.end=Date.now()
      stats.allConnections=relay.entries.length
      stats.marks=projectMarks(relay.entries,marks,scheme)
      stats.tunnels=relay.entries.filter(e=>confirmed(e,'Codex',scheme)).map(e=>({
        id:e.id,host:e.host,connectedAt:new Date(e.connected).toISOString(),
        closedAt:e.closed?new Date(e.closed).toISOString():null,owner:e.owner,
        outerTls:e.outerTls??null,outbound:e.bytes[0],inbound:e.bytes[1]
      }))
      relay.close()
    }
  }
}
