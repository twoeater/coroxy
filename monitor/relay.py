"""Per-user Coroxy listener. No flow exports, request rewriting or log forwarding."""
import asyncio
import hashlib
import hmac
import json
import os
import re
import sys
import time
from pathlib import Path
from mitmproxy import ctx, http

sys.path.insert(0, str(Path(__file__).resolve().parent.parent / "probe"))
from forward_events import Observation, model, number, LIMIT
from access import identify

KEY = bytes.fromhex(os.environ["COROXY_KEY"])
FIXTURE = int(os.environ.get("COROXY_FIXTURE") or 0)
PORT = int(os.environ["COROXY_LISTEN"])
ROOT = "/backend-api/codex"
CHAT = {"chatgpt.com", "www.chatgpt.com", "chat.openai.com"}
END = {"response.completed": "done", "response.failed": "error", "response.cancelled": "stopped",
       "response.incomplete": "partial"}
ID = re.compile(r"^[A-Za-z0-9_.:-]{1,192}$")
EFFORTS = {"none", "minimal", "low", "medium", "high", "xhigh", "max", "ultra", "persistent",
           "light", "standard", "extended", "heavy"}
TIERS = {"auto", "default", "standard", "priority", "fast", "ultrafast", "flex", "batch"}


def enum(allowed, *fields):
    for v in fields:
        if isinstance(v, str) and len(v) < 20 and v.lower() in allowed:
            return v.lower()


def modes(obj, side, chat=False):
    """Select scalar mode fields only. Never forward reasoning text or input."""
    if not isinstance(obj, dict):
        return {}
    reasoning = obj.get("reasoning")
    effort = enum(EFFORTS, reasoning.get("effort") if isinstance(reasoning, dict) else None,
                  obj.get("reasoning_effort"), obj.get("reasoningEffort"),
                  obj.get("thinking_effort") if chat else None)
    speed = enum(TIERS, obj.get("service_tier"), obj.get("serviceTier"),
                 obj.get("speed_mode") if chat else None)
    if chat and speed is None and type(obj.get("fast_mode")) is bool:
        speed = "fast" if obj["fast_mode"] else "off"
    return {k+"_"+side: v for k, v in (("effort", effort), ("tier", speed)) if v}


def tag(kind, raw):
    if isinstance(raw, str) and ID.fullmatch(raw):
        return hmac.new(KEY, (kind + ":" + raw).encode(), hashlib.sha256).hexdigest()[:32]
    return None


def emit(event, **v):
    row = dict(type=event, at=time.time_ns() // 1000000)
    row.update({k: val for k, val in v.items() if val is not None})
    print("COROXY " + json.dumps(row, allow_nan=False, separators=(",", ":")), flush=True)


def short_title(t):
    if isinstance(t, str) and len(t) <= 90 and not re.search(r"[\x00-\x1f]|https?://|sk-|[A-Za-z]:\\|@", t):
        return t


def obj(value):
    return value if isinstance(value, dict) else {}


def selection(body, compact=False):
    # An earlier encrypted compaction in input is history, not a new operation.
    items = body.get("input")
    trigger = isinstance(items, list) and any(obj(i).get("type") == "compaction_trigger" for i in items)
    return dict(requested=model(body.get("model")), compact=compact or trigger, **modes(body, "request"))


def output_fields(items):
    fields = {}
    for item in items if isinstance(items, list) else ():
        kind = obj(item).get("type")
        if kind in ("compaction", "context_compaction"):
            fields["compact"] = True
        elif kind == "message" and item.get("phase") in ("commentary", "final_answer"):
            fields["phase"] = item["phase"]
        elif kind in ("custom_tool_call", "function_call", "web_search_call", "file_search_call",
                      "mcp_call", "computer_call", "local_shell_call", "code_interpreter_call"):
            fields.setdefault("phase", "tool")
    return fields


def timing(data):
    metrics = obj(data.get("timing_metrics"))
    path = obj(metrics.get("critical_path"))
    key = tag("response", metrics.get("response_id") or data.get("response_id"))
    if not key or path.get("scope") != "response" or path.get("coverage") != "complete":
        return
    # Top-level timing and sampled-token totals can span many tool calls.
    ms = path.get("engine_wall_ms")
    if type(ms) in (int, float) and 0 < ms < 2**53 / 1000 and round(ms * 1000) > 0:
        emit("call", ref=key, engine_us=round(ms * 1000), engine_calls=number(path.get("num_engine_calls")))


def quota(data):
    for name in ("primary", "secondary"):
        window = obj(obj(data.get("rate_limits")).get(name))
        pct = window.get("used_percent")
        if type(pct) in (int, float) and 0 <= pct <= 100:
            emit("quota", bucket=name, basis_points=round(pct*100),
                 minutes=number(window.get("window_minutes")),
                 reset=number(window.get("reset_at", window.get("resets_at"))))


class Stream(Observation):
    def __init__(self, path, channel, encoding="identity"):
        self.path = path
        self.ref = channel
        self.active = {}
        self.selected = {}
        self.queued = 0
        self.reported = {}
        self.seen_model = None
        self.first = False
        self.terminal = False
        self.finished = False
        super().__init__(0, "sse", None, encoding)

    def select(self, fields):
        # Don't assign a request by guess if several sends preceded a creation.
        self.queued += 1
        self.selected = fields if self.queued == 1 else {}

    def take_selection(self):
        selected, self.selected = self.selected, {}
        self.queued = max(0, self.queued - 1)
        return selected

    def send(self, signal, **kw):
        if signal in ("unparsed", "decodeError", "parseError", "unsupported", "capped", "tooDeep"):
            if signal not in self.emitted:
                self.emitted.add(signal)
                emit("gap")
        elif self.path == "chat" and not self.finished:
            if signal == "done":
                self.finish("done")
            elif signal == "streamComplete":
                self.terminal = True
            elif signal == "routing":
                emit("chat", ref=self.ref, routed=True)
            elif signal == "contentDelta" and not self.first:
                self.first = True
                emit("chat", ref=self.ref, first=True)
            elif signal == "metadata" and kw.get("role") == "assistant":
                slug = model(kw.get("slug"))
                if slug and slug != self.seen_model:
                    self.seen_model = slug
                    emit("chat", ref=self.ref, actual=slug)

    def inspect(self, obj, event=None, depth=0, role=None):
        if self.path == "chat":
            if isinstance(obj, dict):
                report = {}
                author = obj.get("author")
                if role == "assistant" or (isinstance(author, dict) and author.get("role") == "assistant"):
                    report = modes(obj, "report", chat=True)
                path = obj.get("p", obj.get("path"))
                if isinstance(path, str) and path.startswith("/message/metadata/"):
                    field = path[len("/message/metadata/"):]
                    if field in ("reasoning_effort", "thinking_effort", "service_tier", "fast_mode", "speed_mode"):
                        report = modes({field: obj.get("v", obj.get("value"))}, "report", chat=True)
                changed = {k:v for k,v in report.items() if self.reported.get(k) != v}
                if changed:
                    self.reported.update(changed)
                    emit("chat", ref=self.ref, **changed)
                conversation = tag("chatgpt", obj.get("conversation_id"))
                if conversation and not getattr(self, "identified", False):
                    self.identified = True
                    emit("chat", ref=self.ref, conversation=conversation)
                if obj.get("type") in ("title_generation", "conversation_title"):
                    emit("chat", ref=self.ref, label=short_title(obj.get("title")))
                if obj.get("type") == "turn_summary":
                    emit("chat", ref=self.ref, heading=short_title(obj.get("summary")))
            return super().inspect(obj, event, depth, role)
        if not isinstance(obj, dict):
            return
        kind = obj.get("type")
        if kind == "error":
            self.take_selection()
            return
        if kind == "responsesapi.websocket_timing":
            timing(obj)
            return
        if kind == "codex.rate_limits":
            quota(obj)
            return
        if kind in ("response.output_text.delta", "response.function_call_arguments.delta",
                    "response.custom_tool_call_input.delta", "response.output_item.added",
                    "response.output_item.done", "response.compaction.compacting"):
            rid = obj.get("response_id")
            key = tag("response", rid)
            if rid is None and len(self.active) == 1:
                key = next(iter(self.active))
            if key not in self.active:
                return
            if kind == "response.compaction.compacting":
                emit("call", ref=key, compact=True)
            elif kind.startswith("response.output_item."):
                fields = output_fields([obj.get("item")])
                if fields:
                    emit("call", ref=key, **fields)
            elif self.active[key] is False:
                self.active[key] = True
                emit("call", ref=key, first=True)
            return
        if not kind and obj.get("id") and (self.path == "compact" or obj.get("object") in ("response", "response.compaction")):
            kind = {"failed": "response.failed", "cancelled": "response.cancelled",
                    "incomplete": "response.incomplete"}.get(obj.get("status"), "response.completed")
            obj = {"response": obj}
        if kind != "response.created" and kind not in END:
            return
        res = obj.get("response")
        if not isinstance(res, dict):
            return
        key = tag("response", res.get("id"))
        if not key:
            emit("gap")
            return
        if kind == "response.created":
            if len(self.active) >= 64:
                emit("gap")
                return
            self.active[key] = False
            emit("call", ref=key, state="live", actual=model(res.get("model")),
                 **self.take_selection(), **modes(res, "report"))
        else:
            selected = self.take_selection() if key not in self.active and not self.active else {}
            self.active.pop(key, None)
            u = res.get("usage") or {}
            if not isinstance(u, dict):
                u = {}
            i, o = u.get("input_tokens_details"), u.get("output_tokens_details")
            i = i if isinstance(i, dict) else {}
            o = o if isinstance(o, dict) else {}
            selected.update(output_fields(res.get("output")))
            if self.path == "compact" or res.get("object") == "response.compaction":
                selected["compact"] = True
            emit("call", ref=key, state=END[kind], actual=model(res.get("model")),
                 inp=number(u.get("input_tokens")), out=number(u.get("output_tokens")),
                 cache=number(i.get("cached_tokens", u.get("cached_input_tokens"))),
                 writes=number(i.get("cache_write_tokens", u.get("cache_write_input_tokens"))),
                 reason=number(o.get("reasoning_tokens", u.get("reasoning_output_tokens"))),
                 **selected, **modes(res, "report"))

    def finish(self, state):
        if self.finished:
            return
        self.finished = True
        if self.path == "chat":
            emit("chat", ref=self.ref, state="done" if self.terminal else state)
        for key in self.active:
            emit("call", ref=key, state="lost")
        self.active.clear()


class Relay:
    def __init__(self):
        self.clients = {}
        self.streams = {}

    def running(self):
        self.task = asyncio.create_task(self.watch())

    async def watch(self):
        for _ in range(140):
            addresses = set(ctx.master.addons.get("proxyserver").listen_addrs())
            if addresses:
                opt = ctx.options
                if (len(addresses) != 1 or next(iter(addresses))[0] != "127.0.0.1" or
                        opt.save_stream_file or opt.store_streamed_bodies or opt.ssl_insecure or
                        len(opt.mode) != 1 or opt.mode[0] != f"regular@127.0.0.1:{PORT}" or not opt.allow_hosts):
                    break
                actual = next(iter(addresses))[1]
                if PORT and actual != PORT:
                    break
                emit("ready", port=actual)
                if os.name == "posix":
                    from access import runner_alive
                    while runner_alive():
                        await asyncio.sleep(2)
                    break
                from access import K, ROOT
                import ctypes as c
                from ctypes import wintypes as w
                K.WaitForSingleObject.argtypes = [w.HANDLE, w.DWORD]
                runner = K.OpenProcess(0x100000, False, ROOT)
                if runner:
                    try:
                        while K.WaitForSingleObject(runner, 0) == 258:
                            await asyncio.sleep(2)
                    finally:
                        K.CloseHandle(runner)
                break
            await asyncio.sleep(.05)
        ctx.master.shutdown()

    def client_connected(self, client):
        try:
            role = identify(client)
        except Exception:
            role = None
        if (FIXTURE and role == "self") or (not FIXTURE and role in ("app", "codex")):
            self.clients[client.id] = role
        else:
            client.error = "Not a registered Coroxy client"
            emit("denied")

    def client_disconnected(self, client):
        self.clients.pop(client.id, None)

    def http_connect(self, flow):
        if self.clients.get(flow.client_conn.id) not in ("codex", "app") or flow.request.port != 443:
            flow.response = http.Response.make(403, b"")

    def requestheaders(self, flow):
        req = flow.request
        role = self.clients.get(flow.client_conn.id)
        p = req.path.split("?", 1)[0].rstrip("/")
        if not role or (role == "self" and not FIXTURE):
            flow.response = http.Response.make(403, b"")
            return
        if FIXTURE:
            if role != "self" or req.host != "127.0.0.1" or req.port != FIXTURE:
                flow.response = http.Response.make(403, b"")
                return
        elif req.host.lower() not in CHAT or req.port != 443:
            return
        if p in (ROOT + "/responses", "/v1/responses"):
            flow.metadata["monitor"] = "call"
        elif p in (ROOT + "/responses/compact", ROOT + "/compact", "/v1/responses/compact"):
            flow.metadata["monitor"] = "compact"
            flow.metadata["compact_start"] = time.time_ns() // 1000000
        elif p in ("/backend-api/f/conversation", "/backend-api/conversation") and req.method == "POST":
            flow.metadata["monitor"] = "chat"
        if flow.metadata.get("monitor"):
            flow.metadata["ref"] = tag("flow", flow.id)
            if flow.metadata["monitor"] == "chat":
                emit("chat", ref=flow.metadata["ref"], state="live")

    def request(self, flow):
        path = flow.metadata.get("monitor")
        r = flow.request
        if not path or not r.raw_content or len(r.raw_content) > LIMIT or "json" not in r.headers.get("content-type", ""):
            return
        try:
            data = json.loads(r.content)
            if not isinstance(data, dict):
                return
            selected = model(data.get("model"))
            if path == "chat":
                emit("chat", ref=flow.metadata["ref"], requested=selected,
                     conversation=tag("chatgpt", data.get("conversation_id")),
                     project=tag("project", data.get("project_id")), **modes(data, "request", chat=True))
            else:
                flow.metadata["selected"] = selection(data, path == "compact")
        except Exception:
            emit("gap")

    def responseheaders(self, flow):
        path = flow.metadata.get("monitor")
        if not path or not flow.response:
            return
        res = flow.response
        if res.status_code == 101:
            return
        if res.status_code >= 400:
            self.complete(flow, "error")
            return
        enc = res.headers.get("content-encoding", "identity").lower()
        observer = Stream(path, flow.metadata["ref"], enc)
        fields = flow.metadata.get("selected", {})
        if path == "compact":
            fields.update(compact=True, request_start=flow.metadata["compact_start"])
        if fields:
            observer.select(fields)
        self.streams[flow.id] = observer
        if "text/event-stream" in res.headers.get("content-type", "").lower():
            res.stream = observer.feed

    def response(self, flow):
        if flow.response.status_code == 101:
            return
        observer = self.streams.get(flow.id)
        if observer and not flow.response.stream and flow.response.raw_content and len(flow.response.raw_content) < LIMIT:
            try:
                observer.packet(flow.response.content)
            except Exception:
                emit("gap")
        self.complete(flow, "lost")

    def complete(self, flow, state):
        observer = self.streams.pop(flow.id, None)
        if observer:
            observer.finish(state)
        elif flow.metadata.get("monitor") == "chat" and not flow.metadata.get("closed"):
            emit("chat", ref=flow.metadata["ref"], state=state)
        flow.metadata["closed"] = True

    def error(self, flow):
        self.complete(flow, "lost")

    def websocket_start(self, flow):
        if flow.metadata.get("monitor") in ("call", "compact"):
            self.streams[flow.id] = Stream(flow.metadata["monitor"], flow.metadata["ref"])

    def websocket_message(self, flow):
        observer = self.streams.get(flow.id)
        messages = flow.websocket.messages
        msg = messages[-1]
        if len(messages) > 1:
            del messages[:-1]
        if not observer:
            return
        try:
            if not msg.from_client:
                observer.packet(msg.content)
            elif len(msg.content) < LIMIT:
                packet = json.loads(msg.content)
                if isinstance(packet, dict) and packet.get("type") == "response.create":
                    cfg = packet.get("response")
                    cfg = cfg if isinstance(cfg, dict) else packet
                    observer.select(selection(cfg, observer.path == "compact"))
            else:
                observer.select({})
                emit("gap")
        except Exception:
            emit("gap")

    def websocket_end(self, flow):
        self.complete(flow, "lost")

    def tls_failed_client(self, data):
        emit("tlsClientError")

    def tls_failed_server(self, data):
        emit("tlsServerError")


addons = [Relay()]
