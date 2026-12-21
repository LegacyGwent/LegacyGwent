"""Run locked Stage 1-v2 evaluations sequentially. No training, selection, or publication."""
import argparse
from contextlib import redirect_stdout
import hashlib
import json
from pathlib import Path
import subprocess
import sys

from evaluate import evaluate
from standard_evaluation import audit, canonical_digest, diagnostics, read

HERE = Path(__file__).resolve().parent


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def run_suite(train, checkpoints, reference, out, replay):
    fixture = read(HERE/"fair.json")
    if digest(reference) != fixture["reference_sha256"]:
        raise ValueError("Reference is not the original v100")
    report = read(train/"audit.json")
    files = list(report["milestones"])
    if not files or report["milestones"][files[-1]]["step"] != read(train/"config.json")["config"]["waves"]:
        raise ValueError("Run audit_training.py with checkpoint verification through the scheduled endpoint")
    for name in files:
        if digest(checkpoints/name) != report["milestones"][name]["sha256"]:
            raise ValueError(f"Checkpoint changed since audit: {name}")
    final = checkpoints/files[-1]
    out.mkdir(exist_ok=False, parents=True)
    suite = {}

    def run(name, mode, actor, repeat=False, legacy=False):
        directory = out/name
        cmd = [sys.executable, "-u", HERE/"runner.py", mode, "--out", directory, "--checkpoint", actor]
        if mode == "versus":
            cmd += ["--rival", reference]
        if repeat:
            cmd += ["--tables", "384", "--batch", "128", "--wait-ms", "1"]
        if legacy:
            cmd.append("--legacy-boss")
        print("Evaluating", name, flush=True)
        with (out/(name+".log")).open("w", encoding="utf-8") as log:
            subprocess.run(cmd, stdout=log, stderr=subprocess.STDOUT, check=True)
            if mode == "eval":
                with redirect_stdout(log):
                    evaluate(directory)
                summary = read(directory/"blind-results.json")
                matches = read(directory/"wave.json")["matches"]
                summary.update(actor=diagnostics(matches, 0), record_sha256=canonical_digest(matches),
                               sha256=read(directory/"config.json")["sha256"])
                (directory/"results.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), "utf-8")
            else:
                summary = audit(directory)
        if summary["sha256"]["checkpoint"] != digest(actor):
            raise ValueError(f"Checkpoint mismatch: {name}")
        suite[name] = {k: summary[k] for k in ("all", "actor", "sha256", "record_sha256")}
        if mode == "eval":
            print(name, summary["all"]["total"], "native fallback games", summary["fallback_games"], flush=True)
        if repeat and suite[name.removesuffix("-repeat")]["record_sha256"] != summary["record_sha256"]:
            raise ValueError(f"Unstable schedule: {name}")
        (out/"suite.json").write_text(json.dumps(suite, indent=2), "utf-8")

    for mode in ("random", "greedy"):
        run(mode, mode, final)
        run("v100-"+mode, mode, reference)
    for name in files:
        run(Path(name).stem, "versus", checkpoints/name)
    if replay:
        run("greedy-repeat", "greedy", final, repeat=True)
        run(Path(final).stem+"-repeat", "versus", final, repeat=True)
    # This is the only section using any native PvE opponent. It has no promotion threshold.
    run("boss", "eval", final)
    run("v100-boss", "eval", reference)
    run("legacy-boss", "eval", final, legacy=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    for key in ("train", "checkpoints", "reference", "out"):
        parser.add_argument("--"+key, type=Path, required=True)
    parser.add_argument("--replay", action="store_true", help="Verify every action under another batch schedule")
    run_suite(**vars(parser.parse_args()))
