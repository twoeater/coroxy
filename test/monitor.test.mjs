import assert from 'node:assert/strict'
import test from 'node:test'
import {randomBytes} from 'node:crypto'
import {Stats,cutoff,price,title,billingTier,tierName} from '../monitor/store.mjs'
import {DatabaseSync} from 'node:sqlite'
import {mkdtempSync,unlinkSync,rmdirSync} from 'node:fs'
import {join} from 'node:path'
import {tmpdir} from 'node:os'
import {History} from '../monitor/history.mjs'
import {Collector} from '../monitor/engine.mjs'

const d=(y,m,day=1)=>new Date(y,m-1,day).getTime()
const clock=d(2026,12,6)
const session=()=>{
 const s=new Stats(':memory:',randomBytes(32),()=>clock)
 const chat=s.id('codex','thread'),id=s.id('response','response'),turn=s.id('turn','thread/turn')
 s.chat(chat,'Codex','workspace',chat,null)
 const h=new History(s,'')
 const c=new Collector(s)
 const event=(type,payload)=>h.observe('thread',chat,{type,timestamp:new Date(clock-900).toISOString(),payload:{turn_id:'turn',...payload}})
 const log=()=>{event('event_msg',{type:'task_started',started_at:clock-9000})
 event('token_usage_record',{model:'gpt-6.3-astra',response_id:'response',thread_id:'thread',usage:{input_tokens:2000,output_tokens:70,cached_input_tokens:400,cache_write_input_tokens:0}})}
 const wire=()=>{c.feed({type:'call',ref:id,at:clock-4200,state:'live',actual:'gpt-6.3-astra'})
 c.feed({type:'call',ref:id,at:clock-1000,state:'done',actual:'gpt-6.3-astra',inp:2000,out:70,cache:400,writes:0})}
 return {s,chat,id,turn,c,h,log,wire,event}
}
test('calendar retention spans year boundaries, leap year and tick after midnight',()=>{
 assert.equal(cutoff(d(2027,2,28)),d(2026,11))
 assert.equal(cutoff(d(2024,5,31)),d(2024,2))
 const {s,chat,turn}=session()
 s.put({id:turn,chat,kind:'turn',state:'done',start:d(2026,9,1)})
 s.put({id:s.id('turn','before'),chat,kind:'turn',state:'done',start:d(2026,9,1)-1})
 assert.equal(s.q('select count(*) n from events').get().n,1)
 s.now=()=>d(2027,1,1);s.prune()
 assert.equal(s.q('select count(*) n from events').get().n,0)
 assert.equal(s.q('select count(*) n from chats').get().n,0)
 s.close()
})
test('a live call is attached by response ID with no double count in either order',()=>{
 for(const first of ['log','wire']){
  const x=session(),{s,id,chat,turn}=x
  x[first]();x[first==='log'?'wire':'log']();x.log()
  const row=s.get(id)
  assert.equal(row.parent,turn);assert.equal(row.chat,chat)
  assert.equal(row.finish-row.start,3200)
  assert.equal(row.cost,.01576)
  assert.equal(s.q("select count(*) n from presentation where kind='call'").get().n,1)
  assert.equal(row.conflict,0);s.close()
 }
})
test('an unrelated simultaneous response stays unassigned, conflicts are unpriced',()=>{
 const {s,wire,log,c,id}=session();wire();log()
 const other=s.id('response','unrelated')
 c.feed({type:'call',ref:other,at:clock-50,state:'live'})
 assert.equal(s.get(other).parent,null)
 c.feed({type:'call',ref:id,at:clock-20,state:'done',out:999})
 assert.equal(s.get(id).conflict,1);assert.equal(s.get(id).cost,null)
 s.close()
})
test('pricing charges cached input once, never fabricates tokens and uses long rates only above 272k',()=>{
 const t={requested:'gpt-6.3-astra',inp:272000,cache:1000,out:1000,writes:0}
 assert.equal(price(t),2.2084)
 assert.equal(price({...t,inp:272001}),4.396816)
 assert.equal(price({...t,actual:'gpt-unpriced'}),null)
 for(const patch of [{out:null},{cache:300000},{writes:null},{writes:1},{conflict:true}])assert.equal(price({...t,...patch}),null)
 assert.equal(price({...t,requested:'gpt-6-astra'}),2.761)
})
test('use the reported service tier before request and turn values, independent of reasoning effort',()=>{
 const base={actual:'gpt-6.3-astra',inp:2000,out:70,cache:400,writes:0}
 assert.equal(price({...base,effort_report:'max'}),.01576)
 assert.equal(tierName('priority'),'fast')
 assert.equal(billingTier({tier_request:'auto'}),null)
 assert.equal(billingTier({tier_request:'auto',tier_turn:'fast'}),null)
 assert.equal(billingTier({tier_report:'auto',tier_request:'priority'}),'fast')
 assert.equal(billingTier({tier_request:'off',tier_turn:'fast'}),null)
 assert.equal(price({...base,tier_request:'priority'}),.03152)
 assert.equal(price({...base,tier_report:'fast',tier_request:'default'}),.03152)
 assert.equal(price({...base,tier_report:'default',tier_request:'fast'}),.01576)
 assert.equal(price({...base,tier_turn:'fast'}),.03152)
 assert.equal(price({...base,tier_report:'flex'}),.00788)
 assert.equal(price({...base,tier_report:'ultrafast'}),null)
 assert.equal(price({...base,actual:'gpt-6.2-astra',tier_report:'ultrafast'}),.04728)
 assert.equal(price({...base,actual:'gpt-6.2-astra',tier_report:'ultrafast',start:Date.parse('2027-03-01T08:00:00Z')}),.09456)
})
test('retain turn, requested and reported values across either ingestion order without cross-turn leakage',()=>{
 for(const first of ['log','wire']){
  const {s,c,event,log,id,turn}=session()
  const history=()=>{event('turn_context',{model:'gpt-6.3-astra',effort:'max',service_tier:'priority'});log()}
  if(first==='log')history()
  c.feed({type:'call',ref:id,at:clock-4200,state:'live',effort_request:'xhigh',tier_request:'priority'})
  assert.equal(s.get(id).tier_request,'priority')
  c.feed({type:'call',ref:id,at:clock-1000,state:'done',effort_report:'high',tier_report:'default',actual:'gpt-6.3-astra',inp:2000,out:70,cache:400,writes:0})
  if(first==='wire')history()
  s.put({id,effort_request:'SENSITIVE',tier_report:'credential',effort_report:{text:'SENSITIVE'}})
  const r=s.get(id)
  s.put({id,effort_report:'persistent'})
  assert.equal(s.get(id).effort_report,'persistent')
  assert.equal(s.get(turn).effort_turn,'max')
  assert.deepEqual([r.effort_turn,r.effort_request,r.effort_report],['max','xhigh','high'])
  assert.deepEqual([r.tier_turn,r.tier_request,r.tier_report],['priority','priority','default'])
  assert.equal(r.cost,.01576)
  event('token_usage_record',{turn_id:'other',thread_id:'thread',response_id:'two',usage:{}})
  const other=s.get(s.id('response','two'))
  assert.equal(other.effort_turn,null);assert.equal(other.tier_turn,null)
  s.close()
 }
})
test('v1 database upgrades in place twice, keeping the old row unknown',()=>{
 const folder=mkdtempSync(join(tmpdir(),'coroxy-schema-')),path=join(folder,'stats.sqlite')
 const db=new DatabaseSync(path),key=randomBytes(32)
 db.exec("CREATE TABLE events(id TEXT PRIMARY KEY,parent TEXT,chat TEXT,kind TEXT,state TEXT,start INTEGER,finish INTEGER);")
 db.prepare("INSERT INTO events VALUES('test',NULL,'chat','call','done',?,?)").run(clock-3000,clock)
 db.close()
 try{
  for(let run=0;run<2;run++){
   const s=new Stats(path,key,()=>clock)
   try{
    assert.equal(s.get('test').state,'done')
    assert.equal(s.get('test').effort_turn,null)
    assert.equal(s.get('test').tier_report,null)
    assert.equal(s.q("select count(*) n from pragma_table_info('presentation') where name like 'effort_%' or name like 'tier_%'").get().n,6)
   }finally{s.close()}
  }
 }finally{unlinkSync(path);rmdirSync(folder)}
})
test('turn model fallback never becomes a reported model and only explicit rerouting marks a change',()=>{
 const {s,event,id,turn}=session()
 event('event_msg',{type:'task_started',started_at:clock-6000})
 event('turn_context',{model:'gpt-6-astra'})
 event('token_usage_record',{response_id:'response',thread_id:'thread',usage:{input_tokens:100,output_tokens:40,cached_input_tokens:0,cache_write_input_tokens:0}})
 assert.equal(s.get(id).actual,null);assert.equal(s.get(id).requested,null);assert.equal(s.get(id).context,'gpt-6-astra')
 assert.equal(s.get(id).cost,.003);assert.equal(s.get(turn).routed,0)
 event('event_msg',{type:'model_rerouted',from_model:'gpt-6-astra',to_model:'gpt-6.3-astra'})
 assert.equal(s.get(turn).routed,1)
 s.close()
})
test('an ordinary chat has no invented call, token count, cost or false stop signal',()=>{
 const {s,c,id,chat}=session()
 c.feed({ref:id,type:'chat',at:clock-5000,state:'live',requested:'auto',text:'NEVER_SAVE'})
 c.feed({ref:id,type:'chat',at:clock-4000,conversation:chat,actual:'gpt-6-2',heading:'작업 요약',token:'secret'})
 c.feed({ref:id,type:'chat',at:clock-1000,state:'lost'})
 const r=s.get(id)
 assert.equal(r.kind,'turn');assert.equal(r.state,'lost');assert.equal(r.finish-r.start,4000)
 assert.equal(r.cost,null);assert.equal(r.out,null);assert.equal(r.heading,'작업 요약')
 assert.ok(!JSON.stringify(r).includes('NEVER_SAVE'))
 assert.equal(title('https://sensitive'),null);assert.equal(title('email@example.com'),null)
 s.close()
})
