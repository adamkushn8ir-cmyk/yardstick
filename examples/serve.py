"""
Serves one GGUF chat model on this computer over the OpenAI chat API, tool calls included.

    pip install llama-cpp-python jinja2
    python examples/serve.py qwen2.5-1.5b-instruct-q4_k_m.gguf --name qwen2.5-1.5b-instruct --port 8001

The model is prompted with its own chat template, the one stored in the file, so it sees tools the way it
was trained to. When it answers with <tool_call>{"name": ..., "arguments": ...}</tool_call>, as Qwen and
Hermes models do, that is handed back as a proper tool call. Anything else is handed back as its answer.
Nothing forces the model's hand: what it calls, and what it passes, are its own choices.

Any server that returns tool calls does the same job: Ollama, llama.cpp's llama-server --jinja, vLLM.
This one is here so the runs in the README can be repeated with nothing else installed.
"""
import argparse
import json
import re
import threading
import time
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

from jinja2.sandbox import ImmutableSandboxedEnvironment
from llama_cpp import Llama

TOOL_CALL = re.compile(r"<tool_call>\s*(.*?)\s*(?:</tool_call>|$)", re.S)


def read_call(text):
    """One call as the model wrote it. Qwen is told, by its own template, to write {{"name": ...}} and often
    does, with braces doubled at the start and uneven at the end. That is read as the call it plainly is."""
    for written in (text, text[1:] if text.startswith("{{") else None):
        if written is None:
            continue
        try:
            call, _ = json.JSONDecoder().raw_decode(written)
        except ValueError:
            continue
        if isinstance(call, dict) and isinstance(call.get("name"), str):
            return call
    return None


def read_tool_calls(text):
    """The answer in words, and the tools it asked for. A call that cannot be read is left in the words."""
    calls = []

    def take(match):
        call = read_call(match.group(1))
        if call is None:
            return match.group(0)
        arguments = call.get("arguments", {})
        calls.append({
            "id": "call_" + uuid.uuid4().hex[:12],
            "type": "function",
            "function": {"name": call["name"], "arguments": arguments if isinstance(arguments, str) else json.dumps(arguments)},
        })
        return ""

    return TOOL_CALL.sub(take, text).strip(), calls


def for_template(messages):
    """Messages as chat templates expect them: a past call's arguments as an object, not as text."""
    out = []
    for message in messages:
        message = dict(message)
        message["content"] = message.get("content") or ""
        if message.get("tool_calls"):
            calls = []
            for call in message["tool_calls"]:
                function = dict(call.get("function") or {})
                if isinstance(function.get("arguments"), str):
                    try:
                        function["arguments"] = json.loads(function["arguments"] or "{}")
                    except ValueError:
                        function["arguments"] = {}
                calls.append({**call, "function": function})
            message["tool_calls"] = calls
        out.append(message)
    return out


class Model:
    def __init__(self, path, context, threads):
        self.llm = Llama(path, n_ctx=context, n_threads=threads, verbose=False)
        self.lock = threading.Lock()
        template = self.llm.metadata.get("tokenizer.chat_template")
        if not template:
            raise SystemExit("This model file has no chat template in it, so it cannot be served as a chat model.")
        environment = ImmutableSandboxedEnvironment(trim_blocks=True, lstrip_blocks=True)
        self.template = environment.from_string(template)
        token = lambda key: self.llm.detokenize([int(self.llm.metadata[key])], special=True).decode("utf-8", "replace") \
            if key in self.llm.metadata else ""  # noqa: E731
        self.bos, self.eos = token("tokenizer.ggml.bos_token_id"), token("tokenizer.ggml.eos_token_id")

    def complete(self, body):
        def refuse(message):
            raise ValueError(message)

        prompt = self.template.render(
            messages=for_template(body["messages"]), tools=body.get("tools") or None, add_generation_prompt=True,
            bos_token=self.bos, eos_token=self.eos, raise_exception=refuse)
        # One request at a time: the model is one set of weights with one memory of what it has read.
        with self.lock:
            made = self.llm.create_completion(
                prompt, temperature=body.get("temperature", 0.7), max_tokens=body.get("max_tokens") or 512,
                stop=[self.eos] if self.eos else None)
        text, calls = read_tool_calls(made["choices"][0]["text"]) if body.get("tools") else (made["choices"][0]["text"].strip(), [])
        message = {"role": "assistant", "content": text}
        if calls:
            message["tool_calls"] = calls
        return {
            "id": "chatcmpl-" + uuid.uuid4().hex[:12], "object": "chat.completion", "created": int(time.time()),
            "model": body.get("model"),
            "choices": [{"index": 0, "message": message, "finish_reason": "tool_calls" if calls else made["choices"][0]["finish_reason"]}],
            "usage": made["usage"],
        }


def handler_for(model, name):
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def send(self, status, body):
            data = json.dumps(body).encode()
            self.send_response(status)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def body(self):
            """The request's body, whether its length was said up front or it came in chunks."""
            if "chunked" not in (self.headers.get("Transfer-Encoding") or "").lower():
                return self.rfile.read(int(self.headers.get("Content-Length") or 0))
            data = b""
            while True:
                size = int(self.rfile.readline().split(b";")[0].strip() or b"0", 16)
                if size == 0:
                    self.rfile.readline()
                    return data
                data += self.rfile.read(size)
                self.rfile.readline()

        def do_GET(self):
            if self.path.rstrip("/").endswith("/models"):
                return self.send(200, {"object": "list", "data": [{"id": name, "object": "model"}]})
            self.send(404, {"error": {"message": "Not found"}})

        def do_POST(self):
            if not self.path.rstrip("/").endswith("/chat/completions"):
                return self.send(404, {"error": {"message": "Only /v1/chat/completions is served."}})
            try:
                self.send(200, model.complete(json.loads(self.body())))
            except (ValueError, KeyError, TypeError) as error:
                self.send(400, {"error": {"message": str(error)}})

    return Handler


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__.strip().splitlines()[0])
    parser.add_argument("model", help="a .gguf chat model")
    parser.add_argument("--name", default="local", help="the name it answers to")
    parser.add_argument("--port", type=int, default=8001)
    parser.add_argument("--context", type=int, default=4096, help="how many tokens it can hold at once")
    parser.add_argument("--threads", type=int, default=None)
    arguments = parser.parse_args()
    served = Model(arguments.model, arguments.context, arguments.threads)
    print(f"{arguments.name} on http://localhost:{arguments.port}/v1", flush=True)
    ThreadingHTTPServer(("127.0.0.1", arguments.port), handler_for(served, arguments.name)).serve_forever()
