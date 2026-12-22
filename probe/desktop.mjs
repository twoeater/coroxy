import {DatabaseSync} from 'node:sqlite'
import {realpathSync,openSync,fstatSync,readSync,closeSync} from 'node:fs'
import {isAbsolute,join,relative,resolve} from 'node:path'
import {StringDecoder} from 'node:string_decoder'
import {setTimeout as delay} from 'node:timers/promises'
import {model,usage,timestamp} from './events.mjs'

const root = process.env.CODEX_HOME || join(process.env.USERPROFILE,'.codex')
const thread = process.env.CODEX_THREAD_ID
const stats = {source:'current-desktop-rollout',at:timestamp(Date.now()),turns:[]}
const turns = new Map(), responses = new Set()
function turnKey(key) {
  if (!turns.has(key)) {
    const row = {turn:'D'+(turns.size+1),starts:0,ends:0,usageRecords:0,uniqueResponses:0,
      models:[],sumMatchesTurn:null}
    turns.set(key,{row,total:0})
    stats.turns.push(row)
  }
  return turns.get(key)
}
function observe(line) {
  // Ignore message and tool records. Never print the input line on parse failure.
  if (!/^\s*\{\s*"timestamp"\s*:\s*"[^"]+"\s*,\s*(?:"ordinal"\s*:\s*\d+\s*,\s*)?"type"\s*:\s*"(?:event_msg|token_usage_record)"/.test(line)) return
  let event
  try {event = JSON.parse(line)} catch {stats.invalidLines = (stats.invalidLines ?? 0)+1;return}
  const data = event.payload
  if (event.type==='event_msg' && data?.type==='model_rerouted') stats.reroutes++
  if (!data?.turn_id) return
  if (event.type === 'event_msg') {
    if (data.type==='task_started') turnKey(data.turn_id).row.starts++
    if (data.type==='task_complete') turnKey(data.turn_id).row.ends++
    return
  }
  if (data.thread_id !== thread) return
  const group = turnKey(data.turn_id)
  const {row} = group
  row.usageRecords++
  if (!data.response_id || responses.has(data.response_id)) return
  responses.add(data.response_id)
  row.uniqueResponses++
  const requested = model(data.model)
  if (requested && !row.models.includes(requested)) row.models.push(requested)
  const item = usage(data.usage), total = usage(data.turn_token_usage)
  group.total += item?.total ?? NaN
  row.sumMatchesTurn = Number.isSafeInteger(total?.total) && group.total === total.total
}
async function run() {
  if (!/^[0-9a-f-]{36}$/i.test(thread ?? '')) throw new Error('thread-required')
  const db = new DatabaseSync(join(root,'state_5.sqlite'),{readOnly:true})
  let record
  try {
    record = db.prepare('SELECT rollout_path, cli_version, project_id IS NOT NULL AS linked, cwd FROM threads WHERE id=?').get(thread)
  } finally {db.close()}
  if (!record) throw new Error('thread-not-found')
  const normalize = path=>resolve(path.replace(/^\\\\\?\\/,'')).toLowerCase()
  if (normalize(record.cwd)!==normalize(process.cwd())) throw new Error('other-workspace')
  const file = realpathSync(record.rollout_path)
  const segment = relative(realpathSync(join(root,'sessions')),file)
  if (segment.startsWith('..') || isAbsolute(segment) || !segment.endsWith('-'+thread+'.jsonl')) throw new Error('unexpected-source')
  stats.cwdMatched = true
  stats.projectLinked = !!record.linked
  stats.cliVersion = /^[0-9a-z.-]{1,50}$/i.test(record.cli_version) ? record.cli_version : null
  stats.reroutes = 0
  const fd = openSync(file,'r')
  let rest = '', pos = 0
  const buf = Buffer.alloc(65536), decoder = new StringDecoder('utf8')
  function pull() {
    const size = fstatSync(fd).size
    if (size < pos) throw new Error('changed-file')
    while (pos<size) {
      const n = readSync(fd,buf,0,Math.min(buf.length,size-pos),pos)
      if (!n) break
      pos += n
      const lines = (rest+decoder.write(buf.subarray(0,n))).split('\n')
      rest = lines.pop()
      if (rest.length>32*1024*1024) throw new Error('oversize')
      for (const line of lines) observe(line)
    }
  }
  try {
    pull()
    const baseline = responses.size
    const seconds = Number(process.argv[2] ?? '0')
    if (!Number.isSafeInteger(seconds) || seconds<0 || seconds>120) throw new Error('invalid-duration')
    for(let i=0;i<seconds;i++) {
      await delay(1000)
      pull()
    }
    stats.newResponseIds = responses.size-baseline
    stats.uniqueResponses = responses.size
    if (turns.size===0) throw new Error('empty-or-incompatible')
    stats.lastObservation = timestamp(Date.now())
  } finally {closeSync(fd)}
  console.log(JSON.stringify(stats,null,2))
}
run().catch(()=>{console.error('Desktop probe needs the current Codex workspace, session and a compatible local schema.');process.exitCode=1})
