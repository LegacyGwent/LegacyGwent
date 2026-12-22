"""Standard-only quality diversity. Fitness comes exclusively from paired neural BO3s."""
from collections import Counter
import argparse
import itertools
import json
import math
from pathlib import Path
import random
import subprocess

import numpy as np

from league import COLLECTOR, PROTOTYPES, FastRank, V250, actor, paired, read, sha, verify_pairs, write

FACTIONS = sorted({d["faction"] for d in read(PROTOTYPES)["decks"]})


def identity(deck):
    return deck["leader"], tuple(sorted(deck["deck"]))


def similarity(a,b):
    x,y = Counter(a["deck"]), Counter(b["deck"])
    common = (x & y).total()
    return common/(x.total()+y.total()-common)


def within(decks, repeats, rng):
    groups = [[i for i,d in enumerate(decks) if d["faction"] == f] for f in FACTIONS]
    if len(set(map(len, groups))) != 1 or len(groups) != 5:
        raise ValueError("Balanced factions required")
    schedule = []
    for a,b in itertools.combinations(groups,2):
        a,b = a.copy(),b.copy()
        rng.shuffle(a)
        rng.shuffle(b)
        for j in range(repeats):
            schedule.extend(zip(a,b[j:]+b[:j]))
    rng.shuffle(schedule)
    return schedule


def elo(n, pairs):
    """MAP Bradley-Terry with centered log-strength N(0, 1), draws worth half."""
    a,b,x,y = np.asarray(pairs, dtype=int).T
    actual = 1+(x+y)*.5
    strength = np.zeros(n)
    for _ in range(120):
        p = 1/(1+np.exp(strength[b]-strength[a]))
        residual = actual-2*p
        grad = np.bincount(a, residual, n) - np.bincount(b, residual, n) - strength
        weight = 2*p*(1-p)
        diag = 1 + np.bincount(a, weight, n) + np.bincount(b, weight, n)
        if np.abs(grad).max() < 1.e-6:
            break
        strength += .6 * grad/diag
    return 1500+400/math.log(10)*strength


class Season:
    def __init__(self, root, checkpoint, stage, *, season_seed=None, fast=None):
        self.root = root
        root.mkdir(parents=True, exist_ok=True)
        self.stage = stage
        self.checkpoint = sha(checkpoint)
        if season_seed is None and stage == 1 and self.checkpoint != V250:
            raise ValueError("First season must start from Stage 1.5")
        self.seed = season_seed if season_seed is not None else 340000001 + stage*1000000
        self.rng = random.Random(self.seed)
        subprocess.run(["dotnet", COLLECTOR, "catalog", root/"catalog.json"], check=True)
        catalog = read(root/"catalog.json")
        self.cards = catalog["cards"]
        self.mapping = {c["id"]:c for c in self.cards}
        self.net = actor(checkpoint,catalog)
        # Only provisional screens use the high-throughput graph. The final
        # qualification and A/B/C use the identical deterministic greedy buckets.
        if fast is None:
            fast = stage != 4
        self.fast = FastRank() if fast else None

    def score(self, label, decks, schedule):
        cache = self.root/(label+".json")
        import os
        plan = dict(sha256=self.checkpoint, seed=self.seed, decks=decks, schedule=schedule)
        if os.environ.get("GWENT_V2_ADAPTER") == "1":
            plan["policy"] = "v2-match-point"
        if not cache.exists():
            pairs, matches, elapsed = paired(self.root/"tables", decks, schedule, self.net, self.seed, fast=self.fast)
            plan.update(pairs=pairs, seconds=elapsed, decisions=sum(m["step"] for m in matches),
                        shortfalls=sum(len(m["shortfalls"]) for m in matches))
            write(cache, plan)
        else:
            data = read(cache)
            if data.get("policy") != plan.get("policy") or any(
                    data.get(k) != json.loads(json.dumps(v)) for k,v in plan.items()):
                raise ValueError(f"Stale season data {cache}")
            plan = data
        verify_pairs(schedule,plan["pairs"])
        self.seed += len(schedule)
        print(label, len(decks), 2*len(schedule), "games", round(plan["seconds"],2), "seconds", flush=True)
        return plan["pairs"]

    def initial(self):
        seedfile = self.root/"initial.json"
        subprocess.run(["dotnet", COLLECTOR,"generate",seedfile,"390",str(self.seed)],check=True)
        decks = read(PROTOTYPES)["decks"] + read(seedfile)["decks"]
        leaders = {c["id"] for c in self.cards if c["group"] == "Leader"}
        if leaders != {d["leader"] for d in decks} or len(decks) != 420:
            raise ValueError("Missing initial leader or deck")
        return decks, self.score("initial-screen", decks, within(decks,2,self.rng))


    def proposals(self, decks, pairs, count):
        from qd_planner import rank_proposals
        from qd_variation import variations
        quality = elo(len(decks),pairs)
        batch = []
        source = {identity(d) for d in decks}
        for f in FACTIONS:
            order = [decks[i] for i in np.argsort(-quality) if decks[i]["faction"] == f]
            # The first screen sees independent coverage draws. Later populations contain
            # siblings, so apply niche limits before sampling parents as well as after mutation.
            parents = order[:32] if self.stage==1 else diverse(order,40,.45,10,self.mapping)
            if len(parents)<20:
                raise ValueError("Too few independent parents")
            proposal_count = 1700 if self.stage==1 else 4000
            for d in variations(parents, self.cards, proposal_count, self.rng.randrange(2**31)):
                key = identity(d)
                if key not in source:
                    d["style"] = d["operator"]
                    batch.append(d)
                    source.add(key)
        # No unverified proposal enters the planner, the evaluator or the archive.
        validate(self.root/"tables"/"proposals.json", batch)
        predicted = rank_proposals(decks,pairs,batch,self.seed,ruleset={"standard":1})
        ranked = [batch[i] for i in np.argsort(-np.asarray(predicted))]
        selected = []
        for f in FACTIONS:
            candidates = [d for d in ranked if d["faction"] == f]
            # Reserve breadth while allowing nearby mutants to challenge old incumbents.
            chosen = diverse(candidates, count, .51, math.ceil(.27*count), self.mapping)
            if len(chosen) < count:
                raise ValueError(f"Insufficient diverse proposals in {f} ({len(chosen)})")
            selected.extend(chosen)
        return selected

    def evolve(self, previous=None):
        if previous is None:
            candidates, data = self.initial()
            quality = elo(len(candidates), data)
            keep = [candidates[i] for f in FACTIONS for i in
                    [i for i in np.argsort(-quality) if candidates[i]["faction"] == f][:40]]
        else:
            prev = read(previous/"field.json")
            candidates, data = prev["decks"],prev["pairs"]
            scores = elo(len(candidates),data)
            keep = []
            for f in FACTIONS:
                ranked = [candidates[i] for i in np.argsort(-scores) if candidates[i]["faction"] == f]
                chosen = diverse(ranked,40,.48,12,self.mapping)
                if len(chosen) != 40:
                    raise ValueError(f"Insufficient survivors in {f}")
                keep.extend(chosen)
        # Increase breadth as the field becomes stronger and proposal families overlap.
        fresh = self.proposals(candidates,data,{1:120, 2:180, 3:210}[self.stage])
        decks = keep + fresh
        start = self.score("screen", decks, within(decks, 2, self.rng))
        preliminary = elo(len(decks),start)
        quota = {1:72, 2:96, 3:108}[self.stage]
        shortlist = []
        for f in FACTIONS:
            order = [decks[i] for i in np.argsort(-preliminary) if decks[i]["faction"] == f]
            shortlist += diverse(order,quota,.48,int(.30*quota),self.mapping)
        if len(shortlist) != 5*quota:
            raise ValueError("Insufficient finalists")
        remap = {d["name"]:i for i,d in enumerate(decks)}
        indices = [remap[d["name"]] for d in shortlist]
        extra = self.score("refine",shortlist,within(shortlist,4,self.rng))
        data = start + [(indices[i],indices[j],x,y) for i,j,x,y in extra]
        ratings = elo(len(decks),data)
        write(self.root/"field.json",dict(decks=decks, pairs=data, shortlist=indices))
        pool = []
        for f in FACTIONS:
            order = [decks[i] for i in sorted(indices,key=lambda i:-ratings[i]) if decks[i]["faction"]==f]
            chosen = diverse(order,25,.45,7,self.mapping)
            if len(chosen) != 25:
                raise ValueError(f"Training archive exhausted in {f}")
            for d in chosen:
                d["screenElo"] = round(ratings[remap[d["name"]]],2)
            pool.extend(chosen)
        # A compact certificate binds training to this model's measured shortlist.
        validate(self.root/"elite.json",pool)
        write(self.root/"certificate.json", dict(model=self.checkpoint, stage=self.stage,
              pool=sha(self.root/"elite.json"), field=sha(self.root/"field.json"),
              leaders=len({d["leader"] for d in pool}),
              cards=len({c for d in pool for c in d["deck"]}),
              operators=dict(Counter(d.get("operator","seed") for d in pool))))
        print("Training archive", Counter(d.get("operator","seed") for d in pool),flush=True)


def validate(path, decks):
    path.parent.mkdir(parents=True, exist_ok=True)
    write(path,dict(ruleset="standard",decks=decks))
    subprocess.run(["dotnet",COLLECTOR,"validate-pool",path],check=True)


def core(d, mapping):
    # Use repeated bronze packages, with gold identities as a fallback on singleton lists.
    repeats = tuple(sorted(k for k,n in Counter(d["deck"]).items() if n>=2))
    return repeats or tuple(sorted(k for k in d["deck"] if mapping[k]["group"]=="Gold"))


def diverse(order, count, threshold, cap, mapping, *, axis_limit=None):
    # Apply caps to actual multi-card mechanisms, never to mutation labels
    # or generic one-card interaction tags such as removal and reset.
    if axis_limit is not None:
        from interaction import InteractionCatalog
        effects = InteractionCatalog(list(mapping.values()))
        axes = Counter()
    chosen, bags, leaders, cells = [], [], Counter(), Counter()
    for d in order:
        leader = d["leader"]
        if leaders[leader] >= cap:
            continue
        if axis_limit is not None:
            packages = effects.axes(d)
            if any(axes[k] >= axis_limit for k in packages):
                continue
        axis = (leader,core(d,mapping))
        if cells[axis] >= 2:
            continue
        bag = Counter(d["deck"])
        for prev, other in zip(chosen,bags):
            shared = sum(min(n,other[c]) for c,n in bag.items() if c in other)
            union = len(d["deck"])+len(prev["deck"])-shared
            if shared > threshold*union or (leader == prev["leader"] and shared+1 > threshold*(union+1)):
                break
        else:
            chosen.append(d)
            bags.append(bag)
            leaders[leader] += 1
            cells[axis] += 1
            if axis_limit is not None:
                axes.update(packages)
            if len(chosen)==count:
                break
    return chosen


if __name__=="__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("stage",type=int,choices=(1,2,3))
    parser.add_argument("checkpoint",type=Path)
    parser.add_argument("work",type=Path)
    args = parser.parse_args()
    s = Season(args.work/f"s{args.stage}",args.checkpoint,args.stage)
    s.evolve(args.work/f"s{args.stage-1}" if args.stage>1 else None)
