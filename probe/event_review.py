"""Review local Codex probe journals. Optional history is scoped to this exact thread."""
from collections import Counter, defaultdict
from datetime import datetime
from html import escape
import json
import os
from pathlib import Path
import re
from statistics import median

from codex_events import Journal, number, obj, oldest_month, safe_model, tokens

ROOT = Path(__file__).resolve().parents[1] / "release" / "Coroxy-ProxyProbe"
UUID = r"[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}"
KEEP = {"ContextCompaction", "CommandExecution", "FileChange", "McpToolCall",
        "AgentMessage", "SubAgentActivity", "ImageView", "Extension"}


def selected(paths, floor):
    # Select only accounting and lifecycle records. Neither the message nor
    # replacement_history in a compaction record is copied to the journal.
    for path in paths:
        with path.open("rb") as stream:
            for line in stream:
                if not line.endswith(b"\n"):
                    break
                if not re.search(rb'"type"\s*:\s*"(?:compacted|token_usage_record|event_msg)"', line[:112]):
                    continue
                try:
                    entry = json.loads(line)
                    at = int(datetime.fromisoformat(entry["timestamp"].replace("Z", "+00:00")).timestamp()*1000)
                except (ValueError, KeyError, TypeError, UnicodeError, RecursionError):
                    continue
                if at >= floor:
                    yield at, entry.get("type"), obj(entry.get("payload"))


def local_summary(events, thread):
    """Match by IDs. Post-compaction total-only context readings are not usage."""
    calls, turns, compactions = {}, {}, {}
    items = Counter()
    prev = pending = None
    for at, kind, p in events:
        if p.get("thread_id", thread) != thread:
            continue
        turn = p.get("turn_id")
        if kind == "token_usage_record":
            rid = p.get("response_id")
            if rid and p.get("thread_id") == thread:
                calls[rid] = dict(at=at, turn=turn, model=safe_model(p.get("model")), **tokens(p.get("usage")))
            pending = None
        elif kind == "compacted":
            rid = p.get("compaction_response_id")
            call = calls.get(rid)
            last = obj(p.get("latest_token_usage_record"))
            if not rid or not call or last.get("response_id") != rid or not call["turn"]:
                pending = None
                continue
            pending = compactions[rid] = dict(at=at, window=number(p.get("window_number")), turn=call["turn"],
                input=call["input"], cached=call["cached"], output=call["output"], total=call["total"],
                model=call["model"], before=prev and prev["size"], capacity=prev and prev["capacity"])
            prev = None
        elif kind == "event_msg":
            signal = p.get("type")
            if signal == "token_count":
                info = obj(p.get("info"))
                last = obj(info.get("last_token_usage"))
                total = number(last.get("total_tokens"))
                if pending is not None and total and last.get("input_tokens") == last.get("output_tokens") == 0:
                    pending["after"] = total
                if total is not None:
                    prev = dict(size=total, capacity=number(info.get("model_context_window")))
            elif signal == "item_completed":
                item = obj(p.get("item"))
                name = item.get("type")
                if name in KEEP:
                    items[name] += 1
                if name == "AgentMessage" and item.get("phase") in ("commentary", "final_answer"):
                    items[item["phase"]] += 1
                if name == "ContextCompaction" and pending and turn == pending["turn"]:
                    start, end = number(p.get("started_at_ms")), number(p.get("completed_at_ms"))
                    if start and end and start <= pending["at"] <= end:
                        pending["duration_ms"] = end-start
                        pending["started_at_ms"] = start
                        pending["completed_at_ms"] = end
                    pending = None
            elif signal in ("task_complete", "turn_aborted") and turn:
                turns[turn] = dict(at=at, status=signal, duration_ms=number(p.get("duration_ms")),
                                   ttft_ms=number(p.get("time_to_first_token_ms")))
                pending = None
    return dict(calls=calls, turns=turns, items=items, compactions=compactions)


def read_current():
    thread = os.environ.get("CODEX_THREAD_ID", "")
    if not re.fullmatch(UUID, thread):
        return None
    sessions = Path(os.environ.get("CODEX_HOME") or Path.home()/".codex") / "sessions"
    paths = sorted(p for p in sessions.glob("*/*/*/*-"+thread+"*.jsonl")
                   if re.search("-"+thread+"(?:_"+UUID+r")?\.jsonl$", p.name)
                   and p.resolve().is_relative_to(sessions.resolve()) and not p.is_symlink())
    if not paths:
        return None
    start = int(oldest_month(datetime.now()).timestamp()*1000)
    return local_summary(selected(paths, start), thread)


def save_local(directory, history):
    log = Journal(directory, "local")
    try:
        log.write("snapshot", calls=len(history["calls"]), **history["items"])
        for turn, record in history["turns"].items():
            log.write("turn.end", turn=log.alias("turn", turn), **record)
        for rid, row in history["compactions"].items():
            details = dict(row, turn=log.alias("turn", row["turn"]))
            log.write("compacted", response=log.alias("response", rid), **details)
        return log.path
    finally:
        log.close()


def rows(path):
    with path.open("rb") as stream:
        for raw in stream:
            if not raw.endswith(b"\n") or len(raw)>8192:
                continue
            try:
                row = json.loads(raw)
            except (ValueError, UnicodeError, RecursionError):
                continue
            if isinstance(row, dict) and number(row.get("at")) and isinstance(row.get("event"), str):
                yield row


def wire_summary(paths, history):
    counts, kinds, completed, limit = Counter(), Counter(), [], None
    # Re-key only in memory. Matching IDs and times do not leave the machine.
    for path in paths:
        events = iter(rows(path))
        head = next(events, {})
        salt = head.get("salt")
        if not isinstance(salt, str) or not re.fullmatch("[a-f0-9]{32}", salt):
            continue
        log = Journal(path.parent, salt=salt)
        local = {log.alias("response", k): v for k, v in history["calls"].items()} if history else {}
        by_id = defaultdict(dict)
        for e in events:
            name = e["event"]
            if name == "response.other" and e.get("signal") in {"response.compaction.compacting",
                    "codex.response.metadata", "response.metadata", "responsesapi.websocket_timing"}:
                name = e["signal"]
            counts[name] += 1
            if name == "response.create" and e.get("compaction_trigger") is True:
                counts["input.compaction_trigger"] += 1
            if name == "codex.rate_limits" and "primary_pct" in e:
                limit = e
            ref = e.get("response")
            if not ref:
                continue
            linked = by_id[ref]
            if name == "response.created":
                linked["start"] = e["at"]
            elif name == "response.output_item.done":
                kind = e.get("phase") or e.get("item_type")
                if kind:
                    kinds[kind] += 1
                    if kind != "reasoning":
                        linked["kind"] = kind
            elif name == "responsesapi.websocket_timing":
                linked["timing"] = e
            elif name == "response.completed" and "end" not in linked:
                linked["end"] = e
                if e.get("output_compactions"):
                    linked["kind"] = "compaction"
                if ref in local:
                    compared = [f for f in ("input","output","cached","cache_write","reasoning","total")
                                if e.get(f) is not None and local[ref].get(f) is not None]
                    if {"input","output"}.issubset(compared):
                        linked["match"] = all(e[f] == local[ref][f] for f in compared)
                completed.append(linked)
    return dict(counts=counts, kinds=kinds, calls=completed, limit=limit)


def fmt(n):
    return f"{n:,}" if type(n) in (int, float) else "—"


def seconds(ms):
    return f"{ms/1000:.3f}" if type(ms) in (int, float) else "—"


def clock(at):
    return datetime.fromtimestamp(at/1000).strftime("%m/%d %H:%M:%S")


def table(titles, body):
    th = "".join(f"<th>{escape(title)}</th>" for title in titles)
    items = "".join("<tr>"+"".join(f"<td>{escape(str(cell))}</td>" for cell in row)+"</tr>" for row in body)
    return f'<div class="scroll"><table><thead><tr>{th}</tr></thead><tbody>{items}</tbody></table></div>'


def trials(paths):
    for path in paths:
        events = [r for r in rows(path) if r.get("phase") == "compact"]
        begin = next((r for r in events if r["event"]=="item/started" and r.get("item")=="contextCompaction"), None)
        end = next((r for r in events if r["event"]=="item/completed" and r.get("item")=="contextCompaction"), None)
        usage = next((r for r in events if r["event"]=="thread/tokenUsage/updated"), {})
        if begin and end and end["at"]>=begin["at"]:
            yield [clock(begin["at"]), seconds(end["at"]-begin["at"]), fmt(usage.get("input")),
                   fmt(usage.get("output")), fmt(usage.get("total")),fmt(usage.get("window"))]


def render(wire, local, samples=None):
    calls = wire["calls"]
    pairs = Counter(row.get("match") for row in calls)
    complete = [row for row in calls if row.get("timing", {}).get("critical_scope") == "response"
                and row["timing"].get("critical_coverage") == "complete"]
    when = datetime.now().astimezone().strftime("%Y-%m-%d %H:%M:%S %Z")
    parts = ['''<!doctype html><html lang="ko"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1"><title>Coroxy · Codex 이벤트 검토</title>
<style>
*{box-sizing:border-box}body{margin:0;background:#f3f6f9;color:#16293d;font:15px/1.65 "Malgun Gothic",sans-serif}
main{max-width:1220px;margin:auto;padding:38px 22px 64px}
header{background:#142b42;color:white;border-radius:16px;padding:26px 30px}header p{color:#bfcedd}
b{color:#68dfc2;letter-spacing:2px;font-size:13px}h1{margin:4px 0 0;font-size:30px}
h2{margin:30px 0 8px;font-size:21px}p{margin:6px 0 14px;color:#496176}
.summary{display:grid;grid-template-columns:repeat(auto-fit,minmax(140px,1fr));gap:12px;margin:16px 0}
.stat,.scroll,.bars,details{background:white;border:1px solid #dce4eb;border-radius:12px}
.stat,.bars,details{padding:16px 20px}.stat{color:#496176;font-size:13px}
strong{display:block;font-size:26px;font-variant-numeric:tabular-nums;color:#107265}
.scroll{overflow:auto;max-height:560px;margin:12px 0}table{width:100%;border-collapse:collapse;white-space:nowrap;font-size:13px}
td,th{font-variant-numeric:tabular-nums;text-align:right;padding:10px 13px;border-bottom:1px solid #e5ebf0}
th{background:#e7eef4;position:sticky;top:0;color:#365064}td:first-child,th:first-child{text-align:left}
tr:hover{background:#effaf8}.bar{display:grid;grid-template-columns:45px 1fr 150px;align-items:center;gap:12px;margin:7px 0}
.track{background:#eaf0f5;border-radius:6px}.pre{background:#a3bbd4;border-radius:6px}.post{background:#147e72;height:13px;border-radius:6px}
.bar span{font-size:13px;text-align:right;font-variant-numeric:tabular-nums}summary{cursor:pointer;font-weight:bold}
@media(max-width:600px){main{padding:14px 10px}header{padding:18px}.bar{grid-template-columns:30px 1fr 118px;gap:5px}}
</style></head><body><main><header><b>COROXY / CODEX</b><h1>채팅 이벤트 검토</h1>''',
             f"<p>{escape(when)} 기준 · 연결 로그와 분리한 메타데이터만 사용했습니다.</p></header>"]

    def stats(pairs):
        parts.append('<div class="summary">'+''.join(
            f'<div class="stat">{label}<strong>{val}</strong></div>' for label,val in pairs)+'</div>')

    stats([("프록시 완료 응답", fmt(len(calls))), ("현재 대화 사용량 일치", fmt(pairs[True])),
           ("사용량 불일치", fmt(pairs[False])), ("비교 자료 없음", fmt(pairs[None])),
           ("개별 처리 시간 확인", fmt(len(complete)))])
    parts.append("<p>프록시에는 임시 시험 대화도 포함됩니다. 응답 ID가 일치하는 현재 대화 기록만 토큰 수 대조에 썼습니다. "
                 "수집 도중에 추가한 항목은 초기 기록에서 빈칸으로 표시됩니다.</p>" if local else
                 "<p>Codex 대화 밖에서 실행해 프록시 기록만 표시합니다. 현재 대화의 기록은 Codex 안에서 생성할 수 있습니다.</p>")
    if local:
        comp = list(local["compactions"].values())
        durations = [r["duration_ms"] for r in comp if "duration_ms" in r]
        ttft = [row["ttft_ms"] for row in local["turns"].values() if row.get("ttft_ms") is not None]
        parts.append("<h2>현재 대화의 컨텍스트 압축</h2>")
        stats([("압축 횟수", fmt(len(comp))), ("누적 소요 시간", f'{sum(durations)/60_000:.1f}분' if durations else "—"),
               ("압축 출력 토큰", fmt(sum(r["output"] or 0 for r in comp))),
               ("턴 첫 토큰 중앙값", (seconds(median(ttft))+"초") if ttft else "—")])
        if comp:
            parts.append('<p>막대는 컨텍스트 한도 중 압축 전 크기(파랑)와 압축 직후 값(초록)을 보여 줍니다. '
                         '직후 값은 앱이 보고한 전체 크기입니다. 압축 호출의 입출력 토큰에 더하지 않습니다.</p><div class="bars">')
            for r in comp:
                if r.get("before") and r.get("after") and r.get("capacity"):
                    a, b = r["before"], r["after"]
                    parts.append(f'<div class="bar">#{fmt(r["window"])}<div class="track"><div class="pre" '
                                 f'style="width:{min(100,100*a/r["capacity"]):.2f}%"><div class="post" '
                                 f'style="width:{min(100,100*b/a):.2f}%"></div></div></div>'
                                 f'<span>{fmt(a)} → {fmt(b)}</span></div>')
            parts.append('</div>')
            parts.append(table(["완료 시각","구간","소요(초)","입력","캐시 포함분","출력","전후 변화","모델 기록"],
                ([clock(r["at"]),fmt(r.get("window")),seconds(r.get("duration_ms")),fmt(r["input"]),
                  fmt(r["cached"]),fmt(r["output"]),f'{100*(r["after"]/r["before"]-1):+.1f}%'
                  if r.get("after") and r.get("before") else "—",r["model"] or "—"] for r in comp)))
        parts.append(f'<p>현재 대화에서 사용량 기록 {len(local["calls"]):,}건, 종료 턴 {len(local["turns"]):,}건, '
                     f'첫 토큰 시각을 계산할 수 있는 턴 {len(ttft):,}건을 확인했습니다. '
                     '압축은 사용량 기록과 연결된 경우에만 포함하며, 모델명은 로컬 기록 기준입니다.</p>')
    parts.append("<h2>프록시에서 관측한 응답</h2>"
                 "<p>같은 연결에서 여러 응답이 올 수 있습니다. 응답별 처리 시간은 서버가 response 범위와 complete 상태를 함께 표시한 경우만 사용합니다. "
                 "관측 시간은 response.created부터 response.completed까지입니다. 엔진 평균 TPS는 추론 포함 출력 토큰을 엔진 경과 초로 나눈 값입니다. "
                 "턴 누적 엔진 호출 수는 합산하지 않습니다.</p>")
    quota = wire.get("limit")
    if quota:
        parts.append(f'<p>마지막 한도 이벤트의 기본 구간은 {fmt(quota.get("primary_window_minutes"))}분이며 '
                     f'사용률은 {fmt(quota["primary_pct"])}%입니다.</p>')
    def render_call(row):
        end, timing = row["end"], row.get("timing", {})
        one = timing if timing.get("critical_scope") == "response" and timing.get("critical_coverage") == "complete" else {}
        span = end["at"]-row["start"] if "start" in row and row["start"] < end["at"] else None
        wall = one.get("critical_engine_wall_ms")
        tps = f'{1000*end["output"]/wall:.1f}' if wall and number(end.get("output")) is not None else "—"
        return [clock(end["at"]), row.get("kind","—"), end.get("model","—"), end.get("effort","—"),
                end.get("tier","—"),fmt(end.get("input")),fmt(end.get("output")),seconds(span),
                seconds(wall),tps,seconds(one.get("critical_sampling_and_stream_total_ms")),
                fmt(one.get("critical_num_engine_calls")),
                fmt(timing.get("num_engine_calls")) if timing.get("timing_scope")=="logical_turn" else "—",
                {True:"일치",False:"불일치",None:"—"}[row.get("match")]]
    parts.append(table(["완료 시각","마지막 출력 유형","응답 모델","추론","처리 등급","입력","출력","관측(초)","엔진(초)","평균 TPS",
                        "샘플링·전송(초)","응답 엔진 호출","턴 누적 호출","로컬 대조"],map(render_call,reversed(calls))))
    if samples:
        parts.append("<h2>임시 세션 압축 시험</h2><p>앱에서 contextCompaction 항목이 시작되고 완료된 사이의 시간입니다. "
                     "입력·출력이 0인 tokenUsage 갱신은 압축 직후의 컨텍스트 크기를 알려 줍니다. "
                     "실제 호출의 사용량은 위 표에서 compaction 행을 확인하세요.</p>")
        parts.append(table(["시작 시각","압축 시간(초)","앱 입력","앱 출력","압축 후 크기","컨텍스트 한도"],samples))
    parts.append("<h2>이벤트 목록</h2><p>텍스트와 도구 인수의 delta는 응답별로 첫 도착만 기록합니다. "
                 "전체 조각 수는 완료 이벤트에서 확인할 수 있습니다.</p>")
    parts.append(table(["이벤트 또는 요청 신호","기록 건수"], wire["counts"].most_common()))
    if local:
        parts.append("<details><summary>현재 대화의 완료 항목과 메시지 단계</summary>"+
                     table(["유형","건수"],local["items"].most_common())+"</details>")
    parts.append("</main></body></html>")
    return "".join(parts)


def main():
    directory = ROOT/"logs"
    paths = sorted(directory.glob("events-wire-*.jsonl"))
    if not paths:
        raise SystemExit("No Codex wire events found.")
    history = read_current()
    wire = wire_summary(paths, history)
    if history:
        print("Snapshot", save_local(directory, history).name)
    report = ROOT/"event-review.html"
    if report.is_symlink():
        raise SystemExit("Unexpected report link")
    samples = list(trials(sorted(directory.glob("events-trial-*.jsonl"))))
    report.write_text(render(wire,history,samples),encoding="utf-8")
    print("Report",report)
    print("Completed",len(wire["calls"]),"Compared",Counter(row.get("match") for row in wire["calls"]))


if __name__ == "__main__":
    main()
