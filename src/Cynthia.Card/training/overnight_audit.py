"""Compact, recheckable training evidence. No external exam data or discarded deck lists."""
import argparse
from collections import Counter
import csv
import gzip
import json
from pathlib import Path
import shutil
import statistics

from audit_training import verify_checkpoint, verify_waves
from league import read, sha, write, verify_freeze
from overnight import verify_snapshots
from overnight_metrics import aggregate
from overnight_gate import verify_chain


def rows(path):
    with path.open(encoding="utf-8") as stream:
        for line in stream:
            yield json.loads(line)


def summarize(work, save, pool, assets):
    import torch
    torch.set_num_threads(2)
    verify_freeze(work, save, pool)
    assessed = read(work/"assessed.json")
    if any(sha(pool/(name+".json")) != assessed[name] for name in ("internal", "external")):
        raise ValueError("Changed final assessment")
    chain = verify_chain(work, save, assets/"deck-pools/Stage2/ai-deck-pool.json")
    config = read(work/"schedule.json")
    block = config["config"]["block"]
    refs = {-2: assets/"nn-checkpoints/Stage1-v2/games-240000.pt",
            -1: assets/"nn-checkpoints/Stage1.5/games-250000.pt",
            0: assets/"nn-checkpoints/Stage2/games-360000.pt"}
    snapshots, summary, cards, waves = {}, [], {}, []
    keys = ("step","actor","opponent","pfsp_score","games","historical_games","pressure_games",
            "history_seats","random_seats","decisions","rows","available","optimized_rows","minibatches",
            "lag","dropped","lr","ent_coef","bid_ent_coef","bid_kl","play_kl","bid_entropy","play_entropy","kl","first_kl","kl_stop","entropy","value_mse","grad_norm",
            "blocked_r1","blocked_r2","shortfalls","wall_s","wall_dps","gpu_avg","peak_mib")
    updates = 0
    for entry in chain:
        i = entry["stage"]
        folder, source = work/f"s{i}", work/f"train{i}"
        table = list(rows(source/"metrics.jsonl"))
        params = read(source/"config.json")["config"]
        verify_waves(table, params)
        if len(table) != block or table[-1]["step"] != i*block:
            raise ValueError("Missing absolute waves")
        updates += sum(r["minibatches"] for r in table)
        path = save/entry["file"]
        state = verify_checkpoint(path, params, i*block, updates)
        if state["receipt"] != table[-1].get("receipt") or entry["updates"] != updates:
            raise ValueError("Wrong publication receipt or Adam clock")
        verify_snapshots(path, refs, snapshots)
        snapshots[i*block] = path
        for row in table:
            waves.append(dict(stage=i, **{k:row.get(k) for k in keys}))
        totals = read(source/"card_totals.json")
        if len(totals["cards"]) != 645 or totals["observed_games"] != 1000*block:
            raise ValueError("Wrong card vocabulary or wave count")
        for key,values in totals["cards"].items():
            if min(values[:4]) <= 0:
                raise ValueError("Missing exposure")
            old = cards.setdefault(key, [0]*5)
            cards[key] = [a+b for a,b in zip(old,values,strict=True)]
        evo = read(folder/"certificate.json")
        evidence = {f:sha(source/f) for f in ("metrics.jsonl","audit.json","card_totals.json","config.json")}
        values = {k:statistics.mean(r[k] for r in table) for k in
                  ("kl","entropy","value_mse","grad_norm","gpu_avg","lr","ent_coef")}
        stats = read(source/"audit.json")
        summary.append(dict(stage=i, sha256=state["sha256"], updates=updates, duration=entry["duration"],
            training=stats["counts"], dps=stats["totals"]["dps"], stopped=stats["stopped_after_one"],
            exposure=stats["coverage"], pfsp=dict(Counter(r["opponent"] for r in table)),
            evidence=evidence, evolution=evo, tactics=aggregate([r["tactics"] for r in table]), **values))
        with (source/"metrics.jsonl").open("rb") as src, gzip.open(save/f"wave-{i}.jsonl.gz","wb") as dst:
            shutil.copyfileobj(src, dst)
    if len(cards)!=645:
        raise ValueError("Card map changed between seasons")
    with (save/"training.csv").open("w",encoding="utf-8",newline="") as f:
        csvout = csv.DictWriter(f,fieldnames=list(waves[0]))
        csvout.writeheader()
        csvout.writerows(waves)
    with (save/"coverage.csv").open("w",encoding="utf-8-sig",newline="") as f:
        csvout = csv.writer(f)
        csvout.writerow(["id","name","faction","group",*totals["fields"]])
        for c in read(work/"s1/catalog.json")["cards"]:
            csvout.writerow([c["id"],c["name"],c["faction"],c["group"],*cards[c["id"]]])
    incidents = list(rows(work/"incidents.jsonl")) if (work/"incidents.jsonl").exists() else []
    for event in incidents:
        log = work/event["evidence"]
        if sha(log) != event["digest"]:
            raise ValueError("Failed process evidence changed")
        with log.open("rb") as src, gzip.open(save/(log.name+".gz"),"wb") as dst:
            shutil.copyfileobj(src, dst)
    for path in work.glob("**/failure-*.json"):
        if path.is_file() and not path.is_symlink():
            shutil.copyfile(path,save/("-".join(path.relative_to(work).parts)))
    for path in (work/"selection").glob("*-void.json"):
        shutil.copyfile(path,save/path.name)
    for name in ("watch.err","watch.log","before.json"):
        if (work/name).exists():
            with (work/name).open("rb") as source, gzip.open(save/(name+".gz"),"wb") as dest:
                shutil.copyfileobj(source,dest)
    for key in ("schedule","chain","completed","frozen","assessed"):
        shutil.copyfile(work/(key+".json"), save/(key+".json"))
    if (work/"base-completed.json").exists():
        for name in ("base-completed.json","extension.json"):
            shutil.copyfile(work/name,save/name)
    if (work/"refinement.json").exists():
        shutil.copyfile(work/"refinement.json",save/"refinement.json")
    shutil.copyfile(work/"selection/winner.json",save/"winner.json")
    write(save/"training.json", dict(blocks=summary, planned=read(work/"completed.json")["planned"],
          trainingSeconds=chain[-1]["ended"]-config["start"], incidents=incidents,
          total={k:sum(r[k] for r in waves) for k in ("games","decisions","rows","optimized_rows",
                "dropped","minibatches","historical_games","pressure_games","history_seats","random_seats","wall_s")},
          minCoverage=dict(zip(totals["fields"], map(min,zip(*cards.values()))))))
    shutil.copyfile(work/"external/v1-reference/results.json",pool/"v1-mirror.json")
    print("Verified",len(waves),"waves and",updates,"optimizer steps")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    for name in ("work","save","pool","assets"):
        parser.add_argument(name, type=Path)
    summarize(**vars(parser.parse_args()))
