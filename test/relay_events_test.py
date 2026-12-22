"""Production relay tests without a network, browser, certificates or credentials."""
from contextlib import redirect_stdout
import io
import json
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch


sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "monitor"))
with patch.dict("os.environ", COROXY_KEY="00"*32, COROXY_LISTEN="0", COROXY_FIXTURE=""), \
     patch.dict(sys.modules, {"mitmproxy": SimpleNamespace(ctx=None, http=None),
                              "access": SimpleNamespace(identify=lambda _: None)}):
    import relay


class RelayEvents(unittest.TestCase):
    def setUp(self):
        self.output = io.StringIO()
        self.capture = redirect_stdout(self.output)
        self.capture.__enter__()
        self.addCleanup(self.capture.__exit__, None, None, None)
        self.stream = relay.Stream("call", "fixture")

    def rows(self):
        text = self.output.getvalue()
        self.assertNotIn("PRIVATE", text)
        return [json.loads(line.removeprefix("COROXY ")) for line in text.splitlines()]

    def packet(self, kind, **fields):
        self.stream.packet(json.dumps(dict(type=kind, **fields)).encode())

    def test_trigger_and_repeated_progress(self):
        self.stream.select(relay.selection({"input": [{"type": "compaction", "encrypted_content": "PRIVATE"}]}))
        self.packet("response.created", response={"id": "PRIVATE1"})
        self.stream.select(relay.selection({"input": [{"type": "compaction_trigger"}]}))
        self.packet("response.created", response={"id": "PRIVATE2"})
        self.packet("response.compaction.compacting")  # ambiguous
        self.packet("response.output_item.added", item={"type": "compaction"})
        self.assertEqual(len(self.rows()), 2)
        self.packet("response.output_item.done", response_id="PRIVATE1", item={"type": "message", "phase": "final_answer", "text": "PRIVATE"})
        self.packet("response.output_item.done", response_id="PRIVATE2", item={"type": "compaction"})
        self.packet("response.completed", response={"id": "PRIVATE1", "output": [{"type": "message", "text": "PRIVATE"}]})
        self.packet("response.compaction.compacting")
        self.packet("response.completed", response={"id": "PRIVATE2", "output": [{"type": "compaction", "encrypted_content": "PRIVATE"}],
                    "usage": {"input_tokens": 2000, "output_tokens": 70, "input_tokens_details": {"cached_tokens": 400, "cache_write_tokens": 0}}})
        rows = self.rows()
        self.assertFalse(rows[0].get("compact"))
        self.assertTrue(rows[1]["compact"])
        self.assertEqual(rows[2]["phase"], "final_answer")
        self.assertEqual({r["ref"] for r in rows if r.get("compact")}, {rows[1]["ref"]})
        self.assertEqual((rows[-1]["inp"], rows[-1]["out"], rows[-1]["cache"], rows[-1]["writes"]), (2000, 70, 400, 0))

    def test_per_response_timing_only(self):
        for scope, coverage, wall, rid in [("logical_turn", "complete", 20, "A"),
                ("response", "missing_harness_boundary", 50, "B"), ("response", "complete", 0, "C"),
                ("response", "complete", True, "D"), ("response", "complete", None, "E"),
                ("response", "complete", 80, None), ("response", "complete", 3884.538942, "PRIVATE")]:
            self.packet("responsesapi.websocket_timing", timing_metrics={
                "response_id": rid, "timing_scope": "logical_turn", "num_sampled_tokens_total": 75000,
                "total_turn_time_s": 300, "num_engine_calls": 55, "critical_path": {
                    "scope": scope, "coverage": coverage, "num_engine_calls": 1, "engine_wall_ms": wall,
                    "sampling_and_stream_total_ms": 500}})
        event, = self.rows()
        self.assertEqual(event.pop("engine_us"), 3884539)
        self.assertEqual(event.pop("engine_calls"), 1)
        self.assertEqual(event["ref"], relay.tag("response", "PRIVATE"))
        self.assertEqual(set(event), {"ref", "type", "at"})

    def test_forward_proxy_routes(self):
        addon = relay.Relay()
        addon.clients["client"] = "app"
        for host, port, path, expected in [
                ("chatgpt.com", 443, relay.ROOT+"/responses", "call"),
                ("chatgpt.com", 443, "/backend-api/f/conversation", "chat"),
                ("chatgpt.com", 443, "/health", None),
                ("localhost", 443, relay.ROOT+"/responses", None),
                ("chatgpt.com", 80, relay.ROOT+"/responses", None)]:
            request = SimpleNamespace(host=host, port=port, path=path, method="POST")
            flow = SimpleNamespace(id="test", client_conn=SimpleNamespace(id="client"), request=request, metadata={})
            addon.requestheaders(flow)
            self.assertEqual(flow.metadata.get("monitor"), expected)
        self.assertEqual([e["type"] for e in self.rows()], ["chat"])

    def test_fixture_is_local_only(self):
        addon = relay.Relay()
        addon.clients.update({"test": "self", "other": "app"})
        http = SimpleNamespace(Response=SimpleNamespace(make=lambda status, _: status))
        with patch.multiple(relay, FIXTURE=12345, http=http):
            for client, host, port in [("test", "127.0.0.1", 12346), ("test", "chatgpt.com", 443),
                                       ("other", "127.0.0.1", 12345)]:
                request = SimpleNamespace(host=host, port=port, path=relay.ROOT+"/responses")
                flow = SimpleNamespace(client_conn=SimpleNamespace(id=client), request=request, metadata={})
                addon.requestheaders(flow)
                self.assertEqual(flow.response, 403)
                self.assertFalse(flow.metadata)
        self.assertFalse(self.rows())

    def test_compact_http_and_quota(self):
        addon = relay.Relay()
        addon.clients["app"] = "codex"
        for route in ("/compact", "/responses/compact"):
            request = SimpleNamespace(host="chatgpt.com", port=443, path=relay.ROOT+route, method="POST", raw_content=b"{}",
                                      content=b"{}", headers={"content-type":"application/json"})
            response = SimpleNamespace(status_code=200, headers={}, raw_content=b"{}", stream=False,
                content=b'{"id":"PRIVATE","output":[{"type":"compaction"}],"usage":{"input_tokens":171,"output_tokens":16}}')
            flow = SimpleNamespace(id="http", client_conn=SimpleNamespace(id="app"), request=request, response=response, metadata={})
            addon.requestheaders(flow)
            addon.request(flow)
            addon.responseheaders(flow)
            addon.response(flow)
            row = self.rows()[-1]
            self.assertTrue(row["compact"] and row["request_start"] <= row["at"] and row["out"] == 16)
        self.packet("codex.rate_limits", rate_limits={"primary":{"window_minutes":10080, "reset_at":1798353588, "used_percent":6.5},
                                                       "secondary":{"used_percent":101}, "credits":"PRIVATE"})
        row = self.rows()[-1]
        self.assertEqual((row["bucket"], row["basis_points"], row["minutes"]), ("primary", 650, 10080))

    def test_sse_chunking_and_redaction(self):
        payload = (b'data: {"type":"response.created","response":{"id":"PRIVATE"}}\n\n'
                   b'data: {"type":"response.output_item.added","item":{"type":"context_compaction"}}\n\n'
                   b'data: {"type":"response.completed","response":{"id":"PRIVATE","usage":{"output_tokens":10}}}\n\n')
        for i in range(0, len(payload), 11):
            chunk = payload[i:i+11]
            self.assertEqual(self.stream.feed(chunk), chunk)
        self.assertTrue(self.rows()[1]["compact"])
        self.assertEqual(self.rows()[-1]["out"], 10)


if __name__ == "__main__":
    unittest.main()
