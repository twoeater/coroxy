import {createServer} from 'node:http'
import {createServer as createSecureServer} from 'node:https'
import {connect} from 'node:net'
import {once} from 'node:events'
import {randomUUID} from 'node:crypto'

// Fixed destinations only, even if another application discovers the ephemeral port.
const hosts = ['chatgpt.com','www.chatgpt.com','ws.chatgpt.com','api.openai.com',
  'chat.openai.com','desktop.chat.openai.com','ab.chatgpt.com','tcr9i.chat.openai.com']
export const target = authority => typeof authority==='string'
  ? hosts.find(h=>authority.toLowerCase()===h+':443') ?? null : null

export function pac(port,secure=false) {
  if (!Number.isInteger(port) || port<1 || port>65535) throw new Error('invalid-port')
  const checks=hosts.map(h=>'host === "'+h+'"').join(' || ')
  const route=secure ? 'HTTPS localhost:'+port : 'PROXY 127.0.0.1:'+port+'; DIRECT'
  return 'function FindProxyForURL(url, host) {\n'+
    '  host = host.toLowerCase();\n'+
    '  if (('+checks+') && /^(https|wss):/i.test(url)) return "'+route+'";\n'+
    '  return "DIRECT";\n}\n'
}

export function count(entry, direction, chunk, now=Date.now()) {
  if (!chunk?.length) return
  const t = Math.floor(now/1000)
  const bin=entry.seconds[t] ??= [0,0]
  bin[direction]+=chunk.length
  if (entry.bytes[direction]===0 && chunk.length>=3) {
    // A boolean hint from the first record only. Never persist any part of it.
    entry.handshake[direction]=chunk[0]===22 && chunk[1]===3 && chunk[2]<=4
  }
  entry.bytes[direction]+=chunk.length
}
// A TLS listener authenticates localhost only. After CONNECT, the bytes
// forwarded to the destination are still the original client's TLS stream.
export function trace(localTls=null,allowTarget=null) {
  const secure=!!localTls
  const makeServer=secure?createSecureServer:createServer
  const sockets = new Set()
  const entries = []
  const ports = new Map()
  const counters = {pacFetches:0,rejected:0,upstreamErrors:0}
  if (secure) counters.tlsErrors=0
  const pacPath='/'+randomUUID()+'/proxy.pac'
  const listeners = []
  let next = 0
  async function start(source) {
    const proxy=makeServer({...localTls,maxHeaderSize:8192,headersTimeout:7000,requestTimeout:12000},(req,res)=>{
      if (source==='pac' && req.socket.remoteAddress==='127.0.0.1' && req.method==='GET' && req.url===pacPath) {
        counters.pacFetches++
        res.writeHead(200,{'content-type':'application/x-ns-proxy-autoconfig','cache-control':'no-store','connection':'close'})
        res.end(pac(proxy.address().port,secure))
        return
      }
      counters.rejected++
      res.writeHead(405,{'connection':'close'}).end()
    })
    proxy.maxConnections=96
    proxy.on('connection',s=>{
      sockets.add(s)
      s.once('close',()=>sockets.delete(s))
      if (!secure) s.setTimeout(10000,()=>s.destroy())
    })
    proxy.on('clientError',(_error,s)=>s.destroy())
    if (secure) {
      proxy.on('tlsClientError',()=>counters.tlsErrors++)
      proxy.on('secureConnection',socket=>socket.setTimeout(10000,()=>socket.destroy()))
    }
    proxy.on('connect',(req,down,head)=>{
      const host = target(req.url)
      if (!host || (allowTarget && !allowTarget(req.url)) || down.remoteAddress!=='127.0.0.1' || entries.length>=1200) {
        counters.rejected++
        down.end('HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n')
        return
      }
      const entry={id:++next,source,host,owner:'pending',connected:null,closed:null,
        handshake:[null,null],bytes:[0,0],seconds:{}}
      if (secure) entry.outerTls=down.getProtocol()
      entries.push(entry)
      const localKey=down.localPort+'-'+down.remotePort
      ports.set(localKey,entry)
      const up=connect({host,port:443})
      sockets.add(up)
      up.setTimeout(10000,()=>up.destroy())
      up.once('error',()=>{counters.upstreamErrors++;down.destroy()})
      down.once('error',()=>up.destroy())
      up.once('close',()=>{sockets.delete(up);down.destroy()})
      down.once('close',()=>{
        if (ports.get(localKey)===entry) ports.delete(localKey)
        entry.closed=Date.now()
        up.destroy()
      })
      up.once('connect',()=>{
        if (down.destroyed) {up.destroy();return}
        up.setTimeout(0)
        down.setTimeout(0)
        entry.connected=Date.now()
        down.write('HTTP/1.1 200 Connection Established\r\n\r\n')
        if (head.length) {count(entry,0,head);up.write(head)}
        down.on('data',chunk=>count(entry,0,chunk))
        up.on('data',chunk=>count(entry,1,chunk))
        down.pipe(up)
        up.pipe(down)
      })
    })
    proxy.listen(0,'127.0.0.1')
    await once(proxy,'listening')
    listeners.push(proxy)
    return proxy.address().port
  }
  function identify(matches) {
    for (const row of matches) {
      const entry=ports.get(row.key)
      if (entry && ['net','app','native','renderer','utility'].includes(row.role)) entry.owner=row.role
    }
  }
  return {entries,counters,identify,
    async listen({nativeOnly=false}={}){
      const browser=nativeOnly?null:await start('pac')
      const runtime=await start('environment')
      const prefix=secure?'https://localhost:':'http://127.0.0.1:'
      return {browser,runtime,pacUrl:browser?prefix+browser+pacPath:null,proxyUrl:prefix+runtime}
    },
    close(){
      for (const srv of listeners) srv.close()
      for (const socket of sockets) socket.destroy()
    }}
}
