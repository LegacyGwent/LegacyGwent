"""Run the internal three-block Stage 2 schedule. Never invokes the external gate."""
from collections import Counter
import argparse
import json
import shutil
import statistics
from pathlib import Path
import subprocess
import sys

from audit_training import audit
from league import HERE, V240, V250, read, sha, verify_pairs, write
from qd import FACTIONS, identity, similarity


def check_field(folder, digest):
    data = read(folder/"field.json")
    for name in ("screen", "refine"):
        row = read(folder/(name+".json"))
        verify_pairs(row["schedule"],row["pairs"])
        if row["sha256"] != digest:
            raise ValueError("Wrong evolution actor")
    screen, refine = read(folder/"screen.json"),read(folder/"refine.json")
    ix = data["shortlist"]
    extra = [[ix[i],ix[j],x,y] for i,j,x,y in refine["pairs"]]
    if (data["decks"]!=screen["decks"] or [data["decks"][i] for i in ix]!=refine["decks"] or
            data["pairs"]!=screen["pairs"]+extra):
        raise ValueError("Mismatched preliminary and refined results")


def check_pool(folder, version, digest):
    elite = read(folder/"elite.json")
    decks = elite["decks"]
    if elite["ruleset"] != "standard" or len(decks) != 125:
        raise ValueError("Unexpected elite pool")
    if (folder/"certificate.json").exists() and read(folder/"certificate.json").get("axisLimit"):
        from interaction import InteractionCatalog
        catalog = InteractionCatalog(read(folder/"catalog.json")["cards"])
        packages = Counter((d["faction"],k) for d in decks
                           for k in catalog.axes(d))
        if max(packages.values(),default=0) > 5:
            raise ValueError("Excess package concentration")
    data = read(folder/"field.json")
    qualified = {identity(data["decks"][i]) for i in data["shortlist"]}
    if not {identity(d) for d in decks} <= qualified:
        raise ValueError("Unranked candidate in elite set")
    for f in FACTIONS:
        group = [d for d in decks if d["faction"] == f]
        if (len(group)!=25 or max(Counter(d["leader"] for d in group).values())>7 or
                any(similarity(a,b)>.45 for i,a in enumerate(group) for b in group[:i])):
            raise ValueError("Training archive collapsed")
    check_field(folder, digest)
    pool = sha(folder/"elite.json")
    record = dict(model=digest,stage=version,pool=pool,field=sha(folder/"field.json"))
    if (folder/"certificate.json").exists():
        cert = read(folder/"certificate.json")
        if any(cert[k]!=v for k,v in record.items()):
            raise ValueError("Stale elite certificate")
    else:
        write(folder/"certificate.json",record)
    return pool


def verify_anchors(path, v240, v250):
    import torch
    archive = torch.load(path, map_location="cpu", weights_only=True)["archive"]
    for version, source in ((-1,v240),(0,v250)):
        expected = torch.load(source, map_location="cpu", weights_only=True)["state"]
        if expected.keys()!=archive[version].keys() or any(
                not torch.equal(v,archive[version][k]) for k,v in expected.items()):
            raise ValueError("Mutated historical anchor")


def segment_recipe(config):
    return config.get("refine_after"), config.get("refined_sha256"), config.get("anneal_waves")


def resume_segment(train, save, pool, first, last, warm, *, block=120, seed=53100001, history=None):
    # Never append new metrics to a failed wave. Keep the longest prefix covered by
    # a verified rolling file and collect the suffix in a fresh directory.
    import torch
    previous = sorted(train.parent.glob(train.name+"-part-*"))
    complete = {}
    recipe = None
    for segment in [train,*previous]:
        if not (segment/"metrics.jsonl").exists():
            continue
        config = read(segment/"config.json")["config"]
        if recipe is None:
            recipe = segment_recipe(config)
        if recipe != segment_recipe(config):
            raise ValueError("Mixed refinement schedules")
        if config["elite_digest"] != pool or config.get("history_digest") != history:
            raise ValueError("Cannot combine changed pools")
        with (segment/"metrics.jsonl").open(encoding="utf-8") as a, (segment/"coverage.jsonl").open(encoding="utf-8") as b:
            for metric, exposure in zip(a,b):
                if metric.endswith("\n") and exposure.endswith("\n"):
                    x,y = json.loads(metric),json.loads(exposure)
                    if x["step"] == y["step"] and x.get("receipt") == y.get("receipt"):
                        complete[x["step"]] = x.get("receipt")
    path = save/"rolling.pt"
    step = first
    if path.exists():
        state = torch.load(path,map_location="cpu",weights_only=True)
        if first < state["step"] < last:
            stage = first//block+1
            if recipe is not None and state.get("refine_after") != recipe[0]:
                raise ValueError("Rolling file belongs to another recipe")
            if (state["pools"].get(stage)!=pool or state["seed"]!=seed or
                    state.get("history", {}).get(stage)!=history):
                raise ValueError("Rolling state belongs to another pool")
            if (set(range(first+1,state["step"]+1)) <= complete.keys() and
                    complete[state["step"]] == state.get("receipt") and
                    (state.get("receipt") or not previous or history is None)):
                step, warm = state["step"], ["--resume",path]
    out = train.with_name(train.name+f"-part-{len(previous):03d}")
    return out,warm,step


def join_segments(train, last_run, first, last, digest, pool, history=None):
    # Only published versions survive. A resumed suffix supersedes any abandoned rows.
    segments = [train, *sorted(train.parent.glob(train.name+"-part-*"))]
    rows = {}
    recipe = segment_recipe(read(last_run/"config.json")["config"])
    for segment in segments:
        if not (segment/"metrics.jsonl").exists():
            continue
        cfg = read(segment/"config.json")
        if segment_recipe(cfg["config"]) != recipe:
            raise ValueError("Mixed refinement schedules in an interrupted block")
        if cfg["config"]["elite_digest"] != pool or cfg["config"].get("history_digest") != history:
            raise ValueError("Mixed pools in an interrupted block")
        if cfg["config"]["start_wave"]==first and cfg["sha256"]["checkpoint"]!=digest:
            raise ValueError("Wrong initial checkpoint")
        with (segment/"metrics.jsonl").open(encoding="utf-8") as a, (segment/"coverage.jsonl").open(encoding="utf-8") as b:
            for metric, exposure in zip(a,b):
                if not metric.endswith("\n") or not exposure.endswith("\n"):
                    continue
                x,y = json.loads(metric), json.loads(exposure)
                if x["step"]!=y["step"] or x.get("receipt") != y.get("receipt"):
                    raise ValueError("Incomplete exposure records")
                rows[x["step"]] = x,y
    ordered = [rows[step] for step in range(first+1,last+1)]
    for index, name in enumerate(("metrics","coverage")):
        target = train/(name+".jsonl")
        temp = train/(name+".tmp")
        temp.write_text("".join(json.dumps(p[index])+"\n" for p in ordered),"utf-8")
        temp.replace(target)
    for name in ("wave.json","catalog.json","pool.json"):
        shutil.copyfile(last_run/name,train/name)
    if not (train/"config.json").exists():
        shutil.copyfile(last_run/"config.json",train/"config.json")
    totals = {k:sum(m[k] for m,_ in ordered) for k in ("games","decisions","rows")}
    elapsed = sum(m["wall_s"] for m,_ in ordered)
    gpu = [[i,m["gpu_avg"]] for i,(m,_) in enumerate(ordered)]
    write(train/"gpu.json",gpu)
    write(train/"totals.json",dict(**totals, seconds=elapsed, dps=totals["decisions"]/elapsed,
          gpu_avg=statistics.mean(v for i,v in gpu), gpu_samples=len(gpu), recovered=True,
          peak_allocated_mib=max(m["peak_mib"] for m,_ in ordered)))


def cycle(work, save, v240, v250, start):
    if sha(v240) != V240 or sha(v250) != V250:
        raise ValueError("Wrong curriculum anchors")
    save.mkdir(exist_ok=True, parents=True)
    history = []
    updates = 0
    previous = v250
    for i in range(1,4):
        folder, train = work/f"s{i}", work/f"train{i}"
        if i >= start and not (folder/"elite.json").exists():
            with (work/f"evo{i}.log").open("w",encoding="utf-8") as log:
                subprocess.run([sys.executable,"-u",HERE/"qd.py",str(i),previous,work],
                               stdout=log,stderr=subprocess.STDOUT,check=True)
        digest = sha(previous)
        pool = check_pool(folder,i,digest)
        if i >= start and not (train/"totals.json").exists():
            warm = ["--checkpoint", v250, "--anchor", v240] if i==1 else ["--resume",previous]
            segment = train
            if train.exists():
                segment, warm, step = resume_segment(train,save,pool,120*(i-1),120*i,warm)
                print("Recovering block",i,"at",step,flush=True)
            with (work/(segment.name+".log")).open("a",encoding="utf-8") as log:
                subprocess.run([sys.executable,"-u",HERE/"runner.py","train","--seed","53100001",
                                "--waves","360","--stop-at",str(120*i),"--joint-pool",folder/"elite.json",
                                "--checkpoint-dir",save,"--out",segment,*warm],stdout=log,stderr=subprocess.STDOUT,check=True)
            if segment!=train:
                join_segments(train,segment,120*(i-1),120*i,digest,pool)
        config = read(train/"config.json")
        if (config["sha256"]["checkpoint"] != digest or config["config"]["elite_digest"] != pool or
                sha(train/"pool.json") != pool or config["config"]["start_wave"] != 120*(i-1) or
                config["config"]["stop_at"] != 120*i):
            raise ValueError("Broken pool or checkpoint chain")
        summary = audit(train,save,updates)
        updates += summary["counts"]["minibatches"]
        previous = save/f"games-{120000*i:06d}.pt"
        if sha(previous) != summary["milestones"][previous.name]["sha256"]:
            raise ValueError("Wrong milestone")
        verify_anchors(previous,v240,v250)
        history.append(dict(stage=i, model=digest, elite=pool, result=sha(previous), updates=updates))
        write(work/"chain.json",history)
        print(f"Completed block {i}",flush=True)


if __name__=="__main__":
    parser=argparse.ArgumentParser()
    for arg in ("work","save","v240","v250"):
        parser.add_argument(arg,type=Path)
    parser.add_argument("--start",type=int,choices=range(1,5),default=1,
                        help="Verify previous blocks before continuing. 4 audits only.")
    cycle(**vars(parser.parse_args()))
