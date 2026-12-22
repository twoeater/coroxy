import {readFileSync} from 'node:fs'
import {assessCodex,assessChat,decide} from './assess.mjs'
const read = name=>JSON.parse(readFileSync(new URL('../evidence/'+name+'.json',import.meta.url),'utf8'))
const codex = assessCodex(read('codex'))
const chat = assessChat(read('chatgpt'))
const control = assessCodex(read('control'))
const desktop = read('desktop')
const complete = desktop.turns.filter(t=>t.ends===1)
const verdict = decide(codex,chat)

console.log('Coroxy · 1단계 실측 재검산 · UTC')
console.table(codex.calls.map(c=>({
  turn:c.turn,call:c.request,attempt:c.attempt,start:c.start.slice(11,23),end:c.end.slice(11,23),
  status:c.status,requested:c.requestedModel,responseModel:c.responseModel??'—',
  input:c.usage?.input??'—',output:c.usage?.output??'—',TPS:c.tps??'—'
})))
console.log('Codex 내장 서버에서 양방향 연결 %d개를 관측했습니다.',codex.bidirectional)
console.log('Codex 대조군에서 훅으로 식별한 호출이 %d건입니다.',control.calls.length)
console.log('데스크톱의 완료 턴 %d개에 응답 ID %d개가 있습니다.',complete.length,complete.reduce((sum,t)=>sum+t.uniqueResponses,0))
console.table(chat.rows.map(r=>({
  trial:r.id,reported:r.scenario,history:r.status,observations:r.observations,active:r.active,
  liveTurn:r.liveTurns,linkedCalls:r.linkedCount
})))
console.log(verdict.mayContinue?'두 경로의 실시간 호출을 확인했습니다.':'다음 단계 보류 · 실시간 호출을 확인하지 못한 경로는 '+verdict.blockers.join(', ')+'입니다.')
