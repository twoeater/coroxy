import {DatabaseSync} from 'node:sqlite'
import {join,basename,normalize,relative,isAbsolute} from 'node:path'
import {openSync,closeSync,readSync,realpathSync,fstatSync} from 'node:fs'
import {name,title,number,effort,tier} from './store.mjs'

const uuid=v=>typeof v==='string'&&/^[a-fA-F0-9-]{36}$/.test(v)
const short=v=>typeof v==='string'&&/^[a-zA-Z0-9_-]{1,180}$/.test(v)
function source(path){
  const db=new DatabaseSync(path,{readOnly:true})
  db.exec('PRAGMA query_only=ON;PRAGMA trusted_schema=OFF;PRAGMA busy_timeout=150')
  return db
}
const mapState={completed:'done',failed:'error',interrupted:'stopped',inProgress:'live',cancelled:'stopped'}
const ms=v=>number(v)==null?null:v<1e11?v*1000:v
const limit=1024*512
export class History{
  constructor(store,home){this.s=store;this.home=home;this.files=new Map();this.contexts=new Map();this.last=0;this.failed=0}
  catalog(){
    const s=this.s,people=new Map(),aliases=new Map()
    const state=source(join(this.home,'state_5.sqlite'))
    try{
      const list=state.prepare("SELECT id,cwd,project_id,rollout_path, CASE WHEN name IS NOT NULL AND name IS NOT first_user_message THEN name END label FROM threads WHERE updated_at>=? ORDER BY updated_at DESC").all(Math.floor(s.floor/1000))
      for(const c of list){
        if(!uuid(c.id))continue
        const id=s.id('codex',c.id)
        const folder=normalize(String(c.cwd||'').replace(/^\\\\\?\\/,''))
        const group=s.id('workspace',c.project_id||folder.toLowerCase())
        const project=c.project_id?'프로젝트 '+group.slice(0,6):title(basename(folder))||'작업 폴더 미상'
        people.set(c.id,{id,project,group,label:title(c.label)})
        const suffix=basename(c.rollout_path).match(/-([a-f0-9-]{36})_([a-f0-9-]{36})\.jsonl$/i)
        if(suffix?.[1]===c.id)aliases.set(suffix[2],c.id)
        if(this.files.get(c.id)?.source!==c.rollout_path){
          try{
            const path=realpathSync(c.rollout_path).replace(/^\\\\\?\\/,'')
            const permitted=['sessions','archived_sessions'].some(n=>{
              const rel=relative(join(this.home,n),path)
              return !rel.startsWith('..')&&!isAbsolute(rel)&&(rel.endsWith('-'+c.id+'.jsonl')||suffix?.[1]===c.id)
            })
            if(permitted)this.files.set(c.id,{id,path,source:c.rollout_path,offset:0,carry:Buffer.alloc(0),skip:false})
          }catch{}
        }
      }
    }finally{state.close()}
    for(const key of this.files.keys())if(!people.has(key))this.files.delete(key)
    let turns=[],history
    try{
      history=source(join(this.home,'thread_history_1.sqlite'))
      turns=history.prepare('SELECT thread_id,turn_id,status,started_at,completed_at FROM thread_turns WHERE started_at>=? ORDER BY started_at').all(Math.floor(s.floor/1000))
      s.health('turns','ok')
    }catch{s.health('turns','unknown')}finally{history?.close()}
    s.transaction(()=>{
      for(const [key,c] of people)if(this.files.has(key))s.chat(c.id,'Codex',c.project,c.group,c.label)
      const added=new Set()
      for(const t of turns){
        const key=people.has(t.thread_id)?t.thread_id:aliases.get(t.thread_id)
        const c=people.get(key)
        if(!c||!short(t.turn_id))continue
        if(!added.has(c.id)){s.chat(c.id,'Codex',c.project,c.group,c.label);added.add(c.id)}
        const id=s.id('turn',key+'/'+t.turn_id)
        const old=s.get(id)
        const state=mapState[t.status]||'unknown'
        const start=ms(t.started_at),finish=ms(t.completed_at)
        if(old&&(old.state===state||(state==='live'&&old.finish)))continue
        s.put({id,chat:c.id,kind:'turn',start:old?.start??start,finish:old?.finish??finish,state})
      }
    })
    s.health('history','ok')
    this.last=s.now()
  }
  read(thread,f){
    const fd=openSync(f.path,'r')
    try{
      const size=fstatSync(fd).size
      if(size<f.offset){f.offset=0;f.carry=Buffer.alloc(0);f.skip=false}
      if(size===f.offset)return
      // At most 4 MiB per file per tick. Never retain partial giant tool outputs.
      const end=Math.min(size,f.offset+4*1024*1024)
      const buf=Buffer.alloc(128*1024)
      const batch=[]
      while(f.offset<end){
        const n=readSync(fd,buf,0,Math.min(buf.length,end-f.offset),f.offset)
        if(!n)break
        f.offset+=n
        let from=0
        while(from<n){
          const next=buf.subarray(0,n).indexOf(10,from)
          const piece=buf.subarray(from,next<0?n:next)
          if(f.carry.length+piece.length>limit)f.skip=true
          if(!f.skip)f.carry=Buffer.concat([f.carry,piece])
          if(next<0)break
          if(!f.skip){
            const head=f.carry.subarray(0,220).toString()
            if(/^\s*\{\s*"timestamp"\s*:\s*"[^"]+"\s*,\s*(?:"ordinal"\s*:\s*\d+\s*,\s*)?"type"\s*:\s*"(token_usage_record|event_msg|turn_context)"/.test(head)){
              if(head.includes('token_usage_record')||head.includes('turn_context')||/"type"\s*:\s*"(task_started|task_complete|turn_aborted|model_rerouted)"/.test(head)){
                try{batch.push(JSON.parse(f.carry.toString()))}catch{}
              }
            }
          }
          f.skip=false;f.carry=Buffer.alloc(0);from=next+1
        }
      }
      if(batch.length)this.s.transaction(()=>{for(const item of batch)this.observe(thread,f.id,item)})
    }finally{closeSync(fd)}
  }
  observe(thread,chat,item){
    const s=this.s,p=item.payload,at=Date.parse(item.timestamp)
    if(!p||!short(p.turn_id)||!Number.isFinite(at)||at<s.floor||at>s.now()+300000)return
    const id=s.id('turn',thread+'/'+p.turn_id)
    if(item.type==='turn_context'){
      const settings=p.collaboration_mode?.settings
      const modes={
        effort_turn:effort(p.effort)??effort(p.reasoning_effort)??effort(settings?.reasoning_effort),
        tier_turn:tier(p.service_tier)??tier(p.serviceTier)??tier(settings?.service_tier)
      }
      this.contexts.set(id,{context:name(p.model),...modes})
      if(s.get(id))s.put({id,...modes})
      if(this.contexts.size>8192)this.contexts.delete(this.contexts.keys().next().value)
      return
    }
    const prev=s.get(id)
    const ctx=this.contexts.get(id)
    const modes={effort_turn:ctx?.effort_turn,tier_turn:ctx?.tier_turn}
    if(item.type==='event_msg'){
      if(p.type==='task_started')s.put({id,chat,kind:'turn',state:prev?.finish?prev.state:'live',start:ms(p.started_at)??at,...modes})
      if(p.type==='task_complete'||p.type==='turn_aborted'){
        s.put({id,chat,kind:'turn',state:p.type==='task_complete'?'done':'stopped',start:ms(p.started_at),...modes,
          finish:ms(p.completed_at)??at})
      }
      if(p.type==='model_rerouted')s.put({id,chat,kind:'turn',start:prev?.start??at,state:prev?.state??'unknown',routed:1,requested:name(p.from_model),actual:name(p.to_model)})
      return
    }
    if(item.type!=='token_usage_record'||p.thread_id!==thread||!short(p.response_id))return
    if(!prev)s.put({id,chat,kind:'turn',state:'unknown',finish:at,...modes})
    const cid=s.id('response',p.response_id),old=s.get(cid),u=p.usage??{}
    s.put({id:cid,chat,parent:id,kind:'call',state:'done',requested:name(p.model),...ctx,
      effort_request:old?.effort_request??effort(p.reasoning_effort)??effort(p.reasoning?.effort),
      tier_request:old?.tier_request??tier(p.requested_service_tier),
      tier_report:old?.tier_report??tier(p.service_tier),
      finish:old?.wire&&old.finish?old.finish:at,inp:number(u.input_tokens),out:number(u.output_tokens),
      cache:number(u.cached_input_tokens),writes:number(u.cache_write_input_tokens),reason:number(u.reasoning_output_tokens)})
  }
  tick(){
    const s=this.s
    if(s.now()-this.last>12000||this.last===0){
      try{this.catalog()}catch{this.last=s.now();s.health('history','unknown')}
    }
    let errors=0
    for(const [thread,f] of this.files){
      try{this.read(thread,f)}catch{errors++;this.files.delete(thread)}
    }
    this.failed+=errors
    s.health('files',this.files.size);s.health('fileErrors',this.failed)
  }
}
