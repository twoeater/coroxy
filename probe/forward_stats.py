"""Explicit regular proxy for a signed Windows test instance. No flow dump."""
import asyncio
import json
import os
import re
from mitmproxy import ctx, http
from forward_owner import role
from forward_events import emit, Observation, scope, model, LIMIT

FIXTURE = int(os.environ.get("COROXY_FIXTURE", "0"))
HOSTS = {"chatgpt.com": "chat", "www.chatgpt.com": "chat", "ws.chatgpt.com": "ws",
         "chat.openai.com": "chat", "desktop.chat.openai.com": "desktop", "api.openai.com": "api"}


def destination(host, port):
    if FIXTURE:
        return "fixture" if host == "127.0.0.1" and port == FIXTURE else "other"
    return HOSTS.get(host.lower(), "other") if port == 443 else "other"


def endpoint(req):
    p = req.path.split("?", 1)[0].lower().rstrip("/")
    if "/codex/" in p:
        return "codex"
    if p.endswith("/responses"):
        return "responses"
    if p.endswith(("/conversation", "/conversations")) and req.method == "POST":
        return "conversation"
    if p.endswith(("/stop", "/cancel", "/abort", "/interrupt", "/stop_generating")):
        return "stop"
    if p.endswith(("/prepare", "/prepare_conversation")):
        return "prepare"
    if p.endswith(("/resume", "/stream")):
        return "resume"
    if "conversation" in p:
        return "conversationOther"
    if "turn" in p:
        return "turn"
    if "websocket" in p or p.endswith(("/ws", "/wss")):
        return "socket"
    return "other"


class Trial:
    def __init__(self):
        self.active = {}
        self.channels = 0
        self.serial = 0
        self.ws = {}
        self.trials = set()
        self.live = {}

    def running(self):
        self.watch = asyncio.create_task(self.startup())

    async def startup(self):
        for _ in range(120):
            addrs = list(set(ctx.master.addons.get("proxyserver").listen_addrs()))
            if addrs:
                opt = ctx.options
                if (len(addrs) != 1 or addrs[0][0] != "127.0.0.1" or opt.ssl_insecure
                        or opt.save_stream_file or opt.store_streamed_bodies or not opt.allow_hosts
                        or len(opt.mode) != 1 or not opt.mode[0].startswith("regular@127.0.0.1:")):
                    break
                emit("ready", port=addrs[0][1])
                await asyncio.sleep(660 if not FIXTURE else 50)
                break
            await asyncio.sleep(.05)
        ctx.master.shutdown()

    def client_connected(self, client):
        try:
            owner = role(client, FIXTURE)
        except Exception:
            owner = None
            emit("guardError")
        if not owner:
            client.error = "Outside temporary test scope"
            emit("denied")
            return
        self.serial += 1
        self.active[client.id] = self.serial
        emit("open", conn=self.serial, port=client.peername[1], owner=owner)

    def note(self, name, client, **fields):
        conn = self.active.get(client.id)
        if conn:
            emit(name, conn=conn, **fields)

    def client_disconnected(self, client):
        self.note("close", client)
        self.active.pop(client.id, None)

    def http_connect(self, flow):
        req = flow.request
        group = destination(req.host, req.port)
        if flow.client_conn.id not in self.active or (FIXTURE and group != "fixture"):
            flow.response = http.Response.make(403, b"")
            return
        self.note("connect", flow.client_conn, group=group)

    def server_connected(self, data):
        self.note("up", data.client)

    def server_connect_error(self, data):
        self.note("upError", data.client)

    def tls_established_client(self, data):
        self.note("tls", data.context.client)

    def tls_failed_client(self, data):
        reason = str(data.context.client.error or "").lower()
        self.note("clientTlsError", data.context.client, rejected="cert" in reason)

    def tls_failed_server(self, data):
        self.note("serverTlsError", data.context.client)

    def requestheaders(self, flow):
        req = flow.request
        group = destination(req.host, req.port)
        if flow.client_conn.id not in self.active or (FIXTURE and group != "fixture"):
            flow.response = http.Response.make(403, b"")
            return
        if group == "other":
            return
        route = endpoint(req)
        self.channels += 1
        flow.metadata.update(channel=self.channels, route=route)
        if (route == "conversationOther" and req.method == "GET" and self.trials
                and scope(req.path.split("?", 1)[0].rstrip("/").rsplit("/", 1)[-1])):
            flow.metadata["check_last"] = True
        self.note("request", flow.client_conn, channel=self.channels, route=route, group=group,
                  post=req.method == "POST", h2=req.http_version.startswith("HTTP/2"))

    def request(self, flow):
        channel = flow.metadata.get("channel")
        if not channel or flow.metadata["route"] not in ("conversation", "stop", "resume", "prepare", "turn"):
            return
        req = flow.request
        if req.method != "POST" or "json" not in req.headers.get("content-type", "").lower():
            return
        if not req.raw_content or len(req.raw_content) > LIMIT:
            return
        try:
            obj = json.loads(req.content)
            if not isinstance(obj, dict):
                return
            match = scope(obj.get("conversation_id", obj.get("conversationId")))
            flow.metadata["target"] = match
            if match and flow.metadata["route"] == "conversation":
                self.trials.add(channel)
            if match is not False:
                emit("selection", channel=channel, target=match, requestedModel=model(obj.get("model")))
        except Exception:
            emit("requestUnreadable", channel=channel)

    def responseheaders(self, flow):
        ch = flow.metadata.get("channel")
        if not ch:
            return
        res = flow.response
        mime = res.headers.get("content-type", "").lower()
        codec = res.headers.get("content-encoding", "identity").lower()
        stream = ("ws" if res.status_code == 101 else "sse" if "text/event-stream" in mime
                  else "json" if "json" in mime else "other")
        emit("headers", channel=ch, stream=stream, status=res.status_code,
             codec=codec if codec in ("gzip", "deflate", "br", "zstd", "identity") else "other")
        flow.metadata["stream"] = stream
        if flow.metadata["route"] == "codex" or flow.metadata.get("target") is False:
            if stream == "sse":
                res.stream = True
            return
        if stream == "sse":
            observer = Observation(ch, "sse", flow.metadata.get("target"), codec)
            self.live[ch] = observer
            res.stream = observer.feed

    def finish(self, ch):
        observer = self.live.pop(ch, None)
        if observer:
            emit("count", channel=ch, packets=observer.packets)

    def response(self, flow):
        ch = flow.metadata.get("channel")
        if not ch:
            return
        self.finish(ch)
        if (flow.metadata.get("check_last") and flow.metadata.get("stream") == "json"
                and flow.response.raw_content and len(flow.response.raw_content) <= LIMIT):
            # Accept only a current assistant message already seen in this
            # session. Ignore the conversation tree, body, and all other turns.
            from forward_events import LABELS
            try:
                tree = json.loads(flow.response.content)
                current = tree.get("current_node")
                if current in LABELS.get("message", {}):
                    msg = tree.get("mapping", {}).get(current, {}).get("message") or {}
                    if msg.get("author", {}).get("role") == "assistant":
                        audit = Observation(ch, "json", True)
                        audit.send("latest")
                        audit.inspect(msg.get("metadata"))
            except Exception:
                emit("unreadable", channel=ch)
        if (flow.metadata.get("stream") == "json" and flow.metadata.get("target") is not False
                and flow.metadata["route"] in ("conversation", "turn", "resume", "responses", "stop")
                and flow.request.method == "POST" and flow.response.raw_content
                and len(flow.response.raw_content) <= LIMIT):
            try:
                Observation(ch, "json", flow.metadata.get("target")).packet(flow.response.content)
            except Exception:
                emit("unreadable", channel=ch)
        emit("end", channel=ch)

    def error(self, flow):
        if ch := flow.metadata.get("channel"):
            self.finish(ch)
            msg = str(flow.error or "").lower()
            emit("error", channel=ch, reset="reset" in msg or "cancel" in msg)

    def websocket_start(self, flow):
        if flow.metadata.get("channel") and flow.metadata["route"] != "codex":
            ch = flow.metadata["channel"]
            self.ws[flow.id] = Observation(ch, "ws")
            emit("wsStart", channel=ch)

    def websocket_message(self, flow):
        observer = self.ws.get(flow.id)
        if not observer:
            return
        msg = flow.websocket.messages[-1]
        if not msg.from_client:
            emit("frame", channel=observer.channel, binary=not msg.is_text)
            observer.packet(msg.content)

    def websocket_end(self, flow):
        if observer := self.ws.pop(flow.id, None):
            emit("wsEnd", channel=observer.channel)


addons = [Trial()]
