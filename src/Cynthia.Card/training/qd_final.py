"""Internal checkpoint tournament and the export filter. No access to the external examination."""
import argparse
from collections import Counter
import itertools
import math
from pathlib import Path
import random
import statistics

import numpy as np

from league import PROTOTYPES, actor, paired, read, sha, verify_pairs, write, V250
from joint_cycle import check_pool
from qd import FACTIONS, Season, diverse, elo, identity, similarity, validate

MIN_WIN = .46
MAX_SIM = .45
PER_FACTION = 24


def circular(decks, opponents, rng):
    # Give each deck equal weight in both deck roles. For every draw A,B include B,A.
    schedule = []
    indices = list(range(len(decks)))
    rng.shuffle(indices)
    for k in range(1,opponents+1):
        for a,b in zip(indices, indices[k:]+indices[:k]):
            schedule.extend([(a,b),(b,a)])
    rng.shuffle(schedule)
    return schedule


def choose_actor(work, save):
    root = work/"selection"
    root.mkdir(exist_ok=True)
    candidates = [save/f"games-{s:06d}.pt" for s in (120000,240000,360000)]
    chain = read(work/"chain.json")
    if len(chain)!=3 or [sha(p) for p in candidates]!=[c["result"] for c in chain]:
        raise ValueError("Audit all three training blocks before selection")
    catalog = read(work/"s3/catalog.json")
    for i,entry in enumerate(chain,1):
        initial = V250 if i==1 else chain[i-2]["result"]
        if (entry["model"]!=initial or entry["stage"]!=i or
                entry["elite"]!=check_pool(work/f"s{i}",i,initial)):
            raise ValueError("Incomplete provenance for final selection")
    actors = [actor(p,catalog) for p in candidates]
    results = []
    wins = np.zeros((3,2))
    for label, pool, n in (("original",PROTOTYPES,3),("elite",work/"s3/elite.json",2)):
        decks = read(pool)["decks"]
        seed = 450000001 if label=="original" else 451000001
        schedule = circular(decks,n,random.Random(seed))
        for i,j in itertools.combinations(range(3),2):
            path = root/f"{label}-{i}-{j}.json"
            if not path.exists():
                outcomes, matches, elapsed = paired(root/"tables",decks,schedule,actors[i],seed,
                                                    mode="benchmark",rival=actors[j])
                write(path,dict(outcomes=outcomes,pool=sha(pool),elapsed=elapsed,seed=seed,models=[sha(candidates[k]) for k in (i,j)]))
            raw = read(path)
            verify_pairs(schedule,raw["outcomes"])
            if raw["pool"]!=sha(pool):
                raise ValueError("Changed selection pool")
            if raw["models"] != [sha(candidates[k]) for k in (i,j)] or raw["seed"] != seed:
                raise ValueError("Stale selection")
            scores = [r for a,b,x,y in raw["outcomes"] for r in (x,y)]
            score = .5+.5*statistics.mean(scores)
            col = int(label=="elite")
            wins[i,col] += score/2
            wins[j,col] += (1-score)/2
            results.append(dict(pool=label,i=i,j=j,games=len(scores),win=scores.count(1),
                                draw=scores.count(0),loss=scores.count(-1),seconds=raw["elapsed"]))
    # Equal weight for retention on the old pool and play on the newly evolved one.
    best = max(range(3),key=lambda i:(wins[i].mean(),i))
    summary = dict(checkpoints=[p.name for p in candidates],sha256=[sha(p) for p in candidates],
                   results=results,points=wins.tolist(),selected=candidates[best].name)
    write(root/"winner.json",summary)
    print("Internal selection",summary,flush=True)
    return candidates[best]


def exemplars(work):
    prototypes = read(PROTOTYPES)["decks"]
    panel = prototypes.copy()
    keys = set(map(identity,panel))
    elite = read(work/"s3/elite.json")["decks"]
    # Equal representation from the four quartiles of each faction's current training archive.
    for f in FACTIONS:
        rows = [d for d in elite if d["faction"]==f and identity(d) not in keys]
        if len(rows)<4:
            raise ValueError("Insufficient independent benchmarks")
        for i in range(4):
            d = rows[math.floor((i+.5)*len(rows)/4)]
            panel.append(d)
            keys.add(identity(d))
    return panel


def final_order(work):
    # Keep winners from early generations as challengers. Remeasure all under the same actor.
    originals = read(PROTOTYPES)["decks"]
    latest = {}
    for stage in range(1,4):
        field = read(work/f"s{stage}/field.json")
        decks = field["decks"]
        ratings = elo(len(decks),field["pairs"])
        for i in field["shortlist"]:
            d = decks[i]
            if "operator" not in d:
                continue
            # Small edits to an original seed must evolve further before they can be exported.
            if max(similarity(d,p) for p in originals if p["faction"]==d["faction"]) > .68:
                continue
            latest[identity(d)] = (float(ratings[i])+45*stage, d)
    return [d for _,d in sorted(latest.values(),key=lambda row:-row[0])]


def prepared(decks):
    """Use immutable content-based names within the final tournament."""
    import hashlib
    return [dict(d, name="D"+hashlib.sha256(repr(identity(d)).encode()).hexdigest()[:16]) for d in decks]


def certify(season,panel,candidates,batch):
    # Each deck faces every benchmark of the four other factions on both coins.
    sizes = Counter(d["faction"] for d in panel)
    if set(sizes) != set(FACTIONS) or len(set(sizes.values())) != 1:
        raise ValueError("Panel must be balanced by faction")
    width = 4*len(panel)//5
    # A deck can itself be on the reference panel. Never duplicate its identity in the C# input.
    decks = list(panel)
    index = {identity(d):i for i,d in enumerate(decks)}
    pairs = []
    for d in candidates:
        if identity(d) not in index:
            index[identity(d)]=len(decks)
            decks.append(d)
        pairs.extend((index[identity(d)],j) for j,op in enumerate(panel) if d["faction"]!=op["faction"])
    if len(pairs)!=width*len(candidates):
        raise ValueError("Unbalanced reference panel")
    result = season.score(f"qualify-{batch}",prepared(decks),pairs)
    rows = []
    for pos,d in enumerate(candidates):
        g = result[pos*width:(pos+1)*width]
        if len({b for a,b,x,y in g})!=width or any(a!=index[identity(d)] for a,b,x,y in g):
            raise ValueError("Bad tournament order")
        rows.append((d,[(b,x,y) for a,b,x,y in g]))
    return rows


def admitted(panel, rows, mapping, limit=PER_FACTION, *, axis_limit=None):
    unique = {identity(d):d for d in panel}
    for d,_ in rows:
        unique[identity(d)] = d
    index = {k:i for i,k in enumerate(unique)}
    pairs = [(index[identity(d)],b,x,y) for d,g in rows for b,x,y in g]
    ratings = elo(len(index),pairs)
    passing = []
    for d,g in rows:
        score = [a for b,x,y in g for a in (x,y)]
        if score.count(1)/len(score) < MIN_WIN:
            continue
        passing.append(dict(d, elo=round(float(ratings[index[identity(d)]]),2),
                            wins=score.count(1), draws=score.count(0), losses=score.count(-1),
                            firstWins=sum(x==1 for b,x,y in g), secondWins=sum(y==1 for b,x,y in g)))
    result = {}
    for f in FACTIONS:
        order = sorted((d for d in passing if d["faction"]==f),key=lambda d:(-d["elo"],-d["wins"],d["name"]))
        # Limit any leader to 30% even if only 20 lists qualify in that faction.
        result[f] = diverse(order,limit,MAX_SIM,6,mapping,axis_limit=axis_limit)
    return result,len(passing)


def export(season, winners, root, panel, rows, checkpoint, *, seed=344000001):
    mapping = season.mapping
    named = []
    audit = []
    scores = {identity(d):g for d,g in rows}
    for f in FACTIONS:
        decks = winners[f]
        if not 20<=len(decks)<=30:
            raise ValueError(f"Not enough qualified {f} decks")
        sims = [similarity(a,b) for a,b in itertools.combinations(decks,2)]
        if max(sims) > MAX_SIM or max(Counter(d["leader"] for d in decks).values()) > .3*len(decks):
            raise ValueError(f"Collapsed faction {f}")
        for rank,d in enumerate(decks,1):
            key = identity(d)
            counts = Counter(d["deck"])
            main = sorted(counts,key=lambda k:(-counts[k], mapping[k]["group"]!="Gold", k))
            title = " · ".join(mapping[k]["name"] for k in main[:2])
            leader = mapping[d["leader"]]["name"]
            item = dict(name=f"{leader} {rank:02d} · {title}", faction=f, leader=d["leader"],
                        deck=d["deck"], style=title, operator=d["operator"], rank=rank,
                        rating={k:d[k] for k in ("elo","wins","draws","losses","firstWins","secondWins")})
            named.append(item)
            audit.append(dict(name=item["name"],leader=d["leader"],deck=d["deck"],results=scores[key]))
    root.mkdir(parents=True, exist_ok=True)
    output = root/"ai-deck-pool.json"
    validate(output,named)
    # Freeze names, rankings, deck order and the model before even opening the holdout.
    # Keep aggregate ratings for every competitor but only the selected deck lists.
    # Anonymous row identities suffice to reproduce the centered BT fit.
    index = {identity(d):i for i,d in enumerate(panel)}
    for d,_ in rows:
        index.setdefault(identity(d),len(index))
    for rec in audit:
        rec["index"] = index[identity(rec)]
    scores = [[index[identity(d)],g] for d,g in rows]
    write(root/"qualification.json",dict(panel=panel,records=audit,minimumWin=MIN_WIN,
          maximumSimilarity=MAX_SIM,candidates=len(rows),seed=seed,model=sha(checkpoint),pool=sha(output),
          scores=scores, winner=sha(season.root.parent/"selection/winner.json"),
          chain=sha(season.root.parent/"chain.json")))


def qualify(work, save, output, checkpoint):
    season = Season(work/"gate", checkpoint, 4)
    panel = exemplars(work)
    order = final_order(work)
    rows = []
    remaining = {f:[d for d in order if d["faction"]==f] for f in FACTIONS}
    need = set(FACTIONS)
    batch = 0
    while need:
        pending = []
        for f in FACTIONS:
            if f not in need:
                continue
            size = 48 if batch==0 else 22
            pending += remaining[f][:size]
            remaining[f]=remaining[f][size:]
        if not pending:
            raise ValueError(f"No qualifiers remain for {sorted(need)}. Keep the original floors.")
        for offset in range(0,len(pending),60):
            rows += certify(season,panel,pending[offset:offset+60],batch)
            batch += 1
        winners,passed = admitted(panel,rows,season.mapping)
        print("Qualified",len(rows),passed,{f:len(v) for f,v in winners.items()},flush=True)
        need = {f for f in FACTIONS if len(winners[f])<20}
    export(season,winners,output,panel,rows,checkpoint)
    print("Frozen",checkpoint,sha(output/"ai-deck-pool.json"),flush=True)


if __name__=="__main__":
    parser = argparse.ArgumentParser()
    for arg in ("work","save","output"):
        parser.add_argument(arg,type=Path)
    args = parser.parse_args()
    chosen = choose_actor(args.work,args.save)
    qualify(args.work,args.save,args.output,chosen)
