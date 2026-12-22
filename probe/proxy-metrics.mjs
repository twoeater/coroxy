import {target} from './desktop-tunnel.mjs'

// Verified means an established CONNECT via the PAC listener and a TCP peer
// identified as the network process in the newly launched application tree.
export function verified(e) {
  return e?.owner==='net' && e.source==='pac' && target(e.host+':443')===e.host &&
    Number.isSafeInteger(e.connected) && e.connected>0 &&
    e.handshake?.length===2 && e.handshake.every(x=>x===true) &&
    e.bytes?.length===2 && e.bytes.every(v=>Number.isSafeInteger(v) && v>0)
}
export function summarize(entries, from, to) {
  if (![from,to].every(n=>Number.isSafeInteger(n) && n>0) || to<=from) throw new Error('invalid-interval')
  const first=Math.ceil(from/1000), limit=Math.floor(to/1000)
  const n=Math.max(0,limit-first)
  const rows=[]
  let opens=0
  for(const e of entries.filter(verified)){
    if(e.connected>=from && e.connected<to) opens++
    if (!n || e.connected>=to || (e.closed!=null && e.closed<=from)) continue
    let sent=0,received=0
    for(const [second,counts] of Object.entries(e.seconds)){
      if(Number(second)<first || Number(second)>=limit) continue
      if(!/^[0-9]+$/.test(second) || counts.length!==2 ||
         !counts.every(v=>Number.isSafeInteger(v)&&v>=0)) throw new Error('invalid-byte-count')
      sent+=counts[0]
      received+=counts[1]
    }
    if (sent||received) rows.push({id:e.id,host:e.host,sent,received,preexisting:e.connected<from,held:e.closed==null||e.closed>to})
  }
  return {from,to,ms:to-from,wholeSeconds:n,opens,rows,
    sent:n?rows.reduce((sum,r)=>sum+r.sent,0):null,
    received:n?rows.reduce((sum,r)=>sum+r.received,0):null}
}

export function compare(doc) {
  const entries=doc.entries.filter(verified)
  const windows=doc.turns.map(t=>({trial:t.trial,status:t.appStatus,...summarize(entries,t.start,t.end)}))
  const between=summarize(entries,doc.between.start,doc.between.end)
  const reused=windows.length<2?[]:windows[0].rows.filter(r=>windows.every(w=>w.rows.some(row=>row.id===r.id && row.preexisting && row.held))).map(r=>r.id)
  return {verifiedConnections:entries.length,windows,between,reused}
}
