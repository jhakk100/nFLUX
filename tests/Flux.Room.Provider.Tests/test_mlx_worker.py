"""Synthetic tests of the exact embedded script; subprocess uses fake MLX modules only."""
import io
import json
import os
import pathlib
import struct
import subprocess
import sys
import tempfile
import types
import unittest

script = pathlib.Path(__file__).resolve().parents[2] / "src/Flux.Core/Connections/Managed/MlxWorkerScript.cs"
source = script.read_text(encoding="utf-8").split('internal const string Source = """\n',1)[1].rsplit('\n""";',1)[0]
ns = {"__name__":"mlx_worker_synthetic_test"}
exec(compile(source, "<nflux mlx worker fixture>", "exec"),ns)
alias = "nflux-mlx-" + "a"*32
Rejected = ns["Rejected"]

def request(max_tokens=2):
    return dict(model=alias,messages=[dict(role="user",content="fixture")],
                max_tokens=max_tokens,temperature=0.2,stream=False)

class Tokenizer:
    has_chat_template = True
    has_thinking = False
    def __init__(self, n=3):
        self.n=n
    def apply_chat_template(self,*args,**kw):
        assert kw == dict(tokenize=True,add_generation_prompt=True,enable_thinking=False)
        return list(range(self.n))

def generation(model,tok,prompt,*,max_tokens,sampler):
    assert prompt == [0,1,2] and max_tokens == 2 and sampler == 0.2
    yield types.SimpleNamespace(text="O",generation_tokens=1,token=5,finish_reason=None)
    yield types.SimpleNamespace(text="K",generation_tokens=2,token=6,finish_reason="stop")

class TestWorker(unittest.TestCase):
    @unittest.skipIf(os.name == "nt", "Synthetic Unix stdio; production worker supports Apple Silicon only")
    def test_native_fd1_separation(self):
        # Synthetic child only. Pre-import standard modules and inject a fake mlx_lm
        # distribution/module; never import or run the installed package. Direct fd1
        # writes emulate a native library writing during model load and generation.
        shim = r'''import os, sys, types, platform, importlib.metadata, importlib.machinery, importlib.util
from pathlib import Path
from email.message import Message
mode = Path(sys.argv[1]).name
origin = Path.cwd() / "fixture/mlx_lm/__init__.py"
metadata = Message()
metadata["Home-page"] = "https://github.com/ml-explore/mlx-lm"
def fake_dist(name):
    assert name == "mlx-lm"
    return types.SimpleNamespace(version="0.0.0", metadata=metadata,
        locate_file=lambda name: origin.parent.parent / name)
importlib.metadata.distribution = fake_dist
# Only this isolated synthetic child impersonates the supported platform.
platform.machine = lambda: "arm64"
sys.platform = "darwin"
class Tokenizer:
    has_chat_template = True
    def apply_chat_template(self, messages, **kw):
        return [2,3]
def fake_load(path, **kw):
    assert kw == dict(tokenizer_config=dict(trust_remote_code=False),
        trust_remote_code=False, lazy=False)
    if mode == "native-load":
        os.write(1, b"native-load-output\n")
    print("python-load-output", flush=True)
    return object(), Tokenizer()
def fake_stream(*a, **kw):
    if mode == "native-turn":
        os.write(1, b"native-turn-output\n")
    print("python-turn-output", flush=True)
    yield types.SimpleNamespace(text="OK", generation_tokens=1, token=10, finish_reason="stop")
fake = types.ModuleType("mlx_lm")
fake.__spec__ = importlib.machinery.ModuleSpec("mlx_lm", loader=None, origin=str(origin))
fake.load, fake.stream_generate = fake_load, fake_stream
sys.modules["mlx_lm"] = fake
samplers = types.ModuleType("mlx_lm.sample_utils")
samplers.make_sampler = lambda **kw: None
sys.modules[samplers.__name__] = samplers
'''
        req = dict(kind="chat",id="1"*32,request=request())
        wire = json.dumps(req).encode()
        wire = struct.pack(">I",len(wire)) + wire
        with tempfile.TemporaryDirectory(prefix="nflux-mlx-stdio-fixture-") as td:
            root = pathlib.Path(td).resolve()
            for mode in ("native-load","native-turn"):
                with self.subTest(mode=mode):
                    p = root / mode
                    p.mkdir()
                    header = b'{"x":{"shape":[1],"data_offsets":[0,1],"dtype":"U8"}}'
                    files = {"config.json":b'{"model_type":"llama"}', "tokenizer_config.json":b'{}',
                        "tokenizer.json":b'{"model":{"type":"BPE","vocab":{"a":0}}}',
                        "model.safetensors":struct.pack("<Q",len(header))+header+b'X'}
                    for name, data in files.items():
                        (p / name).write_bytes(data)
                    env = dict(HOME=str(root), TMPDIR=str(root), PATH="/usr/bin:/bin",
                        HF_HUB_OFFLINE="1", TRANSFORMERS_OFFLINE="1", HF_HUB_DISABLE_IMPLICIT_TOKEN="1",
                        HF_HUB_DISABLE_TELEMETRY="1", TOKENIZERS_PARALLELISM="false")
                    result = subprocess.run([sys.executable,"-I","-B","-S","-u","-c",
                        shim+"\n"+source,str(p),"4096","1280",alias],
                        input=wire,capture_output=True,cwd=root,env=env,timeout=8)
                    self.assertEqual(result.returncode,0)
                    frames = io.BytesIO(result.stdout)
                    ready = ns["read_frame"](frames)
                    self.assertEqual(ready,dict(kind="ready",alias=alias,context=4096))
                    reply = ns["read_frame"](frames)
                    self.assertEqual(reply["status"],200)
                    self.assertEqual(reply["id"],req["id"])
                    self.assertEqual(reply["result"]["choices"][0]["message"]["content"],"OK")
                    self.assertIsNone(ns["read_frame"](frames))
                    self.assertIn((mode+"-output").encode(),result.stderr)
                    self.assertIn(b"python-load-output",result.stderr)
                    self.assertIn(b"python-turn-output",result.stderr)
    def test_bounded_exact_tokens(self):
        ids,budget,temp=ns["prepare_tokens"](Tokenizer(3),request(),5,2,alias)
        self.assertEqual((ids,budget,temp),([0,1,2],2,0.2))
        with self.assertRaises(Rejected): ns["prepare_tokens"](Tokenizer(4),request(),5,2,alias)
        with self.assertRaises(Rejected): ns["prepare_tokens"](Tokenizer(3),request(3),9,2,alias)
        with self.assertRaises(Rejected): ns["prepare_tokens"](Tokenizer(3),request(0),9,2,alias)
    def test_no_arbitrary_fields_or_model(self):
        for extra in ({"model":"remote/repo"},{"stream":True},{"tools":[]},{"reasoning_effort":"high"},{"adapter":"outside"}):
            q=request();q.update(extra)
            with self.assertRaises(Rejected): ns["prepare_tokens"](Tokenizer(),q,8,2,alias)
    def test_seeded_sampler_independent(self):
        # Fake MLX implements explicit-key operations only; no actual model/MLX import.
        old = {name: sys.modules.get(name) for name in ("mlx","mlx.core")}
        calls=[]
        fake_mx = types.ModuleType("mlx.core")
        fake_mx.random = types.SimpleNamespace(
            key=lambda seed: seed,
            split=lambda key: (key+1,key*3+7),
            categorical=lambda logits,*,key: calls.append((logits,key)) or (key%11))
        pkg=types.ModuleType("mlx");pkg.core=fake_mx
        sys.modules["mlx"]=pkg;sys.modules["mlx.core"]=fake_mx
        try:
            def sample(seed):
                sampler=ns["request_sampler"](lambda **kw: self.fail("seeded used global sampler"),0.2,seed)
                return [sampler(2) for _ in range(6)]
            first=sample(42)
            self.assertEqual(first,sample(42))
            self.assertNotEqual(first,sample(43))
            self.assertEqual(len({key for _,key in calls[:6]}),6)
            self.assertTrue(all(logits==10.0 for logits,_ in calls))
            marker=object()
            self.assertIs(ns["request_sampler"](lambda **kw: marker,0.2,None),marker)
            self.assertIs(ns["request_sampler"](lambda **kw: marker,0,99),marker)
            n=len(calls)
            req=request(); req["seed"]=42
            def gen(model,tok,prompt,*,max_tokens,sampler):
                yield types.SimpleNamespace(text=str(sampler(2)),generation_tokens=1,token=5,finish_reason=None)
                yield types.SimpleNamespace(text=str(sampler(2)),generation_tokens=2,token=6,finish_reason="stop")
            result,_,_=ns["complete"](object(),Tokenizer(),gen,lambda **kw:self.fail("global sampler"),req,5,2,alias)
            self.assertEqual(len(calls)-n,2)
            self.assertEqual(result["choices"][0]["message"]["content"],str(first[0])+str(first[1]))
            for bad in (-1,True,1.5,"1",None,2147483648):
                req=request();req["seed"]=bad
                with self.assertRaises(Rejected):ns["prepare_tokens"](Tokenizer(),req,5,2,alias)
            for valid in (0,2147483647):
                req=request();req["seed"]=valid
                ns["prepare_tokens"](Tokenizer(),req,5,2,alias)
        finally:
            for name, previous in old.items():
                if previous is None:sys.modules.pop(name,None)
                else:sys.modules[name]=previous

    def test_valid_and_length(self):
        result,prompt,generated=ns["complete"](object(),Tokenizer(),generation,lambda temp:temp,request(),5,2,alias)
        self.assertEqual((prompt,generated,result["choices"][0]["message"]["content"]),(3,2,"OK"))
        def length(*a,**kw):
            yield types.SimpleNamespace(text="<think>private",generation_tokens=1,token=5,finish_reason=None)
            yield types.SimpleNamespace(text="partial",generation_tokens=2,token=6,finish_reason="length")
        result,_,_=ns["complete"](object(),Tokenizer(),length,lambda temp:temp,request(),5,2,alias)
        self.assertEqual(result["choices"][0],dict(finish_reason="length",message=dict(content="")))
    def test_generation_events_must_advance_or_finish(self):
        def no_progress(*a,**kw):
            yield types.SimpleNamespace(text="O",generation_tokens=1,token=5,finish_reason=None)
            for _ in range(16):
                yield types.SimpleNamespace(text="",generation_tokens=1,token=5,finish_reason=None)
            yield types.SimpleNamespace(text="K",generation_tokens=2,token=6,finish_reason="stop")
        with self.assertRaises(Rejected):
            ns["complete"](object(),Tokenizer(),no_progress,lambda temp:temp,request(),5,2,alias)
        def final_repeat(*a,**kw):
            yield types.SimpleNamespace(text="O",generation_tokens=1,token=5,finish_reason=None)
            yield types.SimpleNamespace(text="K",generation_tokens=2,token=6,finish_reason=None)
            yield types.SimpleNamespace(text="",generation_tokens=2,token=6,finish_reason="stop")
        result,_,generated=ns["complete"](object(),Tokenizer(),final_repeat,lambda temp:temp,request(),5,2,alias)
        self.assertEqual((generated,result["choices"][0]["message"]["content"]),(2,"OK"))

    def test_reasoning_and_overflow_rejected(self):
        def hidden(*a,**kw):
            yield types.SimpleNamespace(text="<think>private",generation_tokens=1,token=5,finish_reason="stop")
        def overflow(*a,**kw):
            yield types.SimpleNamespace(text="x",generation_tokens=3,token=5,finish_reason="stop")
        def big(*a,**kw):
            yield types.SimpleNamespace(text="x"*(65536+1),generation_tokens=1,token=5,finish_reason="stop")
        for gen in (hidden,overflow,big):
            with self.assertRaises(Rejected): ns["complete"](object(),Tokenizer(),gen,lambda temp:temp,request(),5,2,alias)
        thinking=Tokenizer()
        thinking.has_thinking=True
        thinking.rfind_think_start=lambda tokens: 1
        thinking.rfind_think_end=lambda tokens: 0
        with self.assertRaises(Rejected): ns["prepare_tokens"](thinking,request(),5,2,alias)
    def test_frames_and_duplicate_keys(self):
        data=io.BytesIO()
        ns["send_frame"](data,{"kind":"ready","alias":alias,"context":4096})
        data.seek(0)
        self.assertEqual(ns["read_frame"](data)["alias"],alias)
        self.assertIsNone(ns["read_frame"](data))
        for body in (b'{"a":1,"a":2}',):
            with self.assertRaises(Rejected): ns["read_frame"](io.BytesIO(struct.pack(">I",len(body))+body))
        with self.assertRaises(Rejected): ns["read_frame"](io.BytesIO(struct.pack(">I",256*1024+1)))
        with self.assertRaises(Rejected): ns["read_frame"](io.BytesIO(struct.pack(">I",4)+b"{}"))

if __name__ == "__main__":
    unittest.main()
