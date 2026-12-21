"""Read-only arena exams. This process has no learner or optimizer."""
import argparse
from collections import Counter
import hashlib
import json
import mmap
import os
from pathlib import Path
import shutil
import subprocess
from types import SimpleNamespace
import uuid

import torch

from runner import DLL, EntityNet, GpuMonitor, SLOT, connect, service
from standard_evaluation import canonical_digest, diagnostics, paired_interval, read, split

HERE = Path(__file__).resolve().parent
BASE = Path(r"D:\LegacyGwent")
SNAPSHOT = BASE/"artifacts/arena-snapshots/arena-50-holdout-benchmark.json"
CHECKPOINT = BASE/"artifacts/nn-checkpoints/Stage1-v2/games-240000.pt"
SOURCE = BASE/"arena/arena-mcp"
FIXTURES = {"mirror": (300, 821000001), "cross": (3000, 822000001)}
HASHES = {
    SNAPSHOT: "5816bb3fffddfe0032305168ea91bd4699e5b3e5c5c72d9c5f3efbca0c864234",
    CHECKPOINT: "9a1011cb39ae784aa1622cd6591be8f5ae9e10c0551516914921188b674eea92",
    SOURCE/"engine/Policy.cs": "609436f6abea5e664933b3f723dfe35fcae67d8fdfd1c0e91cf8856f33f9a5e3",
    SOURCE/"engine-board/BoardPlayer.cs": "3f67171f5b7ae4e964f57da0fd322c63630e813df49fefc5b19185e4c8ab47da",
    SOURCE/"engine-board/worker.patch": "5f5093b43944eb5003d2751646d06d792494e9795ebe503ae7dc8e6c5f33e9c2",
}


def require(ok, why):
    if not ok:
        raise ValueError(why)


def sha(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def build(root):
    collector = DLL.parents[3]
    policy = root/"policy"
    policy.mkdir()
    for file in ("engine/Policy.cs", "engine-board/BoardPlayer.cs"):
        shutil.copyfile(SOURCE/file, policy/Path(file).name)
    # Use the arena's own opt-in worker delta, only on the temporary copy.
    subprocess.run(["git", "apply", "--include=Policy.cs", SOURCE/"engine-board/worker.patch"],
                   cwd=policy, check=True)
    artifacts = root/"build"
    subprocess.run(["dotnet", "build", collector, "-c", "Release", "--artifacts-path", artifacts,
                    f"-p:CustomAfterMicrosoftCommonTargets={collector/'Arena.targets'}",
                    f"-p:ArenaPolicyDirectory={policy}"], check=True)
    return artifacts/"bin"/collector.name/"release"/DLL.name


def audit(folder, mode):
    snap = read(SNAPSHOT)
    entries = sorted(snap["entries"], key=lambda e: e["overall_rank"])
    own = read(HERE/"ai-deck-pool.json")["decks"]
    require(len(entries) == 50 and len(own) == 30 and snap["forbid_training"] and snap["read_only_holdout"],
            "Wrong exam input")
    matches = read(folder/"wave.json")["matches"]
    count, seed = FIXTURES[mode]
    require(len(matches) == count, "Incomplete fixture")
    for i, m in enumerate(matches):
        h = entries[i//6 if mode == "mirror" else (i//2)%50]
        a = h if mode == "mirror" else own[i//100]
        pilot = "BoardPlayer" if h["strategy"].get("pilot") == "board" else "ArenaPlayer"
        require((m["mode"], m["id"], m["first"], m["starts"][0], m["seed"], m["pilot"],
                 m["deck"], m["opponent"], m["rank"], m["fallbacks"], m["frozen"]) ==
                (mode, i, i%2, i%2, seed+i//2, pilot, a["name"], h["name"], h["overall_rank"], 0, -1),
                f"Wrong pairing or policy {i}")
        require(mode != "mirror" or m["mirrorIdentity"], f"Not a mirror {i}")
        bids = sorted((t["seat"], t["menu"]) for t in m["trace"] if t["isBid"])
        require(bids == [(0, 6), (1, 6)] and len(m["trace"]) == m["step"] + m["local"], f"Bad clock/bid {i}")
        r = m["rounds"]
        scores = [x-y for x, y in zip(m["score0"][:r], m["score1"][:r])]
        wins, losses = sum(s >= 0 for s in scores), sum(s <= 0 for s in scores)
        require(r in (2, 3) and max(wins, losses) == 2 and (wins > losses)-(wins < losses) == m["result0"],
                f"Inconsistent score {i}")
        m["ownFaction"], m["rivalFaction"] = a["faction"], h["faction"]
    factions = sorted(snap["faction_counts"])
    result = dict(mode=mode, all=split(matches), ci95=paired_interval(matches), seed=seed,
                  digest=canonical_digest(matches), shortfalls=sum(len(m["shortfalls"]) for m in matches),
                  fallbacks=sum(m["fallbacks"] for m in matches), pilots=dict(Counter(m["pilot"] for m in matches)),
                  actor=diagnostics(matches, 0), top10=split([m for m in matches if m["rank"] <= 10]),
                  by_rank=[dict(rank=e["overall_rank"], name=e["name"], faction=e["faction"],
                                pilot=e["strategy"].get("pilot", "off"),
                                **split([m for m in matches if m["rank"] == e["overall_rank"]])) for e in entries])
    for field in ("ownFaction", "rivalFaction"):
        result[field] = {f: split([m for m in matches if m[field] == f]) for f in factions}
    if mode == "cross":
        result["matrix"] = {f: {g: split([m for m in matches if m["ownFaction"] == f and m["rivalFaction"] == g])
                                for g in factions} for f in factions}
    (folder/"results.json").write_text(json.dumps(result, ensure_ascii=False, indent=2), "utf-8")
    print(mode, result["all"], result["ci95"], result["top10"]["total"], flush=True)
    return result


def run(dll, net, mode, directory, repeat):
    games, seed = FIXTURES[mode]
    directory.mkdir()
    shutil.copyfile(HERE/"ai-deck-pool.json", directory/"pool.json")
    tables, batch, wait = (96, 128, 1) if repeat else (384, 256, 2)
    config = SimpleNamespace(start_wave=0, stop_at=1, mode=mode, out=directory, games=games)
    tag = "arena-exam-"+uuid.uuid4().hex
    monitor = GpuMonitor()
    child = subprocess.Popen(["dotnet", dll, mode, tag, directory, *map(str, (1, games, tables, batch, wait, seed))],
                             env=dict(os.environ, GWENT_ARENA_SNAPSHOT=str(SNAPSHOT)))
    try:
        with connect(tag, child) as pipe, mmap.mmap(-1, SLOT*2, tagname=tag) as buf:
            service(config, pipe, buf, net, monitor, None, None)
        require(child.wait(timeout=30) == 0, "Failed collector")
    finally:
        if child.poll() is None:
            child.terminate()
            child.wait()
        monitor.close()
    return audit(directory, mode)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--replay", action="store_true")
    parser.add_argument("--candidate", type=Path, help="Scheduled, frozen Stage 1.5 endpoint only")
    args = parser.parse_args()
    root = args.out.resolve()
    require(root.is_relative_to((BASE/"artifacts").resolve()), "Use a fresh artifact directory")
    for path, value in HASHES.items():
        require(sha(path) == value, f"Unrecognized input {path.name}")
    root.mkdir(exist_ok=False, parents=True)
    dll = build(root)
    subprocess.run(["dotnet", dll, "catalog", root/"catalog.json"], check=True)
    subprocess.run(["dotnet", dll, "validate", HERE/"ai-deck-pool.json"], check=True)
    catalog = read(root/"catalog.json")
    sign = {k: catalog[k] for k in ("schema", "version", "ids")}
    payload = (HERE/"ai-deck-pool.json").read_text("utf-8").replace("\n", "\r\n").encode("utf-8")
    sign["pool"] = hashlib.sha256(payload).hexdigest()
    actor = args.candidate or CHECKPOINT
    digest = sha(actor)
    checkpoint = torch.load(actor, map_location="cpu", weights_only=True)
    require(checkpoint["signature"] == sign, "Wrong actor schema")
    if args.candidate:
        require(checkpoint.get("generalize") and checkpoint["step"] == checkpoint["waves"] and
                checkpoint["games"] == 1000 and 240 <= checkpoint["step"] <= 300,
                "Stage 1.5 exam requires a completed schedule")
    else:
        require(checkpoint["step"] == 240, "Wrong Stage 1-v2 step")
    net = EntityNet(len(sign["ids"])+1).cuda().eval().bfloat16()
    net.load_state_dict(checkpoint["state"])
    del checkpoint
    meta = dict(actor_sha256=digest, inputs={file.name: digest for file, digest in HASHES.items()}, fixtures=FIXTURES,
                patched_policy=sha(root/"policy/Policy.cs"), binary=sha(dll), signature=sign["pool"],
                torch=torch.__version__, gpu=torch.cuda.get_device_name(0))
    (root/"manifest.json").write_text(json.dumps(meta, indent=2), "utf-8")
    results = {mode: run(dll, net, mode, root/mode, False) for mode in FIXTURES}
    if args.replay:
        for mode in FIXTURES:
            second = run(dll, net, mode, root/(mode+"-repeat"), True)
            require(results[mode]["digest"] == second["digest"], f"Unstable replay {mode}")
    for path, value in HASHES.items():
        require(sha(path) == value, f"Input changed during exam {path.name}")
    require(sha(actor) == digest, "Actor changed during exam")
    wins = results["mirror"]["all"]["total"]["wins"]
    print("Mirror wins", wins, "out of 300.", "PASS" if wins >= 240 else "STOP", flush=True)


if __name__ == "__main__":
    main()
