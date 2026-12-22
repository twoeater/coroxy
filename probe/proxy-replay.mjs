import {readFileSync} from 'node:fs'
import {compare,summarize} from './proxy-metrics.mjs'
const read=name=>JSON.parse(readFileSync(new URL(name,import.meta.url),'utf8'))
const time=value=>new Date(value).toISOString()
function line(label,w){
  return {trial:label,from:time(w.from),to:time(w.to),durationMs:w.ms,
    fullSeconds:w.wholeSeconds,newTunnels:w.opens,activeTunnels:w.rows.length,
    sent:w.sent,received:w.received}
}
if (process.argv[2]==='--last') {
  const doc=read('../.probe-tmp/desktop-live.local.json')
  const bounds=process.argv.slice(3)
  if (![0,2].includes(bounds.length) || bounds.some(t=>!/(Z|[+-]\d\d:\d\d)$/.test(t))) {
    throw new Error('Provide both ISO timestamps including UTC offset, or omit both.')
  }
  const [start,end]=bounds.length?bounds.map(Date.parse):[doc.begin,doc.end??doc.asOf]
  if(start<doc.begin || end>(doc.end??doc.asOf)) throw new Error('interval-outside-observation')
  const result=summarize(doc.entries,start,end)
  console.table([line('last-run',result)])
  console.table(result.rows)
} else {
  const doc=read('../evidence/desktop-proxy.json')
  const result=compare(doc)
  console.log('Coroxy · Windows ChatGPT · '+doc.appVersion+' · UTC')
  console.log('시험 창 네트워크 프로세스 소유로 확인된 양방향 TLS 연결 %d개',result.verifiedConnections)
  console.table([line('normal',result.windows[0]),line('between',result.between),line('user-stop',result.windows[1])])
  console.log('두 시험 구간에 공통으로 전송이 있었고 구간 전후에 유지된 터널의 임시 번호')
  console.log(result.reused.join(', '))
}
console.log('전송량은 구간 안에 완전히 포함된 1초 단위의 송수신 바이트입니다. 토큰 수와 호출 수는 알 수 없습니다.')
