"""Verify the frozen actor in a temporary production-format package, without touching any live asset."""
import argparse
import ctypes
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time

from league import verify_freeze, HERE, read, sha, write
from overnight_qd import V1


def run(work, save, pool, dll, pairs, wait, bid_control=False):
    # A fixed upper bound on waiting keeps accidental process restarts visible.
    limit = read(work/"schedule.json")["start"] + 9.5*3600
    if (work/"extension.json").exists():
        limit = read(work/"extension.json")["deadline"]
    while not (work/"assessed.json").exists():
        if not wait or time.time() > limit:
            raise TimeoutError("Awaiting the offline assessment")
        time.sleep(15)
    lock = verify_freeze(work, save, pool)
    model = save/lock["file"]
    source = pool/"ai-deck-pool.json"
    if lock["model"] != sha(model) or lock["pool"] != sha(source):
        raise ValueError("Candidate changed")
    cpu = Path(os.environ["GWENT_OFFLINE_V1_PACKAGE"])
    v1 = read(cpu/"ai-deck-pool.json")
    if (v1["checkpointSha256"] != V1 or v1["poolVersion"]!="v1" or
            v1["modelSha256"] != sha(cpu/"model.onnx") or
            sha(cpu/"model.onnx") != "297bc4de19578d70236f8b8160f3e30e4469bdd150e8c5a82b98615dbf3bd2cb"):
        raise ValueError("Wrong deployed v1 reference")
    with tempfile.TemporaryDirectory(dir=work, prefix="release-test-") as staging:
        kit = Path(staging)
        def python(script, *args):
            return subprocess.check_output([sys.executable,HERE/script,*args],text=True,timeout=300)
        export = json.loads(python("export_ais.py","export",model,kit/"model.onnx"))
        python("package_ais.py",source,"v2",kit)
        if bid_control:
            # Change only v2 bidding. Preserve each physical seat, seed, model, deck and guard.
            prior = read(pool/"full-kit.json")
            filename = kit/"control.json"
            subprocess.run(["dotnet",dll,"full-kit-fixed",kit,filename,str(pairs),"16"],check=True,timeout=2400)
            control = read(filename)
            verify_freeze(work, save, pool, lock)
            if (any(prior[k] != control[k] for k in ("scheduleSha256","matches","pairs","scheduleSeed")) or
                    any(prior[k]["package"] != control[k]["package"] or
                        control[k]["stats"]["bid"]["histogram"]["1"] != 2*pairs for k in ("v1","v2")) or
                    control["v2"]["package"]["checkpointSha256"] != lock["model"] or
                    control["v2"]["package"]["modelSha256"] != export["model_sha256"]):
                raise ValueError("Unmatched bid control")
            write(pool/"full-kit-fixed.json",control)
            print("Bid control verified",control["v2"]["ci95"],flush=True)
            return
        # Run one real C# policy session on public states. This includes true bids.
        subprocess.run(["dotnet",dll,"offline-stress",kit,kit/"traces","70","6"],timeout=240,check=True)
        alignment = json.loads(python("export_ais.py","compare",model,kit/"traces/samples.jsonl"))
        latency = read(kit/"traces/stress.json")
        if (alignment["states"]<2000 or alignment["action_match_rate"]<.995 or
                alignment["max_probability_error"]>.001 or alignment["max_value_error"]>.001 or
                latency["p50"]>=50 or latency["Fallbacks"] or latency["finished"]!=70):
            raise ValueError(f"Check ONNX parity: {alignment} {latency}")
        write(pool/"cpu.json",dict(export=export,alignment=alignment,stress=latency))
        print("ONNX verified",alignment["states"],alignment["action_match_rate"],latency["p50"],flush=True)
        for attempt in range(3):
            filename = kit/f"match-{attempt}.json"
            try:
                subprocess.run(["dotnet",dll,"full-kit",kit,filename,str(pairs),"16"],check=True,timeout=2400)
                break
            except subprocess.SubprocessError as exc:
                print("CPU test failed",attempt+1,repr(exc),flush=True)
                if attempt==2:
                    raise
        result = read(filename)
        if (result["v1"]["package"]["checkpointSha256"] != V1 or
                result["v1"]["package"]["modelSha256"] != v1["modelSha256"] or
                result["v2"]["package"]["checkpointSha256"] != lock["model"] or
                result["v2"]["package"]["modelSha256"] != export["model_sha256"] or
                result["matches"] != 2*pairs or sha(model)!=lock["model"] or sha(source)!=lock["pool"]):
            raise ValueError("Package mismatch")
        verify_freeze(work, save, pool, lock)
        write(pool/"full-kit.json",result)
        print("Full kit verified",result["v2"]["ci95"],flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    for key in ("work","save","pool","dll"):
        parser.add_argument(key,type=Path)
    parser.add_argument("--pairs",type=int,default=3150)
    parser.add_argument("--wait",action="store_true")
    parser.add_argument("--bid-control",action="store_true")
    opts = parser.parse_args()
    os.environ.update(DOTNET_TieredPGO="0",OMP_NUM_THREADS="2",CUDA_VISIBLE_DEVICES="-1")
    ctypes.windll.kernel32.SetThreadExecutionState(0x80000001)
    try:
        run(**vars(opts))
    finally:
        ctypes.windll.kernel32.SetThreadExecutionState(0x80000000)
