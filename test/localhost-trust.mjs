import { generateKeyPairSync, randomUUID } from 'node:crypto'
import { createServer as httpServer } from 'node:http'
import { createServer as httpsServer } from 'node:https'
import { createInterface } from 'node:readline'
import { once } from 'node:events'

// Disposable localhost fixture. The root private key stays in Windows CNG.
// Only this process holds the temporary server key.
const { publicKey, privateKey } = generateKeyPairSync('rsa', { modulusLength: 2048 })
const control = createInterface({input:process.stdin, crlfDelay:Infinity})
const servers=[]
const send = data => process.stdout.write(JSON.stringify(data)+'\n')
const crlPath = '/'+randomUUID()+'.crl'
const stats = { crlRequests:0, httpsRequests:0 }
const active = new Map()
const tlsFailures = { desktop:0, runtime:0 }
let crl
async function listen(server) {
  server.maxConnections=8
  server.setTimeout(5000)
  server.listen(0,'127.0.0.1')
  await once(server,'listening')
  servers.push(server)
  return server.address().port
}
function serveTest(req,res) {
  if (req.method!=='GET' || req.url!=='/health') return res.writeHead(404).end()
  stats.httpsRequests++
  res.writeHead(200,{'content-type':'text/plain','connection':'close'})
  res.end('coroxy-ok')
}
// A TLS handshake probe only. Never establish an upstream connection, open a
// tunnel, log the destination/headers or send an authentication challenge.
async function checkPort(options,kind) {
  const server=httpsServer(options,(_req,res)=>res.writeHead(405,{'connection':'close'}).end())
  server.on('tlsClientError',()=>tlsFailures[kind]++)
  server.on('connect',(_request,socket)=>{
    const key=socket.localPort+'-'+socket.remotePort
    active.set(socket,{key,kind,protocol:socket.getProtocol(),testCatalog:_request.url==='coroxy-check.invalid:443'})
    socket.once('error',()=>socket.destroy())
    const finish=setTimeout(()=>socket.end('HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n'),4000)
    socket.once('close',()=>{active.delete(socket);clearTimeout(finish)})
  })
  return listen(server)
}
const live=process.argv.includes('--live-relay')
const watchdog = setTimeout(()=>process.exit(2),live?670000:90000)
let options
async function runRelay({mode,exe,shell,version,duration}) {
  if (mode==='Codex') {
    const {runLive}=await import('../probe/live.mjs')
    const run=await runLive(exe,{test:true,tls:options,shell})
    return {mode,version,run}
  }
  if (mode==='ChatGPT') {
    const {runDesktop}=await import('../probe/desktop-run.mjs')
    const run=await runDesktop(exe,shell,version,duration,options)
    return {mode,version,run}
  }
  throw new Error('unknown-mode')
}
try {
  const port=await listen(httpServer((req,res)=>{
    if(!crl || req.method!=='GET' || req.url!==crlPath) return res.writeHead(404).end()
    stats.crlRequests++
    res.writeHead(200,{'content-type':'application/pkix-crl','content-length':crl.length,'connection':'close'})
    res.end(crl)
  }))
  const {n,e}=publicKey.export({format:'jwk'})
  send({port,crlPath,modulus:Buffer.from(n,'base64url').toString('base64'),exponent:Buffer.from(e,'base64url').toString('base64')})
  for await (const line of control) {
    if (line==='quit') break
    if (line==='stats') {send(stats);continue}
    if (line==='clients' && options) {
      send({desktop:await checkPort(options,'desktop'), runtime:await checkPort(options,'runtime')})
      continue
    }
    if (line==='owners') {send({active:[...active.values()],tlsFailures});continue}
    if (live && options) {
      try { send(await runRelay(JSON.parse(line))) }
      catch (err) {send({failure:['profile-exists','already-running','existing-proxy','did-not-start'].includes(err.message)?err.message:'setup-error'})}
      break
    }
    if (crl) throw new Error('Already initialized.')
    const msg=JSON.parse(line)
    crl=Buffer.from(msg.crl,'base64')
    options={key:privateKey.export({format:'pem',type:'pkcs8'}),cert:msg.leaf}
    const port=await listen(httpsServer(options,serveTest))
    send({port})
  }
} finally {
  clearTimeout(watchdog)
  for(const socket of active.keys()) socket.destroy()
  for(const server of servers) {server.close();server.closeAllConnections()}
}
