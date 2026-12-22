"""Console-only projection of model bodies. Never pass raw traffic to the logger."""
import json
import re

from forward_events import LIMIT, Observation, model

# Body values can contain control sequences or credentials pasted into a message.
CONTROL = re.compile(r"[\x7f-\x9f\u2028-\u202e\u2066-\u2069\ud800-\udfff]")
SECRET = re.compile(
    r"(?i)\b(?:bearer\s+\S+|(?:sk-|gh[pousr]_|github_pat_)[\w.-]{8,}|eyJ[\w-]+\.[\w-]+\.[\w-]+)"
    r"|(?:authorization|cookie|api[_-]?key|access[_-]?token|refresh[_-]?token|password)\s*[:=]\s*[^\n]+"
)
TAG = re.compile(r"[\w.-]{1,90}", re.ASCII)
BUDGET = 32768
NUMBERS = {
    "input_tokens", "output_tokens", "total_tokens", "prompt_tokens", "completion_tokens",
    "cached_tokens", "reasoning_tokens", "cache_write_tokens", "accepted_prediction_tokens",
    "rejected_prediction_tokens", "inputTokens", "outputTokens", "cachedInputTokens",
    "reasoningOutputTokens", "totalTokens", "max_output_tokens", "sequence_number",
    "content_index", "output_index", "temperature", "top_p", "stream", "created_at",
    "completed_at", "end_turn", "parallel_tool_calls",
}
MODELS = {"model", "model_slug", "default_model_slug", "from_model", "to_model"}
LABELS = {"type", "object", "status", "role", "service_tier", "requested_service_tier",
          "reasoning_effort", "effort", "content_type", "finish_reason", "action", "code"}
OBJECTS = {"response", "message", "item", "part", "usage", "input_tokens_details",
           "output_tokens_details", "prompt_tokens_details", "completion_tokens_details",
           "metadata", "author", "error", "reasoning", "data"}


def text(value):
    safe = SECRET.sub("[가림]", CONTROL.sub("", value[:BUDGET]))
    return safe + ("…[생략]" if len(value) > BUDGET else "")


def project(obj, depth=0):
    if not isinstance(obj, dict) or depth > 10:
        return {}
    kind = obj.get("type")
    if not isinstance(kind, str):
        kind = ""
    author = obj.get("author")
    role = obj.get("role") or (author.get("role") if isinstance(author, dict) else None)
    if role and role not in ("assistant", "user"):
        return {}
    if obj.get("channel") == "analysis" or obj.get("recipient") not in (None, "all"):
        return {}
    if isinstance(obj.get("metadata"), dict) and obj["metadata"].get("is_visually_hidden_from_conversation"):
        return {}
    if any(x in kind for x in ("function_call", "tool_call", "reasoning", "encrypted", "computer_call")):
        return {}
    result = {}
    for key, value in obj.items():
        if key in MODELS and model(value):
            result[key] = value
        elif key in LABELS and isinstance(value, str) and TAG.fullmatch(value):
            result[key] = value
        elif key in NUMBERS and type(value) in (int, float, bool):
            result[key] = value
        elif key in OBJECTS and isinstance(value, dict):
            child = project(value, depth+1)
            if child:
                result[key] = child
        elif key in ("input", "output", "messages", "content", "parts"):
            if isinstance(value, str):
                result[key] = text(value)
            elif isinstance(value, dict):
                child = project(value, depth+1)
                if child:
                    result[key] = child
            elif isinstance(value, list):
                parts = [text(v) if isinstance(v, str) else project(v, depth+1) for v in value[-24:]]
                result[key] = [part for part in parts if part]
                if len(value) > 24:
                    result[key].insert(0, "…[이전 항목 생략]")
        elif key == "text" and isinstance(value, str) and (
                kind in ("input_text", "output_text", "text", "response.output_text.done") or role):
            result[key] = text(value)
        elif key == "delta" and isinstance(value, str) and kind in ("response.output_text.delta", "text_delta"):
            result[key] = text(value)
    # ChatGPT can append visible text using a JSON patch instead of a message object.
    patch = obj.get("v")
    path = obj.get("p")
    if isinstance(patch, str) and isinstance(path, str) and re.fullmatch(r"/message/content/parts/\d+", path):
        result.update(p=path, v=text(patch))
    elif path in (None, "") and isinstance(patch, dict) and "message" in patch:
        child = project(patch, depth+1)
        if child:
            result["v"] = child
    elif obj.get("o") == "patch" and isinstance(patch, list):
        result["v"] = [v for v in (project(p, depth+1) for p in patch[:100]) if v]
    return result


def render(data, stream=None):
    if not data:
        return ""
    if len(data) > LIMIT:
        return "[큰 본문 생략]"
    if data == b"[DONE]":
        return "[DONE]"
    try:
        payload = json.loads(data)
        if stream is not None and isinstance(payload, dict):
            # A compact ChatGPT append can reuse the last explicit JSON path.
            if "p" in payload or "o" in payload or "type" in payload:
                path = payload.get("p")
                stream.text_path = path if isinstance(path, str) and re.fullmatch(
                    r"/message/content/parts/\d+", path) else None
            elif stream.text_path and set(payload) == {"v"}:
                payload["p"] = stream.text_path
        obj = project(payload)
        if not obj:
            return ""
        clean = json.dumps(obj, ensure_ascii=False, allow_nan=False, separators=(", ", ": "))
        if len(clean) > BUDGET:
            return clean[:BUDGET//2] + " …[중간 생략]… " + clean[-BUDGET//2:]
        return clean
    except (ValueError, TypeError, RecursionError, UnicodeError):
        return "[표시할 수 없는 본문]"


class BodyStream(Observation):
    """Observe complete SSE data events without changing the original wire chunks."""
    def __init__(self, channel, encoding, show):
        self.show = show
        self.text_path = None
        super().__init__(channel, "sse", encoding=encoding)

    def send(self, signal, **fields):
        if signal in ("unsupported", "decodeError", "capped"):
            self.show(self.channel, "RES SSE", "[일부 스트림 생략]")

    def packet(self, data, depth=0):
        self.show(self.channel, "RES SSE", render(data, self))
