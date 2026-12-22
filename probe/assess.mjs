const dif = (start,end)=>Date.parse(end)-Date.parse(start)

// Only an explicitly paired per-call observation qualifies. This test fixture
// includes a normal multi-call turn followed by an independently cancelled turn.
export function assessCodex(run) {
  const issues = new Set(run.issues)
  const normal = run.turns.find(t=>t.test==='normal')
  const interrupted = run.turns.find(t=>t.test==='interrupt')
  if (run.error || run.transportError || run.hookConfig!=='verified-in-process') issues.add('incomplete-run')
  if (normal?.status!=='completed' || interrupted?.status!=='interrupted') issues.add('turn-outcomes')
  const calls = run.calls.map(c=>{
    const ms = dif(c.start,c.end)
    if (!(ms>0) || !c.chat || !c.turn || !c.request || !Number.isSafeInteger(c.attempt) || c.attempt<1) issues.add('missing-pair')
    if (c.status==='completed' && !c.response) issues.add('missing-id')
    if (c.usageMatch===false) issues.add('usage-conflict')
    const tps = c.status==='completed' && ms>0 && Number.isSafeInteger(c.usage?.output) && c.usage.output>=0 ?
      Math.round(c.usage.output*10000/ms)/10 : null
    return {...c,ms,tps}
  })
  const successes = calls.filter(c=>c.status==='completed' && c.kind==='sampling')
  const cancels = calls.filter(c=>c.status==='cancelled' && c.kind==='sampling')
  if (new Set(successes.map(c=>c.response)).size!==successes.length) issues.add('duplicate-response')
  const within = (c,t)=>dif(t?.start,c.start)>=0 && dif(c.end,t?.end)>=0
  if (!run.linkedMultiple || new Set(successes.map(c=>c.request)).size<2 ||
      !successes.every(c=>c.chat===successes[0].chat && c.turn===successes[0].turn && within(c,normal))) issues.add('multi-call-unproven')
  // A cancelled post-hook can arrive after turn/completed.
  if (!run.linkedCancellation || !cancels.some(c=>c.chat===successes[0]?.chat && c.turn!==successes[0]?.turn &&
      dif(interrupted?.start,c.start)>=0 && dif(c.start,interrupted?.interruptAt)>=0 &&
      dif(interrupted?.interruptAt,c.end)>=0)) issues.add('cancel-unproven')
  const last = (normal?.usageUpdates??[]).map(u=>JSON.stringify(u)).sort()
  const fromHooks = successes.map(c=>JSON.stringify(c.usage)).sort()
  const valuesAgree = !!last.length && JSON.stringify(last)===JSON.stringify(fromHooks)
  const bidirectional = run.proxy?.tunnels?.filter(t=>t.inbound && t.outbound).length ?? 0
  return {paired:issues.size===0,issues:[...issues],calls,valuesAgree,bidirectional}
}

// The desktop chat evidence contains snapshots of thread and turn state only.
// Never promote active samples, item counts, or turn timestamps to calls.
export function assessChat(chat) {
  const rows = chat.cases.map(c=>{
    const active = c.samples.filter(([,status])=>status==='active')
    // A future adapter may provide correlated live receipts. Two attempts of one
    // request, or two polls of the same response, do not prove multiple calls.
    const records = c.calls ?? []
    const linked = records.filter(r=>r.observedLive===true && r.request && r.turn===c.id &&
      Number.isSafeInteger(r.attempt) && r.attempt>0 && dif(r.start,r.end)>0)
    const complete = linked.filter(r=>r.status==='completed' && r.response)
    const multiple = linked.length===records.length && new Set(complete.map(r=>r.request)).size>1 &&
      new Set(complete.map(r=>r.response)).size===complete.length
    return {id:c.id,scenario:c.scenario,status:c.history.status,start:c.history.turnStart,end:c.history.turnEnd,
      observations:c.samples.length,active:active.length,liveTurns:active.filter(s=>s[2]!=null).length,
      firstActive:active.at(0)?.[0]??null,lastActive:active.at(-1)?.[0]??null,
      linkedCount:linked.length,multiple,cancelled:linked.some(r=>r.status==='cancelled'),
      signalFields:c.signalFields}
  })
  const paired = rows.some(r=>r.scenario==='normal' && r.multiple) &&
    rows.some(r=>r.scenario==='user-stopped' && r.cancelled)
  return {paired,reason:paired?null:rows.some(r=>r.signalFields.length||r.linkedCount)?'needs-call-evidence-review':'no-call-fields',rows}
}

export function decide(codex,chat) {
  return {
    mayContinue:codex.paired===true && chat.paired===true,
    blockers:[...(!codex.paired?['codex']:[]),...(!chat.paired?['chatgpt']:[])]
  }
}
