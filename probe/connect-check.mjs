import {createServer} from 'node:http'
import {connect} from 'node:net'
import {once} from 'node:events'
import {timestamp} from './events.mjs'

// A short-lived CONNECT check, scoped to a single child process.
// No certificate configuration, plaintext request forwarding, or payload logging.
const destinations = new Set(['chatgpt.com:443','api.openai.com:443','ws.chatgpt.com:443'])
export function allowed(authority) {
  return typeof authority === 'string' && destinations.has(authority.toLowerCase())
}
export async function startCheck() {
  if (Object.entries(process.env).some(([k,v]) => /^(http|https|all)_proxy$/i.test(k) && v)) {
    throw new Error('existing-proxy')
  }
  const sockets = new Set()
  const stats = {mode:'child-connect',tunnels:[],otherConnectionsRejected:0}
  const listener = createServer({maxHeaderSize:8192},(_req,res)=>{
    res.writeHead(405,{Connection:'close'}).end()
  })
  listener.maxConnections = 32
  listener.headersTimeout = 5000
  listener.on('connection',s=>{
    sockets.add(s)
    s.once('close',()=>sockets.delete(s))
    s.setTimeout(30000,()=>s.destroy())
  })
  listener.on('clientError',(_e,s)=>s.destroy())
  listener.on('connect',(req,down,head)=>{
    if (down.remoteAddress !== '127.0.0.1' || !allowed(req.url)) {
      stats.otherConnectionsRejected++
      down.end('HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n')
      return
    }
    const host = req.url.split(':')[0].toLowerCase()
    const up = connect({host,port:443})
    sockets.add(up)
    up.setTimeout(30000,()=>up.destroy())
    up.once('error',()=>down.destroy())
    down.once('error',()=>up.destroy())
    up.once('close',()=>{sockets.delete(up);down.destroy()})
    down.once('close',()=>up.destroy())
    up.once('connect',()=>{
      const entry = {host,connectedAt:timestamp(Date.now()),outbound:false,inbound:false}
      stats.tunnels.push(entry)
      down.write('HTTP/1.1 200 Connection Established\r\n\r\n')
      if (head.length) {entry.outbound=true;up.write(head)}
      down.once('data',()=>{entry.outbound=true})
      up.once('data',()=>{entry.inbound=true})
      down.pipe(up)
      up.pipe(down)
    })
  })
  listener.listen(0,'127.0.0.1')
  await once(listener,'listening')
  const proxy = 'http://127.0.0.1:'+listener.address().port
  return {stats,env:{HTTPS_PROXY:proxy,https_proxy:proxy},close(){
    for (const socket of sockets) socket.destroy()
    listener.close()
  }}
}
