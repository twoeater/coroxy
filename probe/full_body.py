"""Session viewer. Only return display strings to the interactive console."""
import json
import re
from urllib.parse import parse_qsl, unquote
import zlib

from body_view import CONTROL, SECRET
from forward_events import decode_body

MASK = "[가림]"
PRIVATE_PATH = re.compile(
    r"/(?:auth|oauth2?|login|log-in|logout|sign-?in|sign-?up|callback|sso|mfa|otp|"
    r"password|credentials?|api[-_]?keys?|tokens?|refresh|billing|payments?|sentinel)(?:/|$)", re.I)
PRIVATE_FIELD = re.compile(
    r"(?:authorization|cookies?|password|passcode|secret|apikey|privatekey|token|"
    r"signature|csrf|credentials?|encryptedcontent|instructions|systemprompt|developerprompt)$")
PRIVATE_TYPE = re.compile(r"reasoning(?!_effort)|analysis|thoughts?|encrypted|chain_of_thought", re.I)
SIGNED_QUERY = re.compile(r"(?i)([?&](?:sig|[^=&\s]*(?:signature|token|api[-_]?key|credential))=)[^&\s#]+")
INLINE_SECRET = re.compile(
    r"""(?i)(["'](?:[\w-]*token|authorization|cookies?|api[_-]?key|password|secret|credentials?)["']\s*:\s*)"""
    r"""(?:"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*')""")
TEXT_TYPES = {"application/json", "application/xml", "application/javascript", "application/graphql",
              "application/x-www-form-urlencoded", "application/x-ndjson", "application/ndjson"}
NDJSON = {"application/x-ndjson", "application/ndjson"}


def safe_string(value):
    value = INLINE_SECRET.sub(r'\1"' + MASK + '"', value)
    return SECRET.sub(MASK, SIGNED_QUERY.sub(r"\1" + MASK, CONTROL.sub("", value)))


def single_line(value):
    # Escape newlines and terminal controls even outside JSON, including in SSE ids.
    return json.dumps(safe_string(value), ensure_ascii=False)[1:-1]


def route(path):
    path = unquote(path.partition("?")[0]).partition("#")[0]
    if PRIVATE_PATH.search(path):
        return None
    return single_line(path or "/")


def private_field(name):
    key = re.sub("[^a-z0-9]", "", name.lower())
    if key in ("timetofirsttoken", "timetolasttoken", "firsttoken", "lasttoken"):
        return False
    return bool(PRIVATE_FIELD.search(key)) or key in {
        "headers", "bearer", "sessionkey", "chainofthought", "analysis", "thoughts",
        "reasoningcontent", "rawreasoning", "auth", "jwt", "pwd", "signedurl",
    }


def hidden(item):
    author = item.get("author")
    meta = item.get("metadata")
    role = item.get("role") or (author.get("role") if isinstance(author, dict) else None)
    return (role in ("system", "developer") or item.get("channel") == "analysis"
            or (isinstance(meta, dict) and meta.get("is_visually_hidden_from_conversation"))
            or any(isinstance(item.get(k), str) and PRIVATE_TYPE.search(item[k])
                   for k in ("type", "content_type")))


def dumps(value):
    return json.dumps(value, ensure_ascii=False, allow_nan=False, separators=(", ", ": "))


class SessionBody:
    """Keep unknown fields, arrays and conversation mappings without projection."""
    def __init__(self):
        self.private_patch = False
        self.hidden_message = False

    def embedded(self, value):
        # Chat notifications can wrap JSON, or a complete SSE packet, as text.
        text = value.lstrip()
        if text.startswith(("{", "[")):
            try:
                return dumps(self.clean(json.loads(value)))
            except ValueError:
                pass
        elif text.startswith(("data:", "event:", "id:", "retry:")) and "data:" in text:
            lines = []
            stream = FullStream(None, "identity", lambda _, label, line: lines.append(line))
            stream.body = self
            stream.feed(text.encode("utf-8", "replace"))
            stream.feed(b"")
            return "\n".join(lines)
        return safe_string(value)

    def clean(self, item):
        if isinstance(item, list):
            return [self.clean(value) for value in item]
        if isinstance(item, str):
            return self.embedded(item)
        if not isinstance(item, dict):
            return item
        if hidden(item):
            return MASK
        # ChatGPT sends a path once, then a sequence of compact {"v": ...} appends.
        path = item.get("p", item.get("path"))
        patch = item.get("v", item.get("value"))
        if isinstance(path, str) and ("v" in item or "value" in item):
            self.private_patch = any(private_field(key) for key in path.split("/"))
            if path == "/message" and isinstance(patch, dict):
                self.hidden_message = bool(hidden(patch))
            if self.hidden_message and (path == "/message" or path.startswith("/message/")):
                self.private_patch = True
        if isinstance(patch, dict) and isinstance(patch.get("message"), dict):
            self.hidden_message = bool(hidden(patch["message"]))
            self.private_patch = self.hidden_message
        private_patch = self.private_patch and (isinstance(path, str) or set(item) == {"v"})
        result = {}
        for key, value in item.items():
            hide = (private_field(key) or (private_patch and key in ("v", "value"))
                    or (key == "reasoning" and not isinstance(value, dict)))
            result[safe_string(key)] = MASK if hide else self.clean(value)
        return result

    def render(self, data, mime="", *, in_event=False):
        if not data:
            return "[빈 본문]"
        if (mime and not mime.startswith("text/") and mime not in TEXT_TYPES
                and not mime.endswith(("+json", "+xml")) and not data.lstrip().startswith((b"{", b"["))):
            return f"[바이너리 {len(data)} B]"
        try:
            text = data.decode("utf-8-sig")
        except UnicodeError:
            return f"[바이너리 {len(data)} B]"
        if text == "[DONE]":
            return text
        if mime == "application/x-www-form-urlencoded":
            return dumps([{safe_string(k): MASK if private_field(k) else self.clean(v)}
                          for k, v in parse_qsl(text, keep_blank_values=True)])
        if mime in NDJSON:
            return r"\n".join(self.render(line, "application/json") for line in data.splitlines() if line)
        if mime.endswith("json") or text.lstrip().startswith(("{", "[")):
            try:
                return dumps(self.clean(json.loads(text)))
            except (ValueError, TypeError, RecursionError):
                if mime.endswith("json") or text.lstrip().startswith("{"):
                    return "[JSON 디코딩 실패]"
        if not in_event and text.lstrip().startswith(("data:", "event:", "id:", "retry:")) and "data:" in text:
            return json.dumps(self.embedded(text), ensure_ascii=False)[1:-1]
        return single_line(text)


class FullStream:
    """Decode a copy of a live SSE or NDJSON stream, never modify the wire bytes."""
    def __init__(self, channel, encoding, show, ndjson=False):
        self.channel, self.show, self.ndjson = channel, show, ndjson
        self.body = SessionBody()
        self.buf = bytearray()
        self.fields, self.data = [], []
        try:
            if encoding in ("gzip", "deflate"):
                self.decode = zlib.decompressobj(31 if encoding == "gzip" else 15).decompress
            else:
                self.decode = decode_body(encoding)
        except Exception:
            self.decode = None
            self.show(channel, "RES", "[지원하지 않는 스트림 압축]")

    def line(self, raw):
        if self.ndjson:
            if raw:
                self.show(self.channel, "RES NDJSON", self.body.render(raw, "application/json"))
        elif not raw:
            if self.data:
                private = any(s.startswith("event:") and PRIVATE_TYPE.search(s) for s in self.fields)
                value = MASK if private else self.body.render(b"\n".join(self.data), in_event=True)
                self.fields.append("data: " + value)
            if self.fields:
                self.show(self.channel, "RES SSE", r"\n".join(self.fields))
            self.fields.clear()
            self.data.clear()
        elif raw == b"data" or raw.startswith(b"data:"):
            self.data.append(raw[5:].removeprefix(b" "))
        else:
            self.fields.append(single_line(raw.decode("utf-8", "replace")))

    def feed(self, chunk):
        if self.decode is None:
            return chunk
        try:
            if chunk:
                parts = self.decode(chunk).split(b"\n")
                self.buf.extend(parts[0])
                if len(parts) > 1:
                    self.line(bytes(self.buf).removesuffix(b"\r"))
                    for part in parts[1:-1]:
                        self.line(part.removesuffix(b"\r"))
                    self.buf = bytearray(parts[-1])
            else:
                self.line(bytes(self.buf).removesuffix(b"\r"))
                self.line(b"")
                self.buf.clear()
        except Exception:
            self.decode = None
            self.show(self.channel, "RES", "[스트림 디코딩 실패]")
        return chunk
