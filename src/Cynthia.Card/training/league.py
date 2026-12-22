"""Paired offline matches. No learner, construction fitness never imports an external policy."""
import hashlib
import json
import mmap
from pathlib import Path
import subprocess
import time
from types import SimpleNamespace
import uuid

import torch

from runner import EntityNet, GpuMonitor, SLOT, connect, predict, service, stable_greedy, collector_dll

HERE = Path(__file__).resolve().parent
PROTOTYPES = HERE/"ai-deck-pool.json"
COLLECTOR = collector_dll()
V240 = "9a1011cb39ae784aa1622cd6591be8f5ae9e10c0551516914921188b674eea92"
V250 = "857f8bc9daccf96cf8b652a44186c5d1df76e47943456b5aa75d6b5ff0b4834b"


def read(path):
    return json.loads(path.read_text("utf-8"))


def write(path, value):
    tmp = path.with_suffix(path.suffix + ".tmp")
    tmp.write_text(json.dumps(value, ensure_ascii=False, allow_nan=False, separators=(",", ":")), "utf-8")
    tmp.replace(path)


def sha(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def verify_freeze(work, save, pool, expected=None):
    """Bind every result to the same locked chain, including direct evaluator entry points."""
    lock = read(work/"frozen.json")
    if (expected is not None and lock != expected) or Path(lock["file"]).name != lock["file"]:
        raise ValueError("Changed freeze record or invalid checkpoint name")
    for name, path in (("model", save/lock["file"]), ("pool", pool/"ai-deck-pool.json"),
                       ("certificate", pool/"qualification.json"), ("chain", work/"chain.json"),
                       ("selection", work/"selection/winner.json")):
        if sha(path) != lock[name]:
            raise ValueError(f"Changed locked {name}")
    return lock


def actor(path, catalog):
    ck = torch.load(path, map_location="cpu", weights_only=True)
    if any(ck["signature"][k] != catalog[k] for k in ("version", "ids", "schema")):
        raise ValueError("Actor schema mismatch")
    model = EntityNet(len(catalog["ids"])+1).eval().bfloat16()
    model.load_state_dict(ck["state"])
    return model.requires_grad_(False).cuda()


class FastRank:
    """Static graph for the common case. Larger observations take the regular path."""
    def __init__(self):
        self.graph = None

    @torch.inference_mode()
    def __call__(self, model, meta, entities, actions):
        n, e, _ = entities.shape
        a = actions.shape[1]
        if e > 96 or a > 32 or n > 256:
            return stable_greedy(model, meta, entities, actions)
        if self.graph is None:
            self.x = entities.new_zeros(256, 96, 64)
            self.y = actions.new_zeros(256, 32, 8)
            self.x[:, 0, 2] = self.y[:, 0, 1] = 1
            stream = torch.cuda.Stream()
            stream.wait_stream(torch.cuda.current_stream())
            with torch.cuda.stream(stream):
                for _ in range(3):
                    predict(model, self.x, self.y, greedy=True)
            torch.cuda.current_stream().wait_stream(stream)
            self.graph = torch.cuda.CUDAGraph()
            with torch.cuda.graph(self.graph, stream=stream):
                self.output = predict(model, self.x, self.y, greedy=True)
        self.x.zero_()
        self.y.zero_()
        self.x[:, 0, 2] = self.y[:, 0, 1] = 1
        self.x[:n, :e].copy_(entities)
        self.y[:n, :a].copy_(actions)
        self.graph.replay()
        return self.output[:n]


def nonterminating(folder, seed, count):
    """Only evidenced recursive generation loops may void an internal panel."""
    failed = []
    for path in folder.glob("failure-*.json"):
        item = read(path)
        if not 0 <= item["gameId"] < 2*count or item["matchSeed"] != seed+item["gameId"]//2:
            continue
        if ("Headless step limit 300 exceeded" not in item["error"] or
                item["error"].count("PlayNewStayCards") < 50):
            return []
        failed.append(item["matchSeed"])
    return sorted(set(failed))


def play(folder, net, mode, games, seed, *, rival=None, dll=COLLECTOR, env=None, fast=None):
    monitor = GpuMonitor()
    tag = "lg-qd-"+uuid.uuid4().hex
    config = SimpleNamespace(start_wave=0, stop_at=1, mode=mode, out=folder, games=games)
    start = time.monotonic()
    child = subprocess.Popen(["dotnet", dll, mode, tag, folder, "1", str(games), "768", "256", "2", str(seed)],
                             env=env)
    try:
        with connect(tag, child) as pipe, mmap.mmap(-1, 2*SLOT, tagname=tag) as buf:
            service(config, pipe, buf, net, monitor, None, rival, evaluator=fast)
        if child.wait(timeout=30):
            raise RuntimeError(f"Collector exited with {child.returncode}")
    finally:
        if child.poll() is None:
            child.terminate()
            child.wait()
        monitor.close()
    matches = read(folder/"wave.json")["matches"]
    if len(matches) != games:
        raise ValueError("Incomplete paired fixture")
    for i, m in enumerate(matches):
        scores = [a-b for a,b in zip(m["score0"][:m["rounds"]], m["score1"])]
        wins, losses = sum(s >= 0 for s in scores), sum(s <= 0 for s in scores)
        if ((m["mode"], m["id"], m["first"], m["starts"][0], m["seed"], m["bids"], m["frozen"]) !=
                (mode, i, i%2, i%2, seed+i//2, 2, -1) or m["fallbacks"] or
                not (len(scores) in (2, 3) and max(wins, losses) == 2 and
                     (wins > losses)-(wins < losses) == m["result0"])):
            raise ValueError(f"Pair or settlement mismatch {i}")
    return matches, time.monotonic()-start


def verify_pairs(schedule, outcomes):
    if len(schedule)!=len(outcomes):
        raise ValueError("Incomplete outcome cache")
    for (a,b),(i,j,x,y) in zip(schedule,outcomes,strict=True):
        if (a,b)!=(i,j) or x not in (-1,0,1) or y not in (-1,0,1):
            raise ValueError("Corrupted pair or outcome")


def paired(folder, decks, pairs, net, seed, *, mode="league", rival=None, fast=None, env=None):
    if mode not in ("league", "benchmark", "heuristic", "uniform") or (mode == "benchmark") != (rival is not None):
        raise ValueError("Invalid internal fixture")
    folder.mkdir(parents=True, exist_ok=True)
    write(folder/"pool.json", dict(ruleset="standard", decks=decks))
    write(folder/"pairs.json", pairs)
    matches, elapsed = play(folder, net, mode, 2*len(pairs), seed, fast=fast, rival=rival, env=env)
    outcomes = []
    for i, (a,b) in enumerate(pairs):
        group = matches[i*2:i*2+2]
        if not all((m["deck"], m["opponent"]) == (decks[a]["name"], decks[b]["name"]) for m in group):
            raise ValueError("Swapped decks")
        outcomes.append((a,b,group[0]["result0"],group[1]["result0"]))
    return outcomes, matches, elapsed
