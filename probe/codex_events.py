"""Metadata journal for the Codex Responses stream. Independent of the body console."""
from collections import Counter
from datetime import datetime
import hashlib
import hmac
import json
from pathlib import Path
import re
import secrets
import stat
import time

from forward_events import Observation, number

ROUTES = {"/backend-api/codex/responses": "responses",
          "/backend-api/codex/responses/compact": "compact",
          "/backend-api/codex/compact": "compact"}
HOSTS = {"chatgpt.com", "www.chatgpt.com", "chat.openai.com"}
MODEL = re.compile(r"(?:gpt|chatgpt|codex|o[0-9]|text-)[a-zA-Z0-9_.-]{0,80}")
EFFORT = {"none", "minimal", "low", "medium", "high", "xhigh", "max", "ultra", "persistent"}
TIERS = {"auto", "default", "standard", "priority", "fast", "ultrafast", "flex", "batch"}
TERMINAL = {"response.completed", "response.failed", "response.cancelled",
            "response.canceled", "response.incomplete"}
DELTAS = {"response."+kind+".delta" for kind in (
    "output_text", "reasoning_summary_text", "reasoning_text", "function_call_arguments",
    "custom_tool_call_input", "code_interpreter_call_code", "refusal")}
EVENTS = TERMINAL | DELTAS | {s.removesuffix(".delta")+".done" for s in DELTAS} | {
    "response.created", "response.in_progress", "response.queued", "response.output_item.added",
    "response.output_item.done", "response.content_part.added", "response.content_part.done",
    "response.reasoning_summary_part.added", "response.reasoning_summary_part.done",
    "response.output_text.annotation.added", "response.web_search_call.in_progress",
    "response.web_search_call.searching", "response.web_search_call.completed",
    "response.compaction.started", "response.compaction.completed", "response.compaction.in_progress",
    "response.compaction.compacting", "codex.response.metadata", "response.metadata", "responsesapi.websocket_timing",
    "response.model_rerouted", "model.rerouted", "model_rerouted", "response.headers",
    "codex.rate_limits", "rate_limits.updated", "response.rate_limits.updated", "error"}
ITEMS = {"message", "reasoning", "function_call", "function_call_output", "custom_tool_call",
         "custom_tool_call_output", "tool_search_call", "tool_search_output", "web_search_call",
         "computer_call", "file_search_call", "mcp_call", "code_interpreter_call", "image_generation_call",
         "compaction", "compaction_trigger", "context_compaction"}


def obj(x):
    return x if isinstance(x, dict) else {}


def choice(x, allowed):
    return x if isinstance(x, str) and x in allowed else None


def safe_model(x):
    return x if isinstance(x, str) and MODEL.fullmatch(x) else None


def modes(data):
    return dict(model=safe_model(data.get("model")),
                effort=choice(obj(data.get("reasoning")).get("effort") or data.get("reasoning_effort"), EFFORT),
                tier=choice(data.get("service_tier"), TIERS))


def tokens(data):
    u = obj(data)
    i, o = obj(u.get("input_tokens_details")), obj(u.get("output_tokens_details"))
    return dict(input=number(u.get("input_tokens")), output=number(u.get("output_tokens")),
                cached=number(i.get("cached_tokens", u.get("cached_input_tokens"))),
                cache_write=number(i.get("cache_write_tokens", u.get("cache_write_input_tokens"))),
                reasoning=number(o.get("reasoning_tokens", u.get("reasoning_output_tokens"))),
                total=number(u.get("total_tokens")))


def limits(data):
    values = {}
    for key in ("primary", "secondary"):
        window = obj(obj(data).get(key))
        pct = window.get("used_percent")
        if type(pct) in (int, float) and 0 <= pct <= 100:
            values[key+"_pct"] = pct
        for name in ("window_minutes", "resets_at", "reset_at"):
            value = number(window.get(name))
            if value is not None:
                values[key+"_"+name] = value
    return values


def compact_count(items):
    if isinstance(items, list):
        return sum(choice(obj(i).get("type"), {"compaction", "context_compaction"}) is not None for i in items)


def signal_name(name):
    # Only protocol-style names on server frames. No IDs, free text or URLs.
    if isinstance(name, str) and re.fullmatch(r"(?:codex|response|responsesapi)(?:\.[a-z][a-z_]{0,31}){1,3}", name):
        return name


def metrics(data):
    # A metadata event may include many non-public keys. Never pass through its
    # dictionary, response headers, ids, user text or tool argument strings.
    out = {}
    for d in (data, obj(data.get("metadata")), obj(data.get("metrics")), obj(data.get("usage"))):
        for name in ("ttft_ms", "time_to_first_token_ms", "duration_ms", "latency_ms", "queue_time_ms",
                     "inference_time_ms", "processing_ms", "input_tokens", "output_tokens", "total_tokens",
                     "context_window", "model_context_window", "context_window_tokens"):
            if number(d.get(name)) is not None:
                out[name] = d[name]
        for name in ("requested_model", "actual_model", "selected_model", "resolved_model"):
            if safe_model(d.get(name)):
                out[name] = d[name]
    if data.get("type") == "responsesapi.websocket_timing":
        timing = obj(data.get("timing_metrics"))
        scope = timing.get("timing_scope")
        out["timing_scope"] = choice(scope, {"logical_turn", "response", "request", "turn"})
        for name in ("client_tool_pause_total_ms", "engine_total_prompt_tokens_total",
                     "first_sampled_message_ttft_ms", "num_engine_calls", "num_sampled_tokens_total",
                     "pre_inference_ms", "responsesapi_chat_runner_streaming_token_batch_size",
                     "server_timing_total_ms", "total_turn_time_s", "websocket_output_text_delta_count",
                     "websocket_output_text_delta_tbt_ms", "xapi_validation_time_s"):
            value = timing.get(name)
            if type(value) in (int, float) and 0 <= value <= 2**53:
                out[name] = value
        critical = obj(timing.get("critical_path"))
        out["critical_scope"] = choice(critical.get("scope"), {"response", "logical_turn", "turn"})
        out["critical_boundary_type"] = choice(critical.get("boundary_type"), {
            "actionable_output_item_done", "missing_harness_boundary", "response_completed"})
        out["critical_coverage"] = choice(critical.get("coverage"), {
            "complete", "partial", "incomplete", "missing_harness_boundary"})
        for name in ("client_tool_pause_ms", "engine_iapi_total_ms", "engine_wall_ms",
                     "inference_residual_total_ms", "num_engine_calls", "responses_harness_unblocked_ms",
                     "responses_other_ms", "responses_pre_inference_ms", "sampling_and_stream_total_ms",
                     "taas_provider_wait_total_ms", "taas_request_setup_total_ms"):
            value = critical.get(name)
            if type(value) in (int, float) and 0 <= value <= 2**53:
                out["critical_"+name] = value
    return out


def now():
    return time.time_ns() // 1000000


def oldest_month(stamp):
    y, m = divmod(stamp.year*12 + stamp.month-1 - 3, 12)
    return datetime(y, m+1, 1)


class Journal:
    """Write allowlisted scalars only. Pseudonyms are scoped to one capture."""
    def __init__(self, directory, source="wire", salt=None):
        self.directory = Path(directory)
        self.source = source
        self.salt = salt or secrets.token_hex(16)
        self.file = self.path = None
        self.day = None

    def alias(self, kind, value):
        if isinstance(value, str) and 0 < len(value) <= 256:
            return hmac.new(bytes.fromhex(self.salt), (kind+":"+value).encode(), hashlib.sha256).hexdigest()[:24]

    def open(self):
        self.directory.mkdir(exist_ok=True)
        info = self.directory.lstat()
        if not stat.S_ISDIR(info.st_mode) or getattr(info, "st_file_attributes", 0) & 0x400:
            raise OSError("unsafe-log-directory")
        stamp = datetime.now()
        self.day = stamp.date()
        cutoff = oldest_month(stamp).strftime("%Y%m%d")
        for path in self.directory.glob("events-*.jsonl"):
            name = re.fullmatch(r"events-(?:wire|local|trial)-(\d{8})-\d{6}-\d{3,6}\.jsonl", path.name)
            if name and name[1] < cutoff and path.is_file() and not path.is_symlink():
                try:
                    path.unlink()
                except OSError:
                    pass
        self.path = self.directory / f"events-{self.source}-{stamp:%Y%m%d-%H%M%S-%f}.jsonl"
        self.file = self.path.open("x", encoding="utf-8", buffering=1)
        self.write("capture.start", version=1, salt=self.salt)

    def write(self, event, at=None, **values):
        if self.file and datetime.now().date() != self.day:
            self.close()
        if self.file is None:
            self.open()
        row = dict(at=at if at is not None else now(), source=self.source, event=event)
        row.update({k: v for k, v in values.items() if v is not None})
        self.file.write(json.dumps(row, allow_nan=False, separators=(",", ":"))+"\n")

    def close(self):
        if self.file:
            self.file.close()
            self.file = None


class Exchange:
    """One HTTP request or reusable WebSocket. Never bind concurrent responses by order."""
    def __init__(self, journal, channel, route, transport):
        self.log = journal
        self.base = dict(channel=channel, route=route, transport=transport)
        self.pending = {}
        self.unlinked = set()
        self.calls = 0

    def emit(self, event, **fields):
        self.log.write(event, **self.base, **fields)

    def request(self, raw):
        if not raw:
            return
        data = obj(json.loads(raw))
        typ = data.get("type")
        if typ in ("response.cancel", "response.cancelled"):
            self.emit("response.cancel", response=self.log.alias("response", data.get("response_id")))
            return
        if self.base["transport"] == "ws" and typ != "response.create":
            self.emit("request.other")
            return
        body = obj(data.get("response")) or data
        self.calls += 1
        items = body.get("input")
        trigger = (any(obj(item).get("type") == "compaction_trigger" for item in items)
                   if isinstance(items, list) else None)
        self.emit("response.create" if typ == "response.create" else "request",
                  request=self.calls, previous=self.log.alias("response", body.get("previous_response_id")),
                  generate=body.get("generate") if type(body.get("generate")) is bool else None,
                  compaction_trigger=trigger, history_compactions=compact_count(items),
                  input_items=len(items) if isinstance(items, list) else None, **modes(body))

    def packet(self, raw):
        if not raw:
            return
        if raw == b"[DONE]":
            self.emit("stream.done")
            return
        data = obj(json.loads(raw))
        kind = choice(data.get("type"), EVENTS)
        if kind is None and not data.get("type") and self.base["transport"] == "json":
            kind = "compact.result" if self.base["route"] == "compact" else "response.result"
        if kind is None:
            self.emit("response.other", signal=signal_name(data.get("type")),
                      variant=self.log.alias("type", data.get("type")), **metrics(data))
            return
        res = obj(data.get("response")) or data
        rid = self.log.alias("response", res.get("id") if "response" in data or kind.endswith(".result")
                             else data.get("response_id"))
        if kind == "responsesapi.websocket_timing":
            rid = self.log.alias("response", obj(data.get("timing_metrics")).get("response_id")) or rid
        if kind == "response.created" and rid and len(self.pending) < 64:
            self.pending[rid] = Counter()
        if rid is None and len(self.pending) == 1 and kind not in TERMINAL and kind not in {
                "responsesapi.websocket_timing",
                "response.created", "codex.rate_limits", "rate_limits.updated", "error"}:
            rid = next(iter(self.pending))
        fields = dict(response=rid, seq=number(data.get("sequence_number")),
                      index=number(data.get("output_index")))
        if kind in DELTAS:
            # Preserve first-delta timings and final counts without token-level logs.
            counts = self.pending.get(rid)
            if counts is not None:
                counts[kind] += 1
                if counts[kind] != 1:
                    return
            else:
                if kind in self.unlinked:
                    return
                self.unlinked.add(kind)
                fields["unlinked"] = True
            fields["item"] = self.log.alias("item", data.get("item_id"))
        elif kind in ("response.output_item.added", "response.output_item.done"):
            item = obj(data.get("item"))
            fields.update(item=self.log.alias("item", item.get("id")), item_type=choice(item.get("type"), ITEMS),
                          phase=choice(item.get("phase"), {"commentary", "final_answer"}))
        elif kind in TERMINAL or kind in ("response.created", "response.in_progress") or kind.endswith(".result"):
            fields.update(modes(res))
            fields.update(tokens(res.get("usage")))
            fields["output_compactions"] = compact_count(res.get("output"))
            fields["server_created_s"] = number(res.get("created_at"))
            fields["server_end_s"] = number(res.get("completed_at"))
            if kind in TERMINAL:
                for name, count in self.pending.pop(rid, {}).items():
                    fields[name.split(".")[1]+"_deltas"] = count
        elif kind in ("codex.response.metadata", "response.metadata", "responsesapi.websocket_timing"):
            fields.update(metrics(data))
        elif "rate_limits" in kind:
            fields.update(limits(data.get("rate_limits")))
        elif "rerouted" in kind:
            fields.update(from_model=safe_model(data.get("from_model")), to_model=safe_model(data.get("to_model")))
        self.emit(kind, **fields)

    def finish(self):
        for rid in self.pending:
            self.emit("stream.unfinished", response=rid)
        self.pending.clear()


class EventStream(Observation):
    def __init__(self, exchange, encoding):
        self.exchange = exchange
        super().__init__(0, "sse", encoding=encoding)

    def send(self, signal, **kw):
        if signal in ("unsupported", "decodeError", "capped"):
            self.exchange.emit("stream.gap", reason=signal)

    def packet(self, data, depth=0):
        try:
            self.exchange.packet(data)
        except (TypeError, ValueError, RecursionError):
            self.exchange.emit("stream.gap", reason="decodeError")


class CodexEvents:
    """Additional read-only mitmdump observer. Never route console strings into the journal."""
    def __init__(self, directory):
        self.log = Journal(directory)
        self.flows = {}
        self.warned = False

    def guard(self, fn, *args):
        try:
            fn(*args)
        except Exception:
            if not self.warned:
                print("FAULT event-log", flush=True)
                self.warned = True

    def exchange(self, flow):
        if flow.id in self.flows:
            return self.flows[flow.id]
        r = flow.request
        route = ROUTES.get(r.path.partition("?")[0].rstrip("/"))
        if r.host.lower() not in HOSTS or r.port != 443 or not route:
            return None
        ws = r.headers.get("upgrade", "").lower() == "websocket"
        if not ws and r.method != "POST":
            return None
        ch = flow.metadata.get("viewer")
        event = Exchange(self.log, number(ch), route, "ws" if ws else "http")
        self.flows[flow.id] = event
        return event

    def request(self, flow):
        self.guard(self.on_request, flow)

    def on_request(self, flow):
        ex = self.exchange(flow)
        if ex:
            ex.emit("exchange.start")
            if ex.base["transport"] == "http":
                ex.request(flow.request.content)

    def responseheaders(self, flow):
        self.guard(self.on_headers, flow)

    def on_headers(self, flow):
        ex = self.flows.get(flow.id)
        res = flow.response
        if not ex or not res:
            return
        if res.status_code != 101:
            is_sse = "text/event-stream" in res.headers.get("content-type", "").lower()
            ex.base["transport"] = "sse" if is_sse else "json"
            if is_sse:
                parser = EventStream(ex, res.headers.get("content-encoding", "identity").lower())
                console = res.stream

                def passthrough(chunk):
                    self.guard(parser.feed, chunk)
                    return console(chunk) if callable(console) else chunk
                res.stream = passthrough
        ex.emit("exchange.headers", status=res.status_code)

    def response(self, flow):
        if flow.response.status_code == 101:
            return
        ex = self.flows.pop(flow.id, None)
        if ex:
            if not flow.response.stream:
                self.guard(self.json_response, ex, flow.response)
            self.guard(ex.finish)

    @staticmethod
    def json_response(ex, res):
        if res.raw_content and "json" in res.headers.get("content-type", "").lower():
            ex.packet(res.content)

    def websocket_message(self, flow):
        self.guard(self.on_frame, flow)

    def on_frame(self, flow):
        ex = self.exchange(flow)
        if ex:
            msg = flow.websocket.messages[-1]
            if msg.from_client:
                ex.request(msg.content)
            else:
                ex.packet(msg.content)

    def websocket_end(self, flow):
        ex = self.flows.pop(flow.id, None)
        if ex:
            self.guard(ex.finish)

    def error(self, flow):
        ex = self.flows.pop(flow.id, None)
        if ex:
            self.guard(ex.emit, "exchange.error")
            self.guard(ex.finish)

    def done(self):
        self.guard(self.log.close)
