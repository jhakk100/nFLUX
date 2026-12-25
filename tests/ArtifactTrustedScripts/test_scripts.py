"""Unit test ONLY the app's fixed trusted data-writer/hash checker with synthetic files.
Rebind the literal /input and /output to a temporary directory.
Does not execute generated file contents, call Docker, or constitute runtime fallback.
"""
import hashlib
import json
from pathlib import Path
import re
import subprocess
import sys
import tempfile

source = (Path(__file__).resolve().parents[2] / "src/Flux.Core/Sandbox/ArtifactProposal.cs").read_text()
def get_script(name):
    return re.search(r'public const string '+name+r' = """\n(.*?)\n""";', source, re.S).group(1)
generator = get_script("GeneratorScript")
validator = get_script("ValidatorScript")

def run(script, args=()):
    return subprocess.run([sys.executable,"-I","-B","-S","-c",script,*args],
                          capture_output=True, text=True, timeout=5).returncode
def row(name, text):
    data=text.encode("utf8")
    return {"relativePath":name,"text":text,"size":len(data),"sha256":hashlib.sha256(data).hexdigest()}
def meta(rows):
    return json.dumps([{k:v for k,v in item.items() if k!="text"} for item in rows])
with tempfile.TemporaryDirectory(prefix="nflux-fixed-script-test-") as folder:
    root=Path(folder); input_=root/"input"; output=root/"output"; input_.mkdir();output.mkdir()
    manifest=input_/"artifact-manifest.json"
    gen=generator.replace('Path("/output")', f"Path({str(output)!r})").replace('Path("/input/artifact-manifest.json")',f"Path({str(manifest)!r})")
    val=validator.replace('Path("/input")', f"Path({str(output)!r})")
    # The Python source would raise if executed; parser-only must succeed.
    rows=[row("src/example.py","raise RuntimeError('do not execute the proposed source')\n"),
          row("notes/config.json",'{"test":true}')]
    manifest.write_text(json.dumps({"files":rows}))
    assert run(gen)==0
    assert (output/"src/example.py").read_text()==rows[0]["text"]
    assert run(val,[meta(rows)])==0
    print("PASS trusted generation & exact validation, synthetic source was not executed")
    assert run(gen)!=0
    print("PASS existing output not overwritten")
    (output/"extra.txt").write_text("unapproved")
    assert run(val,[meta(rows)])!=0
    (output/"extra.txt").unlink()
    (output/"src/example.py").write_text("different")
    assert run(val,[meta(rows)])!=0
    print("PASS extra/modified candidates rejected")
    bad=[row("broken.py","def invalid(\n")]
    manifest.write_text(json.dumps({"files":bad}))
    output= root/"output2";output.mkdir()
    gen=generator.replace('Path("/output")', f"Path({str(output)!r})").replace('Path("/input/artifact-manifest.json")',f"Path({str(manifest)!r})")
    val=validator.replace('Path("/input")', f"Path({str(output)!r})")
    assert run(gen)==0 and run(val,[meta(bad)])!=0
    print("PASS invalid Python syntax rejected")
    manifest.write_text(json.dumps({"files":[row("../outside.txt","x")]}))
    assert run(gen)!=0 and not (root/"outside.txt").exists()
    print("PASS path traversal blocked")
print("All fixed trusted script unit tests passed. Real container runtime was not used.")
