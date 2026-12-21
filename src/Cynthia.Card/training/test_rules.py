"""Two independent schedules, synthetic choices, out-of-holdout seeds, no neural checkpoint."""
from collections import Counter
import json
import mmap
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import uuid

from runner import SLOT, HEADER, connect, receive, arrays


def fixture(dll, tables):
    with tempfile.TemporaryDirectory() as scratch:
        root = Path(scratch)
        shutil.copyfile(Path(__file__).with_name("ai-deck-pool.json"), root / "pool.json")
        name = "rules-" + uuid.uuid4().hex
        with subprocess.Popen(["dotnet", dll, "eval", name, root, "1", "360", str(tables),
                               "128", "1", "971000"]) as child:
            try:
                with connect(name, child) as pipe, mmap.mmap(-1, 2*SLOT, tagname=name) as buf:
                    while True:
                        msg = receive(pipe)
                        _, _, slot, _, n, e, a, _ = HEADER.unpack(msg)
                        if slot == -1:
                            pipe.write(msg)
                            break
                        meta, _, _, reply = arrays(buf, slot, n, e, a)
                        reply[:, :6] = meta[:, :6]
                        reply[:, 6:] = 0
                        reply[:, 6] = (meta[:, 1] * 73 + meta[:, 2] * 197) % meta[:, 7]
                        pipe.write(msg)
                if child.wait(timeout=10):
                    raise RuntimeError("Rule fixture failed")
            finally:
                if child.poll() is None:
                    child.terminate()
        matches = json.loads((root / "wave.json").read_text("utf-8"))["matches"]
        for match in matches:
            del match["table"]
        return matches


if __name__ == "__main__":
    first = fixture(sys.argv[1], 32)
    second = fixture(sys.argv[1], 192)
    print("Fallbacks", Counter(r for game in first for r in game["reasons"]))
    mismatch = [a["id"] for a, b in zip(first, second, strict=True) if a != b]
    print("Mismatched games", len(mismatch), mismatch[:10])
    if any(game["fallbacks"] for game in first + second):
        raise AssertionError("Native rule action fell back")
    if mismatch or len(first) != 360:
        raise AssertionError("Unstable rule fixture")
