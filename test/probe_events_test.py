import gzip
import json
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]/"probe"))
from codex_events import CodexEvents, Exchange, Journal, EventStream, oldest_month
from event_review import datetime, local_summary, rows, wire_summary, render


class Captures(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.directory = Path(temp.name)
        self.log = Journal(self.directory)
        self.addCleanup(self.log.close)

    def test_ws_trigger_timing_and_accounting(self):
        ex = Exchange(self.log, 5, "responses", "ws")
        ex.request(b'{"type":"response.create","model":"gpt-test","input":[{"type":"compaction","encrypted_content":"PRIVATE"}]}')
        ex.request(b'{"type":"response.create","input":[{"type":"compaction_trigger"}]}')
        ex.packet(b'{"type":"response.created","response":{"id":"PRIVATE"}}')
        ex.packet(b'{"type":"response.output_item.added","item":{"type":"compaction","id":"PRIVATE_ITEM"}}')
        ex.packet(b'{"type":"response.compaction.compacting"}')
        ex.packet(b'{"type":"codex.response.metadata","headers":{"Authorization":"PRIVATE"}}')
        ex.packet(b'{"type":"codex.rate_limits","rate_limits":{"primary":{"used_percent":12.5,"window_minutes":10080},"credits":"PRIVATE"}}')
        ex.packet(b'{"type":"responsesapi.websocket_timing","timing_metrics":{"response_id":"PRIVATE",'
                  b'"timing_scope":"logical_turn","num_engine_calls":28,"num_sampled_tokens_total":2525,'
                  b'"critical_path":{"scope":"response","coverage":"complete","num_engine_calls":1,"engine_wall_ms":2000}}}')
        ex.packet(b'{"type":"response.completed","response":{"id":"PRIVATE","usage":{"input_tokens":40,"output_tokens":6,"total_tokens":46},'
                  b'"output":[{"type":"compaction","encrypted_content":"PRIVATE"}]}}')
        ex.packet(b'{"type":"response.completed","response":{"id":"PRIVATE"}}')
        events = list(rows(self.log.path))
        self.assertFalse(events[1]["compaction_trigger"])
        self.assertEqual(events[1]["history_compactions"], 1)
        self.assertTrue(events[2]["compaction_trigger"])
        history = {"calls":{"PRIVATE":dict(input=40, output=6, total=46)}}
        wire = wire_summary([self.log.path], history)
        self.assertEqual(len(wire["calls"]), 1)
        self.assertEqual(wire["calls"][0]["kind"], "compaction")
        self.assertTrue(wire["calls"][0]["match"])
        self.assertEqual(wire["limit"]["primary_pct"], 12.5)
        report = render(wire, None)
        self.assertIn("<td>3.0</td>", report)
        self.assertIn("<td>1</td><td>28</td>", report)
        self.assertNotIn("PRIVATE", self.log.path.read_text()+report)

    def test_fragmented_stream_no_control_or_text(self):
        ex = Exchange(self.log, 4, "responses", "sse")
        stream = EventStream(ex, "gzip")
        data = [{"type":"response.created","response":{"id":"PRIVATE"}},
                *[{"type":"response.output_text.delta","delta":"PRIVATE"}]*11,
                {"type":"response.output_item.done","item":{"id":"PRIVATE","type":"message","phase":"final_answer","content":"PRIVATE"}},
                {"type":"response.completed","response":{"id":"PRIVATE","model":"gpt-test"}},
                {"type":"PRIVATE","model":"PRIVATE","metadata":{"headers":"PRIVATE"}}]
        packed = gzip.compress(b"".join(b"data: "+json.dumps(e).encode()+b"\r\n\r\n" for e in data))
        for k in range(0, len(packed), 3):
            stream.feed(packed[k:k+3])
        stream.feed(b"")
        events = list(rows(self.log.path))
        self.assertEqual(sum(e["event"]=="response.output_text.delta" for e in events),1)
        self.assertEqual(events[-2]["output_text_deltas"],11)
        self.assertEqual(events[-3]["phase"],"final_answer")
        self.assertNotIn("PRIVATE", self.log.path.read_text())

    def test_unrelated_hosts_and_http_passthrough(self):
        addon = CodexEvents(self.directory)
        self.addCleanup(addon.done)
        request = SimpleNamespace(host="chatgpt.com", port=443, method="POST", path="/backend-api/f/conversation",
                                  content=b'{"input":"PRIVATE"}', headers={})
        flow = SimpleNamespace(id=1,request=request,metadata={"viewer":2})
        addon.request(flow)
        request.path="/backend-api/codex/responses"
        request.host="bad.example"
        addon.request(flow)
        self.assertFalse(addon.flows)
        request.host="chatgpt.com"
        addon.request(flow)
        called=[]
        flow.response=SimpleNamespace(status_code=200,headers={"content-type":"text/event-stream"},
                                      stream=lambda b: called.append(b) or b)
        addon.responseheaders(flow)
        raw=b'data: {"type":"response.created","response":{"id":"PRIVATE"}}\n\n'
        self.assertEqual(flow.response.stream(raw),raw)
        self.assertEqual(called,[raw])
        addon.response(flow)
        self.assertEqual(list(rows(addon.log.path))[-1]["event"],"stream.unfinished")
        self.assertNotIn("PRIVATE",addon.log.path.read_text())

    def test_rollout_join_and_reset(self):
        user, turn, rid = "PRIVATE_THREAD","PRIVATE_TURN","PRIVATE_ID"
        def count(size):
            return {"type":"token_count","info":{"last_token_usage":{
                "input_tokens":0,"output_tokens":0,"total_tokens":size},"model_context_window":258400}}
        data=[(10,"event_msg",count(240000)),
              (22,"token_usage_record",{"thread_id":user,"turn_id":turn,"response_id":rid,"usage":{
                  "input_tokens":240010,"output_tokens":4500,"total_tokens":244510}}),
              (23,"compacted",{"compaction_response_id":rid,"latest_token_usage_record":{"response_id":rid},
                               "replacement_history":"PRIVATE","window_number":1}),
              (24,"event_msg",count(32123)),
              (25,"event_msg",{"type":"item_completed","item":{"type":"ContextCompaction"},"turn_id":turn,
                               "started_at_ms":11,"completed_at_ms":25})]
        self.assertFalse(local_summary(data,"other")["compactions"])
        snap = local_summary(data,user)
        item = snap["compactions"][rid]
        self.assertEqual((item["before"],item["after"],item["duration_ms"],item["total"]),(240000,32123,14,244510))
        data[2][2]["latest_token_usage_record"]["response_id"]="other"
        self.assertFalse(local_summary(data,user)["compactions"])
        self.assertEqual(oldest_month(datetime(2027,2,3)),datetime(2026,11,1))

    def test_overlapping_responses_not_attributed_by_order(self):
        ex = Exchange(self.log, 1,"responses","ws")
        for rid in ("one","two"):
            ex.packet(json.dumps({"type":"response.created","response":{"id":rid}}).encode())
        ex.packet(b'{"type":"response.output_text.delta","delta":"PRIVATE"}')
        ex.packet(b'{"type":"responsesapi.websocket_timing","timing_metrics":{"response_id":"two","num_engine_calls":3}}')
        events=list(rows(self.log.path))
        self.assertNotIn("response",events[-2])
        self.assertEqual(events[-1]["response"],self.log.alias("response","two"))


if __name__ == "__main__":
    unittest.main()
