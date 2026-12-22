"""Bounded offline Windows coordinator. Resume by running the same command in the same scratch root."""
import argparse
import ctypes
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import statistics
import subprocess
import sys
import time

import torch

from audit_training import audit
from joint_cycle import check_pool, join_segments, resume_segment
from league import HERE, COLLECTOR, V240, V250, read, sha, write
from overnight_qd import POOL, V1

SEED = 575000001
RETRIES = 2


def stamp():
    return datetime.now(timezone.utc).isoformat()


def guard(root, path):
    if (not path.resolve().is_relative_to(root.resolve()) or path == root or
            any(p.is_symlink() or p.is_junction() for p in (path, *path.parents) if p != root.parent)):
        raise ValueError(f"Unsafe run path {path}")
    return path


def clear(root, paths):
    for path in paths:
        guard(root, path).unlink(missing_ok=True)


def launch(work, label, command, stall):
    """Watch a single child tree. Preserve the exact output of each failed attempt."""
    attempt = len(list(work.glob(label+"-failed-*.log")))
    if attempt > RETRIES:
        raise RuntimeError(f"Recovery exhausted: {label}")
    log = work/(label+".log")
    print(stamp(), label, "attempt", attempt+1, flush=True)
    with log.open("w", encoding="utf-8") as stream:
        proc = subprocess.Popen([sys.executable, "-u", *command], stdout=stream, stderr=subprocess.STDOUT)
        previous = -1
        mark = time.monotonic()
        while proc.poll() is None:
            time.sleep(3)
            size = log.stat().st_size
            if size != previous:
                mark = time.monotonic()
                previous = size
            if time.monotonic()-mark > stall and proc.poll() is None:
                subprocess.run(["taskkill", "/T", "/F", "/PID", str(proc.pid)], check=True,
                               stdout=stream, stderr=subprocess.STDOUT)
                proc.wait(timeout=30)
                print("No log progress for", stall, "seconds", file=stream)
                break
    if proc.returncode == 0:
        return True
    failed = work/f"{label}-failed-{attempt+1}.log"
    log.replace(failed)
    event = dict(time=stamp(), label=label, attempt=attempt+1, returncode=proc.returncode,
                 evidence=failed.name, digest=sha(failed))
    with (work/"incidents.jsonl").open("a", encoding="utf-8") as stream:
        print(json.dumps(event), file=stream)
    print(event, flush=True)
    if attempt >= RETRIES or "FloatingPointError" in failed.read_text("utf-8", errors="replace"):
        raise RuntimeError(f"Stopped after {failed.name}")
    time.sleep(5)
    return False


def verify_snapshots(path, references, milestones):
    state = torch.load(path, map_location="cpu", weights_only=True)
    for key, source in {**references, **milestones}.items():
        target = torch.load(source, map_location="cpu", weights_only=True)["state"]
        copy = state["archive"][key]
        if target.keys() != copy.keys() or any(not torch.equal(p, copy[k]) for k,p in target.items()):
            raise ValueError(f"Snapshot mismatch for {key}")


def over_budget(elapsed, durations, budget, reserve):
    # One completed block is the smallest stoppable unit.
    return elapsed + statistics.mean(durations[-2:])*1.035 + reserve > budget


def pending_handoff(work):
    """A request only reserves the base chain until its handoff window closes."""
    contract = work/"extension.json"
    if not contract.exists() or (work/"base-completed.json").exists():
        return False
    request = read(contract)
    if time.time() >= request["deadline"] - request["reserve"]:
        return False
    try:
        completed = read(work/"completed.json")
    except FileNotFoundError:
        return not (work/"base-completed.json").exists()
    return completed["reason"] == "complete" and completed["actual"] == completed["planned"]


def extend(work, start, blocks, extend_to, deadline, reserve):
    # This process can wait beside the existing coordinator. It cannot use
    # an incomplete block or start after any internal selection has begun.
    until = datetime.fromisoformat(deadline)
    if until.tzinfo is None or not blocks < extend_to <= 9 or not 0 < reserve < until.timestamp()-start:
        raise ValueError("A zoned deadline, bounded reserve and at most nine blocks are required")
    mark = work/"base-completed.json"
    end = work/"completed.json"
    request = dict(schedule=sha(work/"schedule.json"), blocks=extend_to, deadline=until.timestamp(), reserve=reserve)
    contract = work/"extension.json"
    if not contract.exists():
        write(contract, request)
    if read(contract) != request:
        raise ValueError("Changed extension contract")
    if not mark.exists():
        print(stamp(), "Waiting for original completed schedule", flush=True)
        while not end.exists():
            if time.time() >= until.timestamp()-reserve:
                raise TimeoutError("Original schedule exceeded the extension window")
            time.sleep(.5)
        if time.time() >= until.timestamp()-reserve:
            raise TimeoutError("No extension time left. Keep the original seal")
        handoff = read(end)
        if (handoff["sha256"] != sha(work/"chain.json") or handoff["actual"] != blocks or
                handoff["planned"] != blocks or handoff["reason"] != "complete" or
                any((work/key).exists() for key in ("selection", "frozen.json", "assessed.json"))):
            raise ValueError("Require a complete, unexamined chain before extension")
        end.replace(mark)
    if end.exists() or (work/"selection").exists():
        raise ValueError("Cannot extend an examined chain")
    return (until.timestamp()-start)/3600


def cycle(work, save, pool, assets, blocks=7, block=350, hours=9., reserve=2400, refine_after=None, refined_dll=None,
          extend_to=None, deadline=None, final_reserve=4800):
    if not 1 <= blocks <= 8 or block <= 0 or block % 10 or not 0 < reserve < hours*3600:
        raise ValueError("Invalid schedule")
    refs = {-2: assets/"nn-checkpoints/Stage1-v2/games-240000.pt",
            -1: assets/"nn-checkpoints/Stage1.5/games-250000.pt",
            0: assets/"nn-checkpoints/Stage2/games-360000.pt"}
    source = assets/"deck-pools/Stage2/ai-deck-pool.json"
    if [sha(p) for p in [*refs.values(),source]] != [V240,V250,V1,POOL]:
        raise ValueError("Unexpected reference file")
    for path in (work, save, pool):
        path.mkdir(exist_ok=True, parents=True)
    if len({p.resolve() for p in (work, save, pool)}) != 3 or not COLLECTOR.is_file():
        raise ValueError("Require distinct outputs and a built collector")
    manifest = work/"schedule.json"
    config = dict(block=block, blocks=blocks, seed=SEED, hours=hours, reserve=reserve,
                  collector=sha(COLLECTOR), pool=POOL, anchors=[V240,V250,V1], pgo=os.environ["DOTNET_TieredPGO"])
    if not manifest.exists():
        if any(save.iterdir()) or any(pool.iterdir()):
            raise ValueError("Use empty directories for a fresh run")
        log = work/"evo1.log"
        write(manifest, dict(config=config, start=log.stat().st_birthtime if log.exists() else time.time()))
    old = read(manifest)
    if old["config"] != config:
        raise ValueError("Changed run settings")
    start = old["start"]
    anneal_waves = blocks*block
    if extend_to is not None:
        if not deadline or refine_after is None:
            raise ValueError("Require a deadline and an existing refinement to extend")
        hours = extend(work, start, blocks, extend_to, deadline, final_reserve)
        reserve, blocks = final_reserve, extend_to
    elif (work/"base-completed.json").exists():
        raise ValueError("Resume the existing extension")
    chain = read(work/"chain.json") if (work/"chain.json").exists() else []
    change = work/"refinement.json"
    if (refine_after is None) != (refined_dll is None) or (change.exists() and refine_after is None):
        raise ValueError("Resume with the pinned refinement schedule and collector")
    if refine_after is not None:
        if not 0 < refine_after <= block*len(chain) or refine_after % block:
            raise ValueError("Refinement requires a complete sealed block")
        transition = dict(after=refine_after, parent=chain[refine_after//block-1]["result"],
                          collector=sha(refined_dll), schedule=sha(manifest))
        if not change.exists():
            if refine_after != len(chain)*block or (work/f"train{len(chain)+1}").exists():
                raise ValueError("Use a clean continuation boundary")
            write(change, transition)
        if read(change) != transition:
            raise ValueError("Changed refinement contract")
    milestones = {}
    previous = refs[0]
    updates = 0
    for i in range(1, blocks+1):
        first, last = (i-1)*block, i*block
        folder, train = work/f"s{i}", work/f"train{i}"
        checkpoint = save/f"games-{last*1000:06d}.pt"
        digest = sha(previous)
        if i <= len(chain):
            entry = chain[i-1]
            if (entry["stage"], entry["model"], entry["result"], entry["elite"]) != (
                    i, digest, sha(checkpoint), sha(folder/"elite.json")):
                raise ValueError("Changed committed block")
            if entry["history"] != sha(folder/"history.json") or any(
                    sha(train/name) != digest for name, digest in entry.get("evidence", {}).items()):
                raise ValueError("Changed block evidence")
            updates = entry["updates"]
        else:
            elapsed = time.time()-start
            if chain and not folder.exists() and over_budget(elapsed, [r["duration"] for r in chain],
                                                            hours*3600, reserve):
                print(stamp(), "Stopping at full block", i-1, "elapsed", elapsed, flush=True)
                break
            block_start = start if not chain else chain[-1]["ended"]
            refined = refine_after is not None and first >= refine_after
            if not (folder/"certificate.json").exists() or (
                    refined and read(folder/"certificate.json").get("axisLimit") != 5):
                while not launch(work, f"evo{i}", [HERE/"overnight_qd.py", work, str(i), previous, source], 540):
                    pass
            elite = check_pool(folder, i, digest)
            history = sha(folder/"history.json")
            if read(folder/"certificate.json")["history"] != history:
                raise ValueError("Changed historical population")
            print(stamp(), "verified elites", i, elite, flush=True)
            while not (train/"totals.json").exists():
                warm = (["--checkpoint", previous, "--anchor", refs[-2], "--anchor250", refs[-1]]
                        if i == 1 else ["--resume", previous])
                segment = train
                if train.exists():
                    segment, warm, step = resume_segment(train, save, elite, first, last, warm,
                                                         block=block, seed=SEED, history=history)
                    print(stamp(), "Restoring from wave", step, flush=True)
                args = [HERE/"runner.py", "train", "--seed", str(SEED), "--waves", str(blocks*block),
                        "--block", str(block), "--stop-at", str(last), "--joint-pool", folder/"elite.json",
                        "--history", folder/"history.json", "--checkpoint-dir", save, "--out", segment, *warm]
                if refined:
                    args.extend(["--refine-after",str(refine_after),"--refined-dll",refined_dll])
                if first >= anneal_waves:
                    args.extend(["--anneal-waves",str(anneal_waves)])
                if launch(work, f"train{i}", args, 270) and segment != train:
                    join_segments(train, segment, first, last, digest, elite, history)
            conf = read(train/"config.json")
            params = conf["config"]
            if (conf["sha256"]["checkpoint"], params["start_wave"], params["stop_at"], params["seed"],
                params["elite_digest"], params["history_digest"]) != (digest, first, last, SEED, elite, history):
                raise ValueError("Training chain mismatch")
            result = audit(train, save, updates)
            updates += result["counts"]["minibatches"]
            if result["milestones"][checkpoint.name]["sha256"] != sha(checkpoint):
                raise ValueError("Unaudited checkpoint")
            cover = result["coverage"]
            if any(cover[k]["covered"] != 645 for k in ("generated","learner","nonzero_embedding_updates")):
                raise ValueError("Incomplete card coverage")
            verify_snapshots(checkpoint, refs, milestones)
            ended = time.time()
            evidence = {name:sha(train/name) for name in ("metrics.jsonl","card_totals.json","audit.json")}
            chain.append(dict(stage=i, model=digest, elite=elite, history=history, updates=updates, evidence=evidence,
                              result=sha(checkpoint), file=checkpoint.name, ended=ended, duration=ended-block_start))
            write(work/"chain.json", chain)
            clear(save, [save/"rolling.pt"])
            clear(work, [folder/"tables"/"wave.json", folder/"tables"/"metrics.jsonl",
                         folder/"tables"/"pool.json", folder/"tables"/"pairs.json",
                         folder/"screen-pool.json", folder/"random.json", folder/"starters.json"])
            for part in (train, *work.glob(f"train{i}-part-*")):
                clear(work, [part/"wave.json", part/"coverage.jsonl"])
            print(stamp(), "COMMITTED", chain[-1], flush=True)
        previous = checkpoint
        milestones[last] = checkpoint
    if not chain:
        raise RuntimeError("No complete blocks")
    write(work/"completed.json", dict(sha256=sha(work/"chain.json"), elapsed=time.time()-start,
          planned=blocks, actual=len(chain), reason="complete" if len(chain)==blocks else "budget"))
    print(stamp(), "TRAINING COMPLETE", len(chain), flush=True)


def main():
    parser = argparse.ArgumentParser()
    for name in ("work", "save", "pool", "assets"):
        parser.add_argument(name, type=Path)
    parser.add_argument("--refine-after", type=int)
    parser.add_argument("--refined-dll", type=Path)
    parser.add_argument("--extend-to", type=int)
    parser.add_argument("--deadline", help="Local ISO 8601 timestamp with UTC offset")
    parser.add_argument("--final-reserve", type=int, default=4800)
    parser.add_argument("--blocks", type=int, default=7)
    parser.add_argument("--block", type=int, default=350)
    parser.add_argument("--hours", type=float, default=9.)
    parser.add_argument("--reserve", type=int, default=2400)
    args = parser.parse_args()
    os.environ.update(GWENT_V2_ADAPTER="1", DOTNET_TieredPGO="0", OMP_NUM_THREADS="2", PYTHONDONTWRITEBYTECODE="1")
    torch.set_num_threads(2)
    if not ctypes.windll.kernel32.SetThreadExecutionState(0x80000001):
        raise OSError("Cannot keep the offline run awake")
    try:
        cycle(**vars(args))
    finally:
        ctypes.windll.kernel32.SetThreadExecutionState(0x80000000)


if __name__ == "__main__":
    main()
