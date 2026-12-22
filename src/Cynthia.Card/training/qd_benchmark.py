"""Audit the frozen export and play paired standard-only generation tests."""
import argparse
from collections import Counter
from itertools import combinations
from pathlib import Path
import random
import statistics
import subprocess

from league import COLLECTOR, PROTOTYPES, V240, V250, actor, paired, read, sha, write
from qd import FACTIONS, identity, similarity, elo
from standard_evaluation import fraction, paired_interval, split


def frozen(pool, save, work):
    manifest = read(pool/"qualification.json")
    source = pool/"ai-deck-pool.json"
    if sha(source)!=manifest["pool"] or manifest["minimumWin"]!=.46 or manifest["maximumSimilarity"]!=.45:
        raise ValueError("Changed export or wrong thresholds")
    found = [p for p in save.glob("games-*.pt") if sha(p)==manifest["model"]]
    if len(found)!=1:
        raise ValueError("Missing frozen actor")
    winner, chain = work/"selection/winner.json",work/"chain.json"
    if sha(winner)!=manifest["winner"] or sha(chain)!=manifest["chain"]:
        raise ValueError("Changed final selection or training chain")
    selection = read(winner)
    if (selection["selected"] != found[0].name or
            selection["sha256"][selection["checkpoints"].index(found[0].name)]!=manifest["model"] or
            selection["sha256"]!=[entry["result"] for entry in read(chain)]):
        raise ValueError("Winner is not a verified joint checkpoint")
    subprocess.run(["dotnet", COLLECTOR,"validate-pool",source],check=True)
    return found[0],read(source)["decks"]


def audit_pool(pool, decks):
    manifest = read(pool/"qualification.json")
    panel = manifest["panel"]
    expected = 100 if manifest["seed"] == 645000001 else 50
    width = 4*expected//5
    games = width*2
    if (Counter(d["faction"] for d in panel) != Counter({f:expected//5 for f in FACTIONS}) or
            len(set(map(identity,panel)))!=expected or len({identity(d) for d in decks})!=len(decks)):
        raise ValueError("Duplicate panel or finalists")
    score_map = dict(manifest["scores"])
    if len(score_map)!=manifest["candidates"]:
        raise ValueError("Missing anonymous qualification records")
    bt = elo(max(max(score_map),len(panel)-1)+1, [(i,j,x,y) for i,g in score_map.items() for j,x,y in g])
    for d,entry in zip(decks,manifest["records"],strict=True):
        rows = entry["results"]
        if (d["leader"]!=entry["leader"] or d["deck"]!=entry["deck"] or rows!=score_map[entry["index"]] or
                d["rating"]["elo"]!=round(float(bt[entry["index"]]),2) or
                sum(x==1 for j,x,y in rows)!=d["rating"]["firstWins"] or
                sum(y==1 for j,x,y in rows)!=d["rating"]["secondWins"] or
                entry["name"]!=d["name"] or len(rows)!=width or
            {i for i,x,y in rows}!={i for i,opp in enumerate(panel) if d["faction"]!=opp["faction"]}):
            raise ValueError("Missing paired qualifier")
        scores = [v for _,x,y in rows for v in (x,y)]
        if any(s not in (-1,0,1) for s in scores):
            raise ValueError("Bad qualifier outcome")
        for key,value in (("wins",1),("draws",0),("losses",-1)):
            if scores.count(value)!=d["rating"][key]:
                raise ValueError("Invalid strength record")
        if scores.count(1)/len(scores)<.46:
            raise ValueError("Unqualified finalist")
    by_faction = {}
    all_sim = []
    for f in FACTIONS:
        g = [d for d in decks if d["faction"]==f]
        sims = [similarity(a,b) for a,b in combinations(g,2)]
        all_sim.extend(sims)
        leaders = Counter(d["leader"] for d in g)
        if (not 20<=len(g)<=30 or max(leaders.values())>.3*len(g) or max(sims)>.45 or
                [d["rank"] for d in g]!=list(range(1,len(g)+1)) or
                any(a["rating"]["elo"]<b["rating"]["elo"] for a,b in zip(g,g[1:]))):
            raise ValueError("Diversity or rank violation")
        by_faction[f] = dict(count=len(g),leaders=leaders,cards=len({c for d in g for c in d["deck"]}),
            mean=statistics.mean(sims),maximum=max(sims),minimumWin=min(d["rating"]["wins"] for d in g)/games,
            avgWin=statistics.mean(d["rating"]["wins"] for d in g)/games,
            avgElo=statistics.mean(d["rating"]["elo"] for d in g))
    return dict(decks=len(decks),leaders=len({d["leader"] for d in decks}),
                cards=len({c for d in decks for c in d["deck"]}),sizes=Counter(len(d["deck"]) for d in decks),
                operators=Counter(d["operator"] for d in decks),mean=statistics.mean(all_sim),
                maximum=max(all_sim),by_faction=by_faction,minimumWin=min(d["rating"]["wins"] for d in decks)/games,
                avgWin=statistics.mean(d["rating"]["wins"] for d in decks)/games)


def stratified(decks, seed):
    # For each entrant, draw three independent opposing lists per faction without replacement.
    rng = random.Random(seed)
    groups = [[i for i,d in enumerate(decks) if d["faction"]==f] for f in FACTIONS]
    return [(i,j) for i,_ in enumerate(decks) for group in groups for j in rng.sample(group,3)]


def summary(g):
    return dict(all=split(g),interval=paired_interval(g),
                extra=fraction(sum(m["extra"] for m in g),len(g)),eligible=sum(m["risk"] for m in g))


def main(work, save, pool, v240, v250):
    if sha(v240)!=V240 or sha(v250)!=V250:
        raise ValueError("Stale rivals")
    chosen, decks = frozen(pool,save,work)
    stats = audit_pool(pool,decks)
    write(pool/"diversity.json",stats)
    catalog = read(work/"s3/catalog.json")
    evaluation = work/"benchmark"
    model = actor(chosen,catalog)
    totals = {}
    for key,lists in (("original",read(PROTOTYPES)["decks"]),("evolved",decks)):
        schedule = ([(i,j) for i in range(30) for j in range(30)] if key=="original"
                    else stratified(lists,461000001))
        for k,(opponent,weights) in enumerate([("greedy",None),("v240k",v240),("v250k",v250)]):
            seed = (291400001,291500001,291700001)[k] if key=="original" else 462000001+100000*k
            label = key+"-"+opponent
            out = evaluation/label
            mode = "benchmark" if weights else "heuristic"
            _, matches, elapsed = paired(out,lists,schedule,model,seed,
                                        mode=mode,rival=actor(weights,catalog) if weights else None)
            totals[label] = dict(**summary(matches),elapsed=elapsed,seed=seed,model=sha(chosen),
                                 opponent=sha(weights) if weights else opponent,pool=sha(out/"pool.json"))
            write(evaluation/"results.json",totals)
            print(label,totals[label]["all"]["total"],totals[label]["extra"],flush=True)


if __name__=="__main__":
    parser = argparse.ArgumentParser()
    for arg in ("work","save","pool","v240","v250"):
        parser.add_argument(arg,type=Path)
    main(**vars(parser.parse_args()))
