import {DatabaseSync} from 'node:sqlite'
import {createHmac,randomBytes} from 'node:crypto'
import {join} from 'node:path'
import {mkdirSync,readFileSync,writeFileSync,existsSync,lstatSync} from 'node:fs'

// Local calendar months. No fixed 90-day approximation.
export function cutoff(now=Date.now()){
  const d=new Date(now)
  return new Date(d.getFullYear(),d.getMonth()-3,1).getTime()
}
export const number=v=>Number.isSafeInteger(v)&&v>=0?v:null
export const name=v=>typeof v==='string'&&/^(gpt-|chatgpt-|o[0-9]|codex|auto$|default$|openai-)[A-Za-z0-9_.:-]{0,80}$/.test(v)?v:null
export function title(v){
  return typeof v==='string'&&v.length<=90&&!/[\u0000-\u001f\u007f\u202a-\u202e\u2066-\u2069]|(?:https?:\/\/|[a-z]:\\|sk-[\w-]{10}|bearer\s)|[\w.+-]+@[\w.-]+/i.test(v)?v.trim().slice(0,72)||null:null
}
// Per-request facts only. Never fill missing values from today's global settings.
const efforts=new Set(['none','minimal','low','medium','high','xhigh','max','ultra','persistent','light','standard','extended','heavy'])
const tiers=new Set(['auto','default','standard','priority','fast','ultrafast','flex','batch','off'])
function pick(v,allowed){
  const token=typeof v==='string'&&v.length<20?v.toLowerCase():''
  return allowed.has(token)?token:null
}
export const effort=v=>pick(v,efforts)
export const tier=v=>pick(v,tiers)
export function tierName(value){
  const v=tier(value)
  return v==='priority'?'fast':v==='default'?'standard':v
}
export function billingTier(row){
  const report=tierName(row.tier_report)
  for(const value of [report==='auto'?null:report,row.tier_request,row.tier_turn]){
    const v=tierName(value)
    if(v)return v==='auto'||v==='off'?null:v
  }
  return null
}
// Standard USD / million text tokens. Cached input is included in input.
// https://developers.openai.com/api/docs/pricing  2026-12-22
const rates={
  'gpt-6-astra':[[10,1,50],[20,2,75]],'gpt-6.2-astra':[[8,.4,40],[16,.8,60]],
  'gpt-6.3-astra':[[8,.4,40],[16,.8,60]],'gpt-6.2-sol':[[2,.1,10],[4,.2,15]],
  'gpt-6.1-terra':[[1,.05,5],[2,.1,7.5]],'gpt-6-luna':[[.1,.01,.5],[.2,.02,.75]]
}
export function price(row){
  const {actual,requested,inp,out,cache,writes,conflict}=row
  const id=actual??requested
  if(conflict||!Object.hasOwn(rates,id)||[inp,out,cache].some(x=>number(x)===null)||cache>inp||writes!==0)return null
  const [fresh,read,output]=rates[id][inp>272000?1:0]
  const plan=billingTier(row)
  if(plan==='ultrafast'&&!['gpt-6.2-astra','gpt-6.2-sol'].includes(id))return null
  let factor=1
  if(plan==='fast')factor=2
  if(plan==='flex'||plan==='batch')factor=0.5
  if(plan==='ultrafast')factor=(row.start??row.finish)>=Date.parse('2027-03-01T00:00:00-08:00')?6:3
  return Math.round(((inp-cache)*fresh+cache*read+out*output)*factor*100)/1e8
}
export function directory(root){
  mkdirSync(root,{recursive:true})
  if(lstatSync(root).isSymbolicLink())throw new Error('unsafe-directory')
  const path=join(root,'identity.bin')
  if(!existsSync(path))writeFileSync(path,randomBytes(32),{flag:'wx',mode:0o600})
  if(lstatSync(path).isSymbolicLink())throw new Error('unsafe-key')
  const key=readFileSync(path)
  if(key.length!==32)throw new Error('invalid-key')
  return key
}
export const tag=(key,kind,v)=>createHmac('sha256',key).update(kind+':'+v).digest('hex').slice(0,32)
const modeFields=['effort_request','effort_report','effort_turn','tier_request','tier_report','tier_turn']
const fields=['id','parent','chat','kind','state','start','finish','first','requested','actual','routed','inp','out','cache','writes','reason','wire','conflict','cost','heading','context',...modeFields]
const states=new Set(['live','done','error','stopped','lost','unknown','partial'])
export class Stats{
  constructor(path,key,clock=Date.now){
    this.key=key;this.now=clock;this.db=new DatabaseSync(path);this.revision=Date.now();this.floor=cutoff(clock())
    this.db.exec("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=3000; PRAGMA secure_delete=ON; PRAGMA temp_store=MEMORY")
    this.db.exec(`
      CREATE TABLE IF NOT EXISTS chats(id TEXT PRIMARY KEY,app TEXT NOT NULL,project TEXT NOT NULL,groupkey TEXT NOT NULL,label TEXT);
      CREATE TABLE IF NOT EXISTS events(id TEXT PRIMARY KEY,parent TEXT,chat TEXT NOT NULL,kind TEXT NOT NULL,state TEXT NOT NULL,
        start INTEGER,finish INTEGER,first INTEGER,requested TEXT,actual TEXT,routed INTEGER DEFAULT 0,
        inp INTEGER,out INTEGER,cache INTEGER,writes INTEGER,reason INTEGER,wire INTEGER DEFAULT 0,
        conflict INTEGER DEFAULT 0,cost REAL,heading TEXT,context TEXT);
      CREATE INDEX IF NOT EXISTS events_turn ON events(parent);
      CREATE INDEX IF NOT EXISTS events_time ON events(start,finish);
      CREATE INDEX IF NOT EXISTS events_chat ON events(chat);
      CREATE TABLE IF NOT EXISTS health(k TEXT PRIMARY KEY,v TEXT);
      CREATE VIEW IF NOT EXISTS presentation AS
      SELECT e.*,c.app,c.project,c.groupkey,c.label FROM events e JOIN chats c ON c.id=e.chat;
    `)
    const columns=new Set(this.db.prepare('PRAGMA table_info(events)').all().map(x=>x.name))
    this.transaction(()=>{
      for(const k of modeFields)if(!columns.has(k))this.db.exec('ALTER TABLE events ADD COLUMN '+k+' TEXT')
    })
    this.sql=new Map()
    this.db.exec("UPDATE events SET state='lost' WHERE state='live'; DELETE FROM health")
    this.prune(true)
  }
  q(sql){if(!this.sql.has(sql))this.sql.set(sql,this.db.prepare(sql));return this.sql.get(sql)}
  id(type,value){return tag(this.key,type,value)}
  transaction(fn){
    this.db.exec('BEGIN IMMEDIATE')
    try{const v=fn();this.db.exec('COMMIT');return v}catch(e){this.db.exec('ROLLBACK');throw e}
  }
  health(k,v){this.q('INSERT OR REPLACE INTO health VALUES(?,?)').run(k,String(v))}
  beat(){this.transaction(()=>{this.health('beat',this.now());this.health('revision',this.revision)})}
  prune(force=false){
    const floor=cutoff(this.now())
    if(!force&&floor===this.floor)return
    this.floor=floor
    this.transaction(()=>{
      this.q('DELETE FROM events WHERE coalesce(start,finish,0) < ?').run(floor)
      this.db.exec('DELETE FROM chats WHERE NOT EXISTS(SELECT 1 FROM events WHERE chat=chats.id)')
      this.db.exec("UPDATE events SET parent=NULL WHERE parent IS NOT NULL AND NOT EXISTS (SELECT 1 FROM events p WHERE p.id=events.parent)")
    })
    this.revision++
    this.db.exec('PRAGMA wal_checkpoint(TRUNCATE)')
  }
  chat(id,app,project,groupkey,label){
    if(!/^[a-f0-9]{32}$/.test(id)||!['Codex','ChatGPT'].includes(app)||!/^[a-f0-9]{32}$/.test(groupkey))return
    const changed=this.q('INSERT INTO chats VALUES(?,?,?,?,?) ON CONFLICT(id) DO UPDATE SET project=excluded.project,groupkey=excluded.groupkey,label=coalesce(excluded.label,chats.label) WHERE chats.project IS NOT excluded.project OR chats.groupkey IS NOT excluded.groupkey OR (excluded.label IS NOT NULL AND chats.label IS NOT excluded.label)').run(id,app,title(project)??app,groupkey,title(label)).changes
    if(changed)this.revision++
  }
  get(id){return this.q('SELECT * FROM events WHERE id=?').get(id)}
  put(update){
    if(!/^[a-f0-9]{32}$/.test(update.id))return
    const old=this.get(update.id)
    const row={...old}
    for(const k of fields)if(update[k]!=null)row[k]=update[k]
    for(const k of modeFields){
      const read=k.startsWith('effort_')?effort:tier
      row[k]=read(update[k])??read(old?.[k])
    }
    if(!row.chat||!/^[a-f0-9]{32}$/.test(row.chat)||!['turn','call'].includes(row.kind))return
    if(row.parent&&!/^[a-f0-9]{32}$/.test(row.parent))return
    if(old?.parent&&update.parent&&old.parent!==update.parent){row.conflict=1;row.parent=old.parent;row.chat=old.chat}
    if(old?.parent&&!update.parent)row.chat=old.chat
    if(old?.state==='done'&&update.state==='live')row.state=old.state
    for(const k of ['start','finish','first','inp','out','cache','writes','reason'])row[k]=number(row[k])
    if((row.start??row.finish??0)<this.floor||(row.start??row.finish)>this.now()+300000)return
    row.actual=name(row.actual);row.requested=name(row.requested);row.context=name(row.context);row.heading=title(row.heading)
    if(!states.has(row.state))row.state='unknown'
    row.routed=+!!row.routed;row.wire=+!!row.wire;row.conflict=+!!row.conflict
    if(old&&row.kind==='call'){
      for(const k of ['inp','out','cache','writes','reason'])if(old[k]!=null&&number(update[k])!=null&&old[k]!==update[k])row.conflict=1
      if(old.actual&&update.actual&&old.actual!==update.actual)row.conflict=1
    }
    if(row.finish&&row.start&&row.finish<row.start){row.conflict=1;row.start=null}
    row.cost=row.state==='done'&&row.kind==='call'?price({...row,requested:row.requested??row.context}):null
    if(old&&fields.every(k=>old[k]===(row[k]??null)))return
    this.q('INSERT OR REPLACE INTO events('+fields.join(',')+') VALUES('+fields.map(()=>'?').join(',')+')').run(...fields.map(k=>row[k]??null))
    this.revision++
  }
  close(){this.db.close()}
}
