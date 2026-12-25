namespace Flux.Core.Connections;

/// <summary>Fixed nflux-owned protocol bridge using the official mlx_lm Python APIs. No listening socket.
/// User-selected model contents never become executable arguments or code.</summary>
internal static class MlxWorkerScript
{
    internal const string Source = """
import sys, os, json, struct, pathlib, re, platform, importlib.metadata, importlib.util
WIRE_LIMIT = 256 * 1024
INPUT_LIMIT = 128 * 1024
TEXT_LIMIT = 64 * 1024

class Rejected(ValueError):
    pass

def require(ok):
    if not ok:
        raise Rejected()

def unique(items):
    obj = {}
    for k, v in items:
        require(k not in obj)
        obj[k] = v
    return obj

def read_frame(stream):
    head = stream.read(4)
    if not head:
        return None
    require(len(head) == 4)
    n = struct.unpack(">I", head)[0]
    require(0 < n <= WIRE_LIMIT)
    data = stream.read(n)
    require(len(data) == n)
    return json.loads(data, object_pairs_hook=unique)

def send_frame(stream, payload):
    data = json.dumps(payload, ensure_ascii=True, allow_nan=False, separators=(",", ":")).encode("utf-8")
    require(0 < len(data) <= WIRE_LIMIT)
    stream.write(struct.pack(">I", len(data)))
    stream.write(data)
    stream.flush()

def exact(obj, keys, optional=()):
    require(type(obj) is dict and set(keys) <= obj.keys() <= (set(keys) | set(optional)))

def trusted_folder(path):
    p = pathlib.Path(path)
    require(p.is_absolute() and p.is_dir() and p.resolve() == p)
    require(not str(p).startswith(("/Volumes/", "/Network/")))
    # The C# adapter verifies safetensors headers, index and model metadata; repeat non-link
    # and custom-code checks before load. The owner must keep the selected directory unchanged.
    fs = list(p.iterdir())
    require(0 < len(fs) <= 512)
    for f in fs:
        require(f.is_file() and not f.is_symlink() and re.fullmatch(r"[a-zA-Z0-9_.-]{1,180}", f.name) and ".." not in f.name)
        require(f.name in ("LICENSE", ".gitattributes") or f.suffix in (".json", ".safetensors", ".model", ".tiktoken", ".txt", ".jinja", ".md"))
    require((p / "config.json").is_file() and (p / "tokenizer_config.json").is_file() and any(f.suffix == ".safetensors" for f in fs))
    require(any(f.name in ("tokenizer.json", "tokenizer.model", "tiktoken.model") for f in fs))
    def no_code(x):
        if type(x) is dict:
            for k,v in x.items():
                require(k not in ("auto_map", "model_file", "custom_pipelines", "custom_code", "chat_template_type", "tool_parser_type"))
                require(k != "trust_remote_code" or v is False)
                no_code(v)
        elif type(x) is list:
            for v in x: no_code(v)
    config = {}
    for name in ("config.json", "tokenizer_config.json"):
        file = p / name
        require(file.stat().st_size <= 8*1024*1024)
        d = json.loads(file.read_text(encoding="utf-8"), object_pairs_hook=unique)
        require(type(d) is dict)
        no_code(d)
        if name == "config.json":
            config = d
    require(re.fullmatch(r"[a-z0-9_]{1,80}", config.get("model_type","")))
    # Existing model index may only point to files directly in this folder.
    index = p / "model.safetensors.index.json"
    if index.exists():
        require(index.stat().st_size <= 16*1024*1024)
        weights = json.loads(index.read_text(encoding="utf-8"), object_pairs_hook=unique)["weight_map"]
        require(type(weights) is dict and bool(weights))
        names = {f.name for f in fs if f.suffix == ".safetensors"}
        require(all(type(v) is str and v in names for v in weights.values()))
    return p, config

def verified_import():
    require(sys.platform == "darwin" and platform.machine() in ("arm64", "aarch64"))
    d = importlib.metadata.distribution("mlx-lm")
    require(re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", d.version))
    urls = d.metadata.get_all("Project-URL") or []
    require(any(x.split(",",1)[-1].strip().rstrip("/") == "https://github.com/ml-explore/mlx-lm" for x in urls)
            or (d.metadata.get("Home-page") or "").rstrip("/") == "https://github.com/ml-explore/mlx-lm")
    spec = importlib.util.find_spec("mlx_lm")
    require(spec is not None and spec.origin is not None)
    require(pathlib.Path(spec.origin).resolve() == pathlib.Path(d.locate_file("mlx_lm/__init__.py")).resolve())
    # Distribution metadata is a sanity check, not a cryptographic signature.
    from mlx_lm import load, stream_generate
    from mlx_lm.sample_utils import make_sampler
    return load, stream_generate, make_sampler

def prepare_tokens(tokenizer, request, context, output, alias):
    exact(request, ("model","messages","max_tokens","temperature","stream"), ("reasoning_effort","seed"))
    if "seed" in request:
        require(type(request["seed"]) is int and 0 <= request["seed"] <= 2147483647)
    require(request["model"] == alias and request["stream"] is False and request.get("reasoning_effort") in (None,"none"))
    budget = request["max_tokens"]
    require(type(budget) is int and 0 < budget <= output)
    temp = request["temperature"]
    require(type(temp) in (int,float) and 0 <= temp <= 1)
    messages = request["messages"]
    require(type(messages) is list and 1 <= len(messages) <= 64)
    for message in messages:
        exact(message, ("role","content"))
        require(message["role"] in ("system","user","assistant") and type(message["content"]) is str)
    require(sum(len(m["content"].encode("utf-8")) for m in messages) <= INPUT_LIMIT)
    require(getattr(tokenizer, "has_chat_template", False))
    # The wrapper uses its built-in template and returns the exact token IDs that go to generation.
    ids = tokenizer.apply_chat_template(messages, tokenize=True, add_generation_prompt=True,
                                        enable_thinking=False)
    require(type(ids) is list and len(ids) > 0 and all(type(x) is int and x >= 0 for x in ids))
    require(len(ids) + budget <= context)
    if getattr(tokenizer,"has_thinking",False):
        # Do not start inside a reasoning segment even if the model ignored enable_thinking=False.
        require(tokenizer.rfind_think_start(ids) <= tokenizer.rfind_think_end(ids))
    return ids, budget, temp

def includes(tokens, seq):
    if not seq: return False
    seq = list(seq)
    return any(tokens[i:i+len(seq)] == seq for i in range(len(tokens)-len(seq)+1))

def request_sampler(make_sampler, temp, seed):
    # Request-local PRNG key; generation calls the sampler directly, not in a compiled closure.
    # Existing sampling has only temperature; unseeded and greedy paths stay unchanged.
    if seed is None or temp == 0:
        return make_sampler(temp=temp)
    import mlx.core as mx
    key = mx.random.key(seed)
    def sample(logprobs):
        nonlocal key
        key, subkey = mx.random.split(key)
        return mx.random.categorical(logprobs * (1.0 / temp), key=subkey)
    return sample

def complete(model, tokenizer, stream_generate, make_sampler, request, context, output, alias):
    ids, budget, temp = prepare_tokens(tokenizer, request, context, output, alias)
    pieces, tokens = [], []
    size, count, reason, events = 0, 0, None, 0
    sampler = request_sampler(make_sampler, temp, request.get("seed"))
    for response in stream_generate(model, tokenizer, ids, max_tokens=budget, sampler=sampler):
        events += 1
        require(reason is None and events <= budget + 1)
        require(type(response.text) is str and type(response.generation_tokens) is int and
                count <= response.generation_tokens <= budget and response.generation_tokens <= count+1)
        # At most one terminal event may repeat the previous token count. Repeated nonterminal
        # events (even empty text) must not grow the response list indefinitely.
        require(response.generation_tokens > count or response.finish_reason in ("stop", "length"))
        if response.generation_tokens > count:
            tokens.append(int(response.token))
        count = response.generation_tokens
        size += len(response.text.encode("utf-8"))
        require(size <= TEXT_LIMIT)
        pieces.append(response.text)
        reason = response.finish_reason
    require(reason in ("stop","length") and count > 0)
    text = "".join(pieces)
    if reason == "length":
        return {"choices":[{"finish_reason":"length","message":{"content":""}}]}, len(ids), count
    # This first text-only adapter deliberately does not implement tool or reasoning stream parsers.
    # Fail closed on known special token sequences/markers rather than returning private reasoning.
    for marker in ("think_start","think_end","tool_call_start","tool_call_end"):
        string = getattr(tokenizer, marker, None)
        seq = getattr(tokenizer, marker+"_tokens", None)
        require(not (string and string in text) and not includes(tokens, seq))
    require(not any(m in text for m in ("<think>","</think>","<|channel>thought","<|channel>analysis","<tool_call>")))
    return {"choices":[{"finish_reason":"stop","message":{"content":text}}]}, len(ids), count

def main():
    try:
        # Preserve a private protocol descriptor (os.dup is non-inheritable).
        # Native extensions may write directly to fd 1, bypassing sys.stdout.
        # Redirect both Python and native stdout to the discarded stderr stream.
        out = os.fdopen(os.dup(sys.stdout.fileno()), "wb")
        os.dup2(sys.stderr.fileno(), sys.stdout.fileno())
        sys.stdout = sys.stderr
        require(len(sys.argv) == 5)
        path, ctx, budget, alias = sys.argv[1:]
        ctx, budget = int(ctx), int(budget)
        require(ctx in (4096,8192,16384) and 0 < budget < ctx and re.fullmatch(r"nflux-mlx-[0-9a-f]{32}", alias))
        folder, cfg = trusted_folder(path)
        for conf in (cfg, cfg.get("text_config") or {}):
            require(type(conf) is dict)
            for key in ("max_position_embeddings","n_positions","max_seq_len","seq_length","max_sequence_length","max_seq_length","seq_len"):
                length = conf.get(key)
                if type(length) is int and length > 0:
                    ctx = min(ctx,length)
        require(budget < ctx)
        load, stream_generate, make_sampler = verified_import()
        model, tokenizer = load(str(folder), tokenizer_config={"trust_remote_code":False}, trust_remote_code=False, lazy=False)
        require(getattr(tokenizer,"has_chat_template",False))
        # Unsupported multi-state response parsers are not guessed. Basic reasoning markers
        # are handled by rejecting them; an explicit non-thinking template can still work.
        require(not getattr(tokenizer,"response_transitions",{}))
        send_frame(out, {"kind":"ready","alias":alias,"context":ctx})
    except BaseException:
        return 2
    while True:
        try:
            envelope = read_frame(sys.stdin.buffer)
            if envelope is None:
                return 0
            exact(envelope, ("kind","id","request"))
            reqid = envelope["id"]
            require(envelope["kind"] == "chat" and type(reqid) is str and re.fullmatch(r"[0-9a-f]{32}",reqid))
        except BaseException:
            return 3
        try:
            reply, prompt_tokens, generated_tokens = complete(model, tokenizer, stream_generate, make_sampler,
                envelope["request"], ctx, budget, alias)
            send_frame(out, {"kind":"reply","id":reqid,"alias":alias,"status":200,"result":reply,
                 "prompt_tokens":prompt_tokens,"generated_tokens":generated_tokens})
        except Rejected:
            send_frame(out, {"kind":"reply","id":reqid,"alias":alias,"status":400})
        except BaseException:
            # Uncertain backend state is terminal; never disclose raw exception/config/model text.
            return 4

if __name__ == "__main__":
    sys.exit(main())
""";
}
