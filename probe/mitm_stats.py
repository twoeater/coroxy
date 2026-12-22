"""Response-only statistics for Coroxy's explicit localhost Responses gateway.

The reverse proxy has exactly one fixed upstream. No system proxy capture.
The addon never opens request bodies or emits headers, text, paths or raw IDs.
"""
import asyncio
import hashlib
import hmac
import json
import os
import re
import time
from mitmproxy import ctx, http

LIMIT = 2 * 1024 * 1024
MODEL = re.compile(r"(?:gpt|chatgpt|codex|o[0-9]|text-)[a-zA-Z0-9_.-]{0,80}")
KEY = bytes.fromhex(os.environ["COROXY_MATCH"])
PREFIX = "/probe-" + os.environ["COROXY_SCOPE"]
BASE = "/backend-api/codex"
TYPES = {
    "response.created": "created",
    "response.completed": "completed",
    "response.failed": "failed",
    "response.incomplete": "incomplete",
    "response.cancelled": "cancelled",
}


def emit(kind, **fields):
    print("COROXY " + json.dumps(dict(kind=kind, ms=time.time_ns() // 1000000, **fields),
                               separators=(",", ":"), allow_nan=False), flush=True)


def count(value):
    return value if type(value) is int and 0 <= value < 2**53 else None


def dictionary(value):
    return value if isinstance(value, dict) else {}


def tokens(obj):
    u = dictionary(obj)
    inp, out = count(u.get("input_tokens")), count(u.get("output_tokens"))
    if inp is None or out is None:
        return None
    details = dictionary(u.get("input_tokens_details"))
    reasoning = dictionary(u.get("output_tokens_details"))
    return dict(input=inp, output=out, total=count(u.get("total_tokens")),
                cachedInput=count(details.get("cached_tokens")),
                cacheWriteInput=count(details.get("cache_write_tokens")),
                reasoningOutput=count(reasoning.get("reasoning_tokens")))


def tag(value):
    if isinstance(value, str) and 0 < len(value) <= 256:
        return hmac.new(KEY, value.encode(), hashlib.sha256).hexdigest()
    return None


class Observer:
    """One HTTP exchange or WebSocket. A connection may contain many responses."""
    def __init__(self, transport):
        self.transport = transport
        self.pending = {}
        self.buf = bytearray()
        self.data = []
        self.size = 0
        self.skip = False

    def event(self, raw):
        if not raw or raw == b"[DONE]":
            return
        if len(raw) > LIMIT:
            emit("oversize")
            return
        try:
            obj = dictionary(json.loads(raw))
        except (ValueError, RecursionError, UnicodeError):
            emit("unreadable")
            return
        name = obj.get("type")
        if not isinstance(name, str):
            return
        payload = dictionary(obj.get("response"))
        if name in TYPES:
            ref = tag(payload.get("id"))
            if not ref:
                emit("missing_id")
                return
            model = payload.get("model")
            if not isinstance(model, str) or not MODEL.fullmatch(model):
                model = None
            stage = TYPES[name]
            if stage == "created":
                if len(self.pending) >= 64:
                    emit("oversize")
                    return
                self.pending[ref] = set()
            else:
                self.pending.pop(ref, None)
            emit(stage, transport=self.transport, ref=ref, model=model,
                 usage=tokens(payload.get("usage")))
        elif name in ("response.output_text.delta", "response.function_call_arguments.delta"):
            # Emit only the time of the first text/tool fragment. Do not read its value.
            ref = tag(obj.get("response_id"))
            if ref is None and len(self.pending) == 1:
                ref = next(iter(self.pending))
            seen = self.pending.get(ref)
            marker = "first_text" if name == "response.output_text.delta" else "first_tool"
            if seen is not None and marker not in seen:
                seen.add(marker)
                emit(marker, transport=self.transport, ref=ref)

    def line(self, line):
        line = line.removesuffix(b"\r")
        if not line:
            if self.data and not self.skip:
                self.event(b"\n".join(self.data))
            self.data.clear()
            self.size = 0
            self.skip = False
        elif line.startswith(b"data:") and not self.skip:
            self.size += len(line)
            if self.size > LIMIT:
                self.skip = True
                self.data.clear()
                emit("oversize")
            else:
                self.data.append(line[5:].removeprefix(b" "))

    def feed(self, chunk):
        if not chunk:
            if self.buf:
                self.line(bytes(self.buf))
                self.buf.clear()
            self.line(b"")
            return
        parts = chunk.split(b"\n")
        for i, part in enumerate(parts):
            if len(self.buf) + len(part) > LIMIT:
                if not self.skip:
                    emit("oversize")
                self.skip = True
                self.buf.clear()
                self.buf.extend(b"!")
            else:
                self.buf.extend(part)
            if i < len(parts) - 1:
                self.line(bytes(self.buf))
                self.buf.clear()


class Stats:
    def __init__(self):
        self.ready = None
        self.ws = {}

    def running(self):
        self.ready = asyncio.create_task(self.startup())

    async def startup(self):
        for _ in range(100):
            # HTTPS reverse mode can report the same local address twice
            # (TCP and UDP). Accept a single distinct loopback endpoint only.
            addrs = list(set(ctx.master.addons.get("proxyserver").listen_addrs()))
            if addrs:
                if (len(addrs) != 1 or addrs[0][0] != "127.0.0.1" or ctx.options.ssl_insecure
                        or ctx.options.save_stream_file or not ctx.options.mode[0].startswith("reverse:")):
                    break
                emit("ready", port=addrs[0][1])
                # Limit lifetime even if the invoking program exits unexpectedly.
                await asyncio.sleep(min(int(os.environ["COROXY_LIFETIME"]), 660))
                break
            await asyncio.sleep(.05)
        ctx.master.shutdown()

    def requestheaders(self, flow: http.HTTPFlow):
        # The private path is generated afresh for this one test client. The
        # public upstream path is fixed. Never proxy another API or login.
        path, sep, query = flow.request.path.partition("?")
        if (flow.client_conn.peername[0] != "127.0.0.1"
                or path not in (PREFIX + BASE + "/responses", PREFIX + BASE + "/models")
                or flow.request.method not in ("GET", "POST")):
            flow.response = http.Response.make(403, b"")
            emit("blocked")
            return
        flow.request.path = path[len(PREFIX):] + sep + query
        if path.endswith("/responses"):
            flow.metadata["coroxy"] = True
            emit("endpoint")
        else:
            emit("catalog")

    def responseheaders(self, flow: http.HTTPFlow):
        if not flow.metadata.get("coroxy"):
            return
        res = flow.response
        if res.status_code == 101:
            return
        if res.status_code != 200:
            emit("http_error", code=res.status_code)
            return
        if "text/event-stream" not in res.headers.get("content-type", "").lower():
            emit("non_sse")
            return
        if res.headers.get("content-encoding", "identity").lower() not in ("", "identity"):
            res.stream = True
            emit("encoded")
            return
        observer = Observer("sse")

        def passthrough(chunk):
            try:
                observer.feed(chunk)
            except Exception:
                emit("parse_error")
            return chunk

        res.stream = passthrough
        emit("sse")

    def websocket_start(self, flow: http.HTTPFlow):
        if flow.metadata.get("coroxy"):
            self.ws[flow.id] = Observer("ws")
            emit("ws")

    def websocket_message(self, flow: http.HTTPFlow):
        observer = self.ws.get(flow.id)
        if observer is None:
            return
        msg = flow.websocket.messages[-1]
        if msg.from_client:
            return
        try:
            observer.event(msg.content)
        except Exception:
            emit("parse_error")

    def websocket_end(self, flow: http.HTTPFlow):
        self.ws.pop(flow.id, None)

    def error(self, flow: http.HTTPFlow):
        emit("transport_error")

    def tls_failed_client(self, data):
        emit("client_tls_error")

    def tls_failed_server(self, data):
        emit("upstream_tls_error")


addons = [Stats()]
