"""Private mitmdump child of the interactive Coroxy body viewer."""
import asyncio
import ctypes
import os
from pathlib import Path
import sys

from mitmproxy import ctx, http

sys.path.insert(0, str(Path(__file__).resolve().parent))
from body_view import BodyStream, render
# mitmdump reloads the entry script, but Python caches its helper modules.
if "codex_events" in sys.modules:
    import importlib
    importlib.reload(sys.modules["codex_events"])
from codex_events import CodexEvents
from forward_events import LIMIT
from forward_owner import K, ROOT, owner

HOSTS = {"chatgpt.com", "www.chatgpt.com", "chat.openai.com", "api.openai.com"}
PATHS = {"/backend-api/codex/responses", "/v1/responses",
         "/backend-api/f/conversation", "/backend-api/conversation"}
FULL = bool(os.environ.get("COROXY_FULL_HOSTS"))
if FULL:
    from full_body import FullStream, NDJSON, SessionBody, route
    HOSTS = set(os.environ["COROXY_FULL_HOSTS"].split(","))


def show(channel, kind, value):
    if value:
        # Frozen Windows builds can ignore PYTHONIOENCODING. The parent always
        # decodes this private pipe as UTF-8, irrespective of the console code page.
        size = 8192 if FULL else len(value)
        count = (len(value) + size - 1) // size
        for i in range(count):
            prefix = f"[{i+1}/{count}] " if count > 1 else ""
            part = value[i*size:(i+1)*size]
            sys.stdout.buffer.write(f"BODY {channel} {kind} {prefix}{part}\n".encode("utf-8", "replace"))
        sys.stdout.buffer.flush()


class ConsoleBodies:
    def __init__(self):
        self.next_channel = 0

    def running(self):
        self.task = asyncio.create_task(self.watch_parent())

    async def watch_parent(self):
        K.OpenProcess.argtypes = [ctypes.c_uint32, ctypes.c_int, ctypes.c_uint32]
        K.OpenProcess.restype = ctypes.c_void_p
        K.WaitForSingleObject.argtypes = [ctypes.c_void_p, ctypes.c_uint32]
        parent = K.OpenProcess(0x100000, False, ROOT)
        try:
            if not parent:
                return
            for _ in range(150):
                addrs = set(ctx.master.addons.get("proxyserver").listen_addrs())
                if addrs:
                    opt = ctx.options
                    if (len(addrs) != 1 or next(iter(addrs))[0] != "127.0.0.1"
                            or opt.ssl_insecure or opt.save_stream_file or opt.store_streamed_bodies
                            or not opt.allow_hosts or len(opt.mode) != 1
                            or not opt.mode[0].startswith("regular@127.0.0.1:")):
                        return
                    print("READY", next(iter(addrs))[1], flush=True)
                    while K.WaitForSingleObject(parent, 0) == 258:
                        await asyncio.sleep(1)
                    return
                await asyncio.sleep(.05)
        finally:
            if parent:
                K.CloseHandle(parent)
            ctx.master.shutdown()

    def client_connected(self, client):
        try:
            if (client.peername[0] == client.sockname[0] == "127.0.0.1"
                    and owner(client.peername[1], client.sockname[1]) == ROOT):
                return
        except Exception:
            pass
        client.error = "Not the Coroxy launcher"

    def http_connect(self, flow):
        if flow.request.host.lower() not in HOSTS or flow.request.port != 443:
            flow.response = http.Response.make(403, b"")

    def requestheaders(self, flow):
        r = flow.request
        if r.host.lower() not in HOSTS or r.port != 443:
            flow.response = http.Response.make(403, b"")
            return
        path = r.path.split("?", 1)[0].rstrip("/")
        if FULL:
            path = route(r.path)
            if path is None:
                return
            path = r.host.lower() + path
        elif path not in PATHS or not (r.method == "POST" or (
                r.method == "GET" and r.headers.get("upgrade", "").lower() == "websocket")):
            return
        self.next_channel += 1
        flow.metadata["viewer"] = self.next_channel
        show(self.next_channel, "REQ", r.method+" "+path)

    @staticmethod
    def body(channel, label, msg):
        if FULL:
            try:
                mime = msg.headers.get("content-type", "").partition(";")[0].strip().lower()
                kind = "JSON" if mime.endswith("json") else "BODY"
                show(channel, label+" "+kind, SessionBody().render(msg.content, mime))
            except Exception:
                show(channel, label, "[본문 디코딩 실패]")
            return
        if not msg.raw_content:
            return
        if len(msg.raw_content) > LIMIT:
            show(channel, label, "[큰 본문 생략]")
            return
        try:
            show(channel, label+" JSON", render(msg.content))
        except Exception:
            show(channel, label, "[본문 디코딩 실패]")

    def request(self, flow):
        if channel := flow.metadata.get("viewer"):
            self.body(channel, "REQ", flow.request)

    def responseheaders(self, flow):
        res = flow.response
        channel = flow.metadata.get("viewer")
        if res is None:
            return
        if channel and (FULL or res.status_code != 101):
            show(channel, "RES", "HTTP "+str(res.status_code))
        if res.status_code == 101:
            return
        mime = res.headers.get("content-type", "").partition(";")[0].strip().lower()
        if mime == "text/event-stream" or (FULL and mime in NDJSON):
            if channel:
                codec = res.headers.get("content-encoding", "identity").lower()
                res.stream = (FullStream(channel, codec, show, mime in NDJSON) if FULL
                              else BodyStream(channel, codec, show)).feed
            else:
                res.stream = True

    def response(self, flow):
        if (channel := flow.metadata.get("viewer")) and not flow.response.stream and flow.response.status_code != 101:
            self.body(channel, "RES", flow.response)

    def websocket_message(self, flow):
        messages = flow.websocket.messages
        msg = messages[-1]
        if len(messages) > 1:
            del messages[:-1]
        if channel := flow.metadata.get("viewer"):
            label = "REQ WS" if msg.from_client else "RES WS"
            if FULL:
                # Compact patches may refer to the previous frame on this connection.
                state = SessionBody()
                state.private_patch, state.hidden_message = flow.metadata.get(label, (False, False))
                mime = "" if getattr(msg, "is_text", True) else "application/octet-stream"
                try:
                    show(channel, label, state.render(msg.content, mime))
                    flow.metadata[label] = (state.private_patch, state.hidden_message)
                except Exception:
                    show(channel, label, "[프레임 디코딩 실패]")
            else:
                show(channel, label, render(msg.content))

    def tls_failed_client(self, data):
        print("FAULT client-tls", flush=True)

    def tls_failed_server(self, data):
        print("FAULT server-tls", flush=True)


addons = [ConsoleBodies(), CodexEvents(Path(__file__).resolve().parents[1] / "logs")]
