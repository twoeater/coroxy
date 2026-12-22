import {Stats} from '../monitor/store.mjs'
import {randomBytes} from 'node:crypto'
import {join,resolve} from 'node:path'
import {mkdirSync} from 'node:fs'
import {spawnSync} from 'node:child_process'
const root=resolve('.probe-tmp'),dir=resolve('output')
mkdirSync(root,{recursive:true});mkdirSync(dir,{recursive:true})
const db=join(root,'demo-'+Date.now()+'.sqlite')
const s=new Stats(db,randomBytes(32))
for(const col of ['compact','engine_us','engine_calls','ttft_ms','item_start','item_finish','ctx_before','ctx_after','ctx_limit','window_no','phase'])
  s.db.exec('ALTER TABLE events ADD COLUMN '+col+(col==='phase'?' TEXT':' INTEGER'))
const groups=['개발 도구','마케팅','일반 채팅','고객 지원','디자인 시스템','품질 검증','데이터 분석','연구 자료']
const labels=['API 응답 시간 점검','작업 대기열 예외 처리','주간 캠페인 결과 요약','문장 표현 다듬기','검색 인덱스 구축','메뉴 구성 검토','오류 안내 문구 점검','결제 단계 확인','설문 결과 분석','서버 상태 모니터링','설계 초안','코드 리뷰 요청','배포 일정 정리','로그 통계 집계','이전 버전 호환성 확인','접근성 검토']
const now=Date.now()
for(let i=0;i<34;i++){
 const j=i%labels.length
 const chat=s.id('chat',j)
 const project=groups[j<2?0:j===3?2:j%groups.length]
 const regular=j===3
 s.chat(chat,regular?'ChatGPT':'Codex',project,s.id('project',project),labels[j])
 const start=now-i*287000-45000
 const id=s.id('turn',i),state=i===0?'live':i===6?'stopped':'done'
 s.put({id,kind:'turn',chat,start,state,finish:i===0?null:start+3452+i*380,wire:regular?1:0,
   actual:regular?'gpt-6-2':null,requested:regular?'auto':null})
 if(regular)continue
 const model=i%3===0?'gpt-6.2-sol':i%5===1?'gpt-6.1-terra':'gpt-6.3-astra'
 for(let k=0;k<i%3+1;k++){
   const st=start+k*1010
   const effort=['xhigh','medium','max','low','high','medium','low'][i%7]
   const mode=i%7===2?{effort_turn:effort}:{
     effort_turn:effort,effort_request:effort,effort_report:i%7===5?null:effort,
     tier_request:i%7===1?'default':'priority',
     tier_report:i%7===5?'auto':i%7===1||i%7===6||(i%7===4&&k===1)?'default':'fast'}
   s.put({id:s.id('response',i+'-'+k),parent:id,chat,start:st,state:'done',kind:'call',
     ...mode,
     finish:st+962,first:st+123,inp:1800+i*1085,out:22+i*3,cache:1455,writes:0,reason:i*2,
     actual:i%7===2?null:model,wire:i%7===2?0:1,requested:i===4?'gpt-6.2-sol':model,routed:i===5?1:0})
   if(i%7!==2)s.q('UPDATE events SET engine_us=?,engine_calls=1,phase=? WHERE id=?')
     .run(610000+i*18303,k===i%3?'final_answer':'tool',s.id('response',i+'-'+k))
 }
 if(i%10===0){
   const rid=s.id('response','compact-'+i)
   s.put({id:rid,parent:id,chat,kind:'call',start:start+3200,finish:start+43100,state:'done',
     inp:241500,out:2894,cache:231230,writes:0,reason:0,requested:'gpt-6.3-astra',effort_turn:'max'})
   s.q('UPDATE events SET compact=1,ctx_before=242886,ctx_after=29920,ctx_limit=258400,window_no=? WHERE id=?').run(i+1,rid)
 }
}
s.health('regular','ready');s.beat();s.close()
const r=spawnSync(resolve('release/Coroxy/Coroxy.exe'),['--preview',db,join(dir,'Coroxy-Preview.png')],{windowsHide:true,timeout:18000})
console.log({preview:r.status,error:r.stderr?.toString().slice(0,320)})
if(r.status!==0)process.exitCode=1
