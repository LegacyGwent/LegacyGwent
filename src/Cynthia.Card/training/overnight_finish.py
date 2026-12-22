"""Wait for a committed chain, then run the offline gates in isolated processes."""
import argparse
import ctypes
import os
from pathlib import Path
import time

from league import verify_freeze, HERE, COLLECTOR, read, sha, write
from overnight import launch, guard, stamp, pending_handoff


def complete(work, save, pool, assets, wait=False):
    config = read(work/"schedule.json")
    if config["config"]["collector"] != sha(COLLECTOR):
        raise ValueError("Wrong collector for this schedule")
    end = config["start"] + config["config"]["hours"]*3600
    if (work/"extension.json").exists():
        end = read(work/"extension.json")["deadline"]
    while pending_handoff(work) or not (work/"completed.json").exists():
        if not wait or time.time() > end:
            raise TimeoutError("No audited training chain in time")
        time.sleep(15)
    if sha(work/"chain.json") != read(work/"completed.json")["sha256"]:
        raise ValueError("Uncommitted training chain")
    common = [work, save, pool]
    base = assets/"deck-pools/Stage2/ai-deck-pool.json"
    if not (work/"frozen.json").exists():
        label = "gate-reserve" if any((work/"selection").glob("*-void.json")) else "gate"
        while not launch(work, label, [HERE/"overnight_gate.py", *common, base], 540):
            if (work/"frozen.json").exists():
                break
    lock = verify_freeze(work, save, pool)

    def check():
        verify_freeze(work, save, pool, lock)

    if not (pool/"internal.json").exists():
        while not launch(work, "benchmark", [HERE/"overnight_benchmark.py", *common, assets], 900):
            check()
    check()
    # No import of the external evaluator in the optimizer, selection or ranking processes.
    if not (pool/"external.json").exists():
        root = work/"external"
        for attempt in range(3):
            if root.exists():
                guard(work, root).rename(work/f"external-incomplete-{time.time_ns()}")
            if launch(work, "exams", [HERE/"qd_external.py", *common], 720):
                break
        else:
            raise RuntimeError("Incomplete blind exams")
        check()
        results = {k:read(root/k/"results.json") for k in ("mirror","field","construction")}
        manifest = read(root/"manifest.json")
        if manifest["model"] != lock["model"] or manifest["pool"] != lock["pool"]:
            raise ValueError("Unbound external tests")
        write(pool/"external.json", dict(**results, manifest=manifest))
    check()
    write(work/"assessed.json", dict(end=stamp(), seconds=time.time()-config["start"],
          internal=sha(pool/"internal.json"), external=sha(pool/"external.json")))
    print(stamp(), "OFFLINE EVALUATION COMPLETE", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    for arg in ("work","save","pool","assets"):
        parser.add_argument(arg, type=Path)
    parser.add_argument("--wait", action="store_true")
    args = parser.parse_args()
    os.environ.update(GWENT_V2_ADAPTER="1", DOTNET_TieredPGO="0", OMP_NUM_THREADS="2", PYTHONDONTWRITEBYTECODE="1")
    if not ctypes.windll.kernel32.SetThreadExecutionState(0x80000001):
        raise OSError("Cannot keep the offline run awake")
    try:
        complete(**vars(args))
    finally:
        ctypes.windll.kernel32.SetThreadExecutionState(0x80000000)
