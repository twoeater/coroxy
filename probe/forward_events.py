"""Metadata only. Never use body text, an opaque token or a chat message as a label."""
import json
import os
import re
import time
import uuid
import zlib

LIMIT = 2 * 1024 * 1024
MATCH = os.environ.get("COROXY_TRIAL_MATCH", "")
MODEL = re.compile(r"(?:auto|default|gpt|chatgpt|codex|o[0-9]|text-|openai-)[a-zA-Z0-9_.:-]{0,80}")
USAGE = {
    "input_tokens": "input", "output_tokens": "output", "total_tokens": "total",
    "prompt_tokens": "input", "completion_tokens": "output", "cached_tokens": "cached",
    "reasoning_tokens": "reasoning", "inputTokens": "input", "outputTokens": "output",
    "totalTokens": "total", "cachedInputTokens": "cached", "reasoningOutputTokens": "reasoning"
}
MODELS = {"model": "model", "model_slug": "slug", "default_model_slug": "defaultSlug",
          "requested_model": "requestedModel", "response_model": "responseModel",
          "model_name": "modelName", "resolved_model": "resolvedModel",
          "selected_model": "selectedModel", "actual_model": "actualModel"}
SIGNALS = {
    "response.created": "created", "response.in_progress": "progress",
    "response.completed": "completed", "response.failed": "failed",
    "response.cancelled": "cancelled", "response.incomplete": "incomplete",
    "response.output_text.delta": "textDelta", "message_stream_complete": "streamComplete",
    "message_start": "messageStart", "message_stop": "messageEnd",
    "model_request_start": "modelStart", "model_request_end": "modelEnd",
    "turn.started": "turnStart", "turn.completed": "turnEnd",
    "conversation_turn_started": "turnStart", "conversation_turn_completed": "turnEnd",
    "model_switch": "routing", "model_reroute": "routing", "model_rerouted": "routing",
    "model/rerouted": "routing", "model_switcher": "routingHint",
}
SKIP = {"content", "text", "parts", "arguments", "instructions", "prompt", "input", "output",
        "messages", "mapping", "history", "title", "url", "headers", "cookies", "token",
        "conversation_token", "access_token", "authorization", "attachments", "citations",
        "images", "files", "references", "tools", "context", "user", "account"}
LABELS = {}


def now():
    return time.time_ns() // 1000000


def emit(kind, **data):
    print("COROXY " + json.dumps(dict(kind=kind, ms=now(), **data), separators=(",", ":"),
                                 allow_nan=False), flush=True)


def number(value):
    return value if type(value) is int and 0 <= value < 2**53 else None


def label(kind, value):
    if not isinstance(value, str) or not 1 <= len(value) <= 192:
        return None
    labels = LABELS.setdefault(kind, {})
    if len(labels) >= 2048 and value not in labels:
        return None
    return labels.setdefault(value, len(labels) + 1)


def scope(value):
    # A non-secret, single-trial consistency check. It is not an access control.
    if not MATCH or not isinstance(value, str):
        return None
    try:
        return uuid.UUID(value).int % 9007199254740881 == int(MATCH)
    except (ValueError, OverflowError):
        return None


def model(value):
    return value if isinstance(value, str) and MODEL.fullmatch(value) else None


def decode_body(encoding):
    if encoding in ("", "identity"):
        return lambda b: b
    if encoding in ("gzip", "deflate"):
        stream = zlib.decompressobj(31 if encoding == "gzip" else 15)
        return lambda b: stream.decompress(b, LIMIT + 1)
    if encoding == "br":
        import brotli
        return brotli.Decompressor().process
    if encoding == "zstd":
        import zstandard
        return zstandard.ZstdDecompressor().decompressobj().decompress
    raise ValueError()


class Observation:
    """One live response. A message ID, turn ID and model-call ID are distinct."""
    def __init__(self, channel, stream, target=None, encoding=""):
        self.channel = channel
        self.stream = stream
        self.target = target
        self.emitted = set()
        self.packets = 0
        self.buf = bytearray()
        self.lines = []
        self.size = 0
        self.dropping = False
        self.decode = None
        try:
            self.decode = decode_body(encoding)
        except Exception:
            self.send("unsupported")

    def send(self, signal, **fields):
        clean = {k: v for k, v in fields.items() if v is not None}
        key = (signal, self.target, tuple(sorted(clean.items())))
        if key in self.emitted:
            return
        if len(self.emitted) >= 300:
            if len(self.emitted) == 300:
                emit("capped", channel=self.channel, stream=self.stream)
                self.emitted.add(None)
            return
        self.emitted.add(key)
        emit("signal", channel=self.channel, stream=self.stream, signal=signal,
             target=self.target, **clean)

    def inspect(self, value, event=None, depth=0, role=None):
        if depth > 14:
            self.send("tooDeep")
            return
        if isinstance(value, list):
            for child in value[:256]:
                if isinstance(child, (dict, list)):
                    self.inspect(child, None, depth+1, role)
            if len(value) > 256:
                self.send("capped")
            return
        if not isinstance(value, dict):
            return
        check = scope(value.get("conversation_id", value.get("conversationId")))
        if check is not None:
            self.target = check
            if check:
                self.send("target")
        if self.target is False:
            return
        name = value.get("type", event)
        if not isinstance(name, str):
            name = ""
        signal = SIGNALS.get(name)
        author = value.get("author")
        if isinstance(author, dict):
            role = author.get("role")
        elif isinstance(value.get("role"), str):
            role = value["role"]
        if role not in ("assistant", "tool", "system", "user"):
            role = None
        if role == "user":
            return
        info = {}
        for key, field in MODELS.items():
            if model(value.get(key)):
                info[field] = value[key]
        for key, field in USAGE.items():
            if number(value.get(key)) is not None:
                info[field] = value[key]
        for source, dest in (("response_id", "response"), ("request_id", "request"),
                             ("model_request_id", "modelRequest"), ("turn_id", "turn"),
                             ("message_id", "message"), ("call_id", "call")):
            if source in value:
                info[dest] = label(dest, value[source])
        # The protocol's response object binds events, independently of the UI conversation.
        resp = value.get("response")
        if name.startswith("response.") and isinstance(resp, dict):
            info["response"] = label("response", resp.get("id"))
            info["responseModel"] = model(resp.get("model"))
            usage = resp.get("usage")
            if isinstance(usage, dict):
                for key, field in USAGE.items():
                    if number(usage.get(key)) is not None:
                        info[field] = usage[key]
        if role == "assistant" and "id" in value:
            info["message"] = label("message", value["id"])
        if "usage" in value or "token_usage" in value or "tokenUsage" in value:
            self.send("usageField")
        if "token_count" in value or "num_tokens" in value or "tokens" in value:
            self.send("tokenField")
        for k, v in value.items():
            if "token" in k.lower() and number(v) is not None:
                self.send("numericToken")
            if k in ("attempt_id", "attempt_number", "model_call_id", "invocation_id",
                     "inference_id", "model_response_id", "llm_request_id", "llm_call_id"):
                self.send("callField")
            if k in ("model_started_at", "model_finished_at", "inference_start",
                     "inference_end", "first_token_at", "last_token_at", "model_latency_ms"):
                self.send("timingField")
        if "model_switcher_deny" in value:
            self.send("switcherSetting")
        if "model_switch_reason" in value or "model_rerouted" in value or "model_switch" in value:
            self.send("switchField")
        if "is_complete" in value and value["is_complete"] is True:
            self.send("completeFlag")
        if value.get("end_turn") is True:
            self.send("endTurn", message=info.get("message"))
        if value.get("status") in ("finished_successfully", "interrupted", "cancelled", "stopped", "in_progress"):
            self.send("status", state=value["status"], message=info.get("message"))
        if any(k in value for k in ("model_switcher_deny", "model_switch_reason", "model_rerouted", "model_switch")):
            self.send("routingHint")
        if signal or info:
            self.send(signal or "metadata", role=role, **info)
        path = value.get("p", value.get("path", ""))
        last = path.rsplit("/", 1)[-1] if isinstance(path, str) else ""
        for key, child in value.items():
            if key in SKIP or key.endswith("_token"):
                continue
            if key in ("v", "value"):
                if last in MODELS and model(child):
                    self.send("metadata", **{MODELS[last]: child})
                elif last in USAGE and number(child) is not None:
                    self.send("metadata", **{USAGE[last]: child})
                elif "token" in last.lower() and number(child) is not None:
                    self.send("numericToken")
                elif last == "end_turn" and child is True:
                    self.send("endTurn")
                elif last == "status" and child in ("finished_successfully", "interrupted", "cancelled", "stopped", "in_progress"):
                    self.send("status", state=child)
                elif last in ("usage", "token_usage"):
                    self.send("usageField")
                elif last in ("content", "parts") or (isinstance(path, str) and "/content/" in path):
                    self.send("contentDelta")
                    continue
            if isinstance(child, (dict, list)):
                self.inspect(child, None, depth+1, role)
            elif (isinstance(child, str) and key in ("payload", "data", "event", "body", "encoded_item", "item")
                  and child.startswith(("{", "[", "data:")) and len(child) < LIMIT):
                self.packet(child.removeprefix("data:").strip(), depth+1)

    def packet(self, data, depth=0):
        if not data:
            return
        if data in (b"[DONE]", "[DONE]"):
            self.send("done")
            return
        if len(data) > LIMIT or depth > 14:
            self.send("capped")
            return
        # WebSocket notifications need not belong to the same conversation.
        saved = self.target
        try:
            obj = json.loads(data)
            self.packets += 1
            if self.stream == "sse" and self.packets in (1, 10, 50, 100, 200, 500, 1000):
                self.send("packets", packets=self.packets)
            self.send("parsed")
            self.inspect(obj, depth=depth)
        except (ValueError, UnicodeError, RecursionError):
            self.send("unparsed")
        except Exception:
            self.send("parseError")
        finally:
            if self.stream == "ws" and depth == 0:
                self.target = saved

    def line(self, line):
        line = line.removesuffix(b"\r")
        if not line:
            if self.lines and not self.dropping:
                self.packet(b"\n".join(self.lines))
            self.lines.clear()
            self.size, self.dropping = 0, False
        elif line.startswith(b"data:") and not self.dropping:
            self.size += len(line)
            if self.size > LIMIT:
                self.dropping = True
                self.lines.clear()
                self.send("capped")
            else:
                self.lines.append(line[5:].removeprefix(b" "))
        elif line.startswith(b"event:"):
            name = line[6:].strip().decode("ascii", "ignore")
            if name in SIGNALS:
                self.send(SIGNALS[name])

    def feed(self, chunk):
        if self.decode is None:
            return chunk
        try:
            data = self.decode(chunk) if chunk else b""
            if len(data) > LIMIT:
                self.send("capped")
                self.decode = None
                return chunk
            if not chunk:
                self.line(bytes(self.buf))
                self.line(b"")
                self.buf.clear()
            elif data:
                parts = data.split(b"\n")
                for i, part in enumerate(parts):
                    if len(self.buf)+len(part) > LIMIT:
                        self.dropping = True
                        self.buf.clear()
                        self.send("capped")
                    else:
                        self.buf.extend(part)
                    if i+1 < len(parts):
                        self.line(bytes(self.buf))
                        self.buf.clear()
        except Exception:
            self.send("decodeError")
            self.decode = None
        return chunk
