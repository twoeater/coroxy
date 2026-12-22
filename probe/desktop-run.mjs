import {trace} from './desktop-tunnel.mjs'
import {mkdirSync,writeFileSync,existsSync,readFileSync,lstatSync} from 'node:fs'
import {Server} from './server.mjs'
import {join,resolve,basename} from 'node:path'
import {spawn,execFile} from 'node:child_process'
import {promisify} from 'node:util'
import {setTimeout as sleep} from 'node:timers/promises'
import {fileURLToPath} from 'node:url'

// The app can reorder top-level keys and change line endings when it saves.
// Remove only the exact value written for this run, never a user override.
export function withoutTrialGateway(data,base) {
  if(!/^https:\/\/localhost:\d{4,5}\/probe-[0-9a-f]{36}\/backend-api\/codex$/.test(base))return data
  return data.replace(/^[ \t]*openai_base_url[ \t]*=[ \t]*"([^"\r\n]*)"[ \t]*(?:\r?\n|$)/gm,
    (line,value)=>value===base?'':line)
}

export async function runDesktop(app,shell,version,rawTime,tls=null,gateway=null,forward=null) {
  const duration=Number(rawTime)
  const dir=join(process.env.LOCALAPPDATA,'Coroxy','DesktopProbe')
  const profile=join(dir,'ChatGPT')
  const home=join(profile,'CoroxyTestRuntime')
  const configFile=join(home,'config.toml')
  let configLine
  const out=resolve('.probe-tmp')
  const state=join(out,forward?'forward-live.local.json':'desktop-live.local.json')
  const stop=join(out,'finish.local.json')
  const helper=fileURLToPath(new URL('owner.ps1',import.meta.url))
  const proxy=forward??trace(tls)
  const report={version,begin:Date.now(),end:null,phase:'startup',proxy:proxy.counters,
    ownershipChecks:0,ownerErrors:0,maxDirect443:0,latestDirect443:null,hasNetworkProcess:false,
    entries:proxy.entries}
  const run=promisify(execFile)
  function save(){
    const now = Date.now()
    const doc = {...report,asOf:now}
    writeFileSync(state,JSON.stringify(doc))
  }
  async function main(){
    if (process.platform!=='win32' || basename(app).toLowerCase()!=='chatgpt.exe' ||
        !/^pwsh\.exe$/i.test(basename(shell)) || !/^\d+(\.\d+){3}$/.test(version) ||
        !Number.isInteger(duration) || duration<60 || duration>1200) throw new Error('bad-settings')
    if (Object.entries(process.env).some(([k,v])=>/^(https?|all)_proxy$/i.test(k) && v)) throw new Error('existing-proxy')
    mkdirSync(out,{recursive:true})
    if (existsSync(state)) {
      const previous=JSON.parse(readFileSync(state,'utf8'))
      if (!previous.end && Math.abs(Date.now()-previous.asOf)<20000) throw new Error('already-running')
    }
    if ((tls||gateway||forward) && existsSync(profile)) throw new Error('profile-exists')
    if (forward) {
      if(gateway||tls)throw new Error('bad-settings')
      mkdirSync(dir,{recursive:true})
      if(lstatSync(dir).isSymbolicLink()||lstatSync(join(dir,'..')).isSymbolicLink())throw new Error('bad-settings')
      report.network=[]
    }
    const ports=await proxy.listen()
    mkdirSync(profile,{recursive:!forward})
    const env={...process.env}
    for (const name of Object.keys(env)) {
      if (/^CODEX_(?:THREAD_ID|TURN_ID|ELECTRON_USER_DATA_PATH|APP_SERVER|INTERNAL_ORIGINATOR_OVERRIDE|CLI_PATH|SESSION_ID|EXEC_SERVER|PRIMARY_RUNTIME|SHELL)/i.test(name)) delete env[name]
    }
    // Separate Chromium storage. The normal installed client controls its own sign-in.
    // No copying secrets or profiles, no changes to the system or trust configuration.
    env.CODEX_ELECTRON_USER_DATA_PATH=profile
    if (gateway) {
      mkdirSync(home)
      env.CODEX_HOME=home
      for(const key of Object.keys(env))if(/^(?:OPENAI|CODEX)_API_KEY$/i.test(key))delete env[key]
      configLine='openai_base_url = '+JSON.stringify(gateway.base)
      writeFileSync(configFile,configLine+'\n',{flag:'wx'})
      report.gateway=gateway.stats
      const check=new Server(gateway.cli,[],env)
      try {
        await check.init()
        const c=await check.request('config/read',{includeLayers:true})
        report.configRecognized=c.config?.openai_base_url===gateway.base||
          !!c.layers?.some(l=>l.config?.openai_base_url===gateway.base)
      } finally {await check.close()}
      if(!report.configRecognized)throw new Error('gateway-config-unconfirmed')
    }
    env.HTTPS_PROXY=ports.proxyUrl
    if(forward){
      for(const key of Object.keys(env))if(/^(?:no_proxy|COROXY_TRIAL_MATCH|(?:OPENAI|CODEX)_API_KEY)$/i.test(key))delete env[key]
      env.HTTP_PROXY=env.ALL_PROXY=ports.proxyUrl
      env.NO_PROXY='localhost,127.0.0.1,::1'
      // Ask the packaged Node runtime to use the same proxy and Windows trust
      // as the browser. No extra roots, command-line patches or TLS exceptions.
      env.NODE_USE_ENV_PROXY='1'
      env.NODE_USE_SYSTEM_CA='1'
      report.nodeEnvProxy=true
    }else env.NO_PROXY=[env.NO_PROXY,'localhost','127.0.0.1','::1','auth.openai.com','auth0.openai.com',
      'oaistatic.com','oaiusercontent.com','accounts.google.com',
      'login.microsoftonline.com','appleid.apple.com'].filter(Boolean).join(',')
    const args=['--user-data-dir='+profile,forward?'--proxy-server='+ports.proxyUrl:'--proxy-pac-url='+ports.pacUrl]
    const client=spawn(app,args,{cwd:dir,env,stdio:'ignore',windowsHide:false})
    let closed=false
    client.once('error',()=>{closed=true})
    client.once('exit',()=>{closed=true})
    client.unref()
    if (!client.pid) throw new Error('did-not-start')
    report.phase='watch'
    if(gateway||forward)report.appStarted=Date.now()
    save()
    const ticker=setInterval(save,1000)
    try {
      let finish=false
      while (!closed && Date.now()-report.begin<duration*1000) {
        if(forward?.counters.unexpectedExit)break
        if (existsSync(stop) && readFileSync(stop,'utf8').trim()===String(report.begin)) {finish=true;break}
        try {
          const {stdout}=await run(shell,['-NoProfile','-NonInteractive','-File',helper,
            '-MainProcess',String(client.pid),'-BrowserPort',String(ports.browser),
            '-RuntimePort',String(ports.runtime),...(forward?['-CheckAll']:[])],{timeout:12000,windowsHide:true,maxBuffer:65536})
          const result=JSON.parse(stdout)
          proxy.identify(result.matches)
          report.ownershipChecks++
          report.hasNetworkProcess ||= result.hasNetworkProcess
          report.latestDirect443=result.direct443
          report.maxDirect443=Math.max(report.maxDirect443,result.direct443)
          if(forward)report.network.push({at:result.at,proxied:result.matches.length,direct:result.direct,
            direct443:result.direct443,directNode:result.directNode,udp:result.udp,processes:result.processCount})
        } catch {if (!closed) report.ownerErrors++}
        await sleep(1100)
      }
      report.phase=closed?'app-exited':finish?'finished':forward?.counters.unexpectedExit?'proxy-exited':'time-limit'
    } finally {clearInterval(ticker)}
  }
  try {await main()} catch(e){
    report.phase='failed'
    throw new Error(['bad-settings','existing-proxy','already-running','did-not-start','profile-exists','gateway-config-unconfirmed'].includes(e.message)?e.message:'setup-error')
  } finally {
    await proxy.close()
    if (gateway&&configLine&&existsSync(configFile)&&!lstatSync(configFile).isSymbolicLink()) {
      const data=readFileSync(configFile,'utf8')
      const next=withoutTrialGateway(data,gateway.base)
      if(next!==data)writeFileSync(configFile,next)
      report.overrideRemoved=!next.includes(gateway.base)
    }
    report.end=Date.now()
    if (report.phase!=='failed') save()
  }
  return {phase:report.phase,connections:report.entries.length,identified:report.entries.filter(x=>x.owner!=='pending').length}
}

if (import.meta.main) {
  try { console.log(JSON.stringify(await runDesktop(...process.argv.slice(2,6)))) }
  catch (e) { console.error(e.message);process.exitCode=1 }
}
