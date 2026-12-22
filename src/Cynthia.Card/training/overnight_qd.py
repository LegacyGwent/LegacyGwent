"""Offline-only coevolution using standard card metadata and paired BO3 fitness."""
import argparse
from collections import Counter
from pathlib import Path
import os
import subprocess

from joint_cycle import check_field, check_pool
from interaction import InteractionCatalog, audit, exploration_prefix
from league import COLLECTOR, read, sha, write
from qd import FACTIONS, Season, diverse, elo, identity, similarity, validate, within
from qd_planner import rank_proposals
from qd_variation import variations

V1 = "679246854b62eec0536c06368d430f8b2b90cbf5ac3a75176b81bacf3196fa61"
POOL = "8daf3b64ca523513831fc898fd88741188d43ead2889cda06ad28f6db6e2369f"


def refined_stage(work, stage):
    if not (work/"refinement.json").exists():
        return False
    change = read(work/"refinement.json")
    schedule = work/"schedule.json"
    block = read(schedule)["config"]["block"]
    if change["schedule"] != sha(schedule) or change["after"] % block:
        raise ValueError("Incorrect refinement origin")
    return (stage-1)*block >= change["after"]


def by_faction(decks, faction):
    return [d for d in decks if d["faction"] == faction]


def unique(decks):
    seen = set()
    for d in decks:
        key = identity(d)
        if key not in seen:
            seen.add(key)
            yield d


def ranked(decks, scores):
    return sorted(decks, key=lambda d: -scores[d["name"]])


def history(work, base, stage, mapping):
    # Retain all v1 anchors. New survivors must differ from incumbent decks
    # and contribute a new niche relative to the current population.
    current = read(work/f"s{stage}/elite.json")["decks"]
    saved = []
    for i in range(stage - 1, 0, -1):
        saved.extend(read(work/f"s{i}/elite.json")["decks"])
    prior = sorted(unique(saved), key=lambda d: -d["screenElo"])
    archive = list(base)
    for f in FACTIONS:
        old = by_faction(base, f)
        now = by_faction(current, f)
        choices = [d for d in by_faction(prior, f)
                   if max(similarity(d, p) for p in old + now) <= .45]
        archive.extend(diverse(choices, 18, .45, 5, mapping))
    validate(work/f"s{stage}/history.json", archive)


class DeepSeason(Season):
    def initial(self, base):
        path = self.root/"random.json"
        subprocess.run(["dotnet", COLLECTOR, "generate", path, "400", str(self.seed)], check=True)
        extra = read(path)["decks"]
        decks = list(base)
        for f in FACTIONS:
            decks.extend(by_faction(extra, f)[:100-len(by_faction(base, f))])
        if len(decks) != 500 or {i for d in decks for i in [d["leader"], *d["deck"]]} != set(self.mapping):
            raise ValueError("The v1 + random starter population must cover every standard identity")
        validate(self.root/"starters.json", decks)
        return decks, self.score("initial-screen", decks, within(decks, 4, self.rng))

    def screen(self, source, outcomes, incumbents):
        scores = {d["name"]: r for d,r in zip(source, elo(len(source), outcomes))}
        ordered = ranked(source, scores)
        seen = set(map(identity, source))
        batch, keep = [], []
        for f in FACTIONS:
            # Include the entire last measured training elite in the challenge
            # field. Unrefined high-variance screen winners can still displace it.
            order = unique(by_faction(incumbents, f) + by_faction(ordered, f))
            parents = diverse(order, 56, .47, 15, self.mapping)
            if len(parents) < 48:
                raise ValueError(f"Too few independent parents for {f}")
            keep.extend(parents[:48])
            count = 12000 if f == "Monsters" else 8000
            for d in variations(parents, self.cards, count, self.rng.randrange(2**31), deep=True):
                key = identity(d)
                if key not in seen:
                    d["style"] = d["operator"]
                    seen.add(key)
                    batch.append(d)
        temp = self.root/"proposals.json"
        validate(temp, batch)
        temp.unlink()
        predictions = rank_proposals(source, outcomes, batch, self.seed, ruleset={"standard": 1})
        ordered = [d for _, d in sorted(zip(predictions, batch), key=lambda x: -x[0])]
        catalog = InteractionCatalog(self.cards)
        # Local challengers may be similar to a parent in the screen only.
        # Preserve the opportunity to displace it with a one-card improvement.
        for f in FACTIONS:
            field = by_faction(ordered, f)
            tech = diverse([d for d in field if d["operator"] == "single_tech"], 36, .58, 11, self.mapping)
            leaders = sorted(c["id"] for c in self.cards if c["group"] == "Leader" and c["faction"] == f)
            # Reserve the best independent proposal per leader before filling
            # local technology and general exploration seats.
            probes = []
            for leader in leaders:
                for d in field:
                    if d["leader"] == leader and all(similarity(d,p) <= .55 for p in probes):
                        probes.append(d)
                        break
            prefix = probes + tech
            if self.stage == 1:
                # The starter screen predates the incumbent archive.
                prefix = tech + [d for leader in leaders for d in [p for p in field if p["leader"] == leader][:4]]
            # Reserve at most 21 of 332 proposal seats for functional niches.
            # Within each niche the standard planner still supplies the ranking.
            exploration = exploration_prefix(field, catalog, 3)
            chosen = diverse(unique(prefix + exploration + field), 332, .55, 90, self.mapping)
            if len(chosen) != 332 or set(leaders) != {d["leader"] for d in chosen}:
                chosen = diverse(unique(prefix + field), 332, .55, 90, self.mapping)
            if len(chosen) != 332 or set(leaders) != {d["leader"] for d in chosen}:
                raise ValueError(f"Insufficient proposal coverage for {f}")
            keep.extend(chosen)
        return keep, len(batch)

    def evolve_deep(self, work, base):
        if self.stage == 1:
            source, outcomes = self.initial(base)
        else:
            prev = read(work/f"s{self.stage-1}/field.json")
            source, outcomes = prev["decks"], prev["pairs"]
        incumbents = [] if self.stage == 1 else read(work/f"s{self.stage-1}/elite.json")["decks"]
        decks, count = self.screen(source, outcomes, incumbents)
        validate(self.root/"screen-pool.json", decks)
        screen = self.score("screen", decks, within(decks, 4, self.rng))
        idx = {d["name"]: i for i,d in enumerate(decks)}
        first = elo(len(decks), screen)
        order = sorted(decks, key=lambda d: -first[idx[d["name"]]])
        finalists = []
        catalog = InteractionCatalog(self.cards)
        for f in FACTIONS:
            field = by_faction(order, f)
            # Up to 14 refine seats use the strongest measured representatives
            # of each niche among the top two thirds of the screen field.
            exploration = exploration_prefix(field, catalog, 2, rank_limit=len(field)*2//3)
            refined = diverse(unique(exploration + field), 150, .49, 43, self.mapping)
            if len(refined) != 150:
                refined = diverse(field, 150, .49, 43, self.mapping)
            finalists.extend(refined)
        if len(finalists) != 750:
            raise ValueError("Insufficient distinct finalists")
        extra = self.score("refine", finalists, within(finalists, 8, self.rng))
        ix = [idx[d["name"]] for d in finalists]
        pairs = screen + [(ix[i], ix[j], x, y) for i,j,x,y in extra]
        write(self.root/"field.json", dict(decks=decks, pairs=pairs, shortlist=ix))
        self.promote(work, base, count)

    def promote(self, work, base, count):
        # Reuse audited screen/refine fixtures at a mid-run recipe boundary.
        field = read(self.root/"field.json")
        decks = field["decks"]
        finalists = [decks[j] for j in field["shortlist"]]
        ratings = elo(len(decks), field["pairs"])
        idx = {d["name"]: i for i,d in enumerate(decks)}
        limit = 5 if refined_stage(work, self.stage) else None
        elite = []
        for f in FACTIONS:
            candidates = sorted(by_faction(finalists,f), key=lambda d: -ratings[idx[d["name"]]])
            chosen = diverse(candidates, 25, .45, 7, self.mapping, axis_limit=limit)
            if len(chosen) != 25:
                raise ValueError(f"Training archive exhausted for {f}")
            elite.extend(dict(d, screenElo=round(float(ratings[idx[d["name"]]]), 2)) for d in chosen)
        validate(self.root/"elite.json", elite)
        history(work, base, self.stage, self.mapping)
        logs = [read(self.root/(key+".json")) for key in
                (["initial-screen"] if self.stage == 1 else []) + ["screen", "refine"]]
        stats = dict(model=self.checkpoint, stage=self.stage, axisLimit=limit, pool=sha(self.root/"elite.json"),
                     field=sha(self.root/"field.json"), history=sha(self.root/"history.json"),
                     proposals=count, screen=len(decks), refine=len(finalists),
                     leaders=len({d["leader"] for d in elite}), cards=len({c for d in elite for c in d["deck"]}),
                     operators=dict(Counter(d.get("operator", "seed") for d in elite)),
                     interactions={name: audit(group, self.cards) for name, group in
                                   (("v1", base), ("screen", decks), ("refine", finalists), ("elite", elite))},
                     games=sum(2*len(r["pairs"]) for r in logs), seconds=sum(r["seconds"] for r in logs),
                     decisions=sum(r["decisions"] for r in logs), shortfalls=sum(r["shortfalls"] for r in logs))
        write(self.root/"certificate.json", stats)
        check_pool(self.root, self.stage, self.checkpoint)
        print(stats, flush=True)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("work", type=Path)
    parser.add_argument("stage", type=int, choices=range(1, 10))
    parser.add_argument("actor", type=Path)
    parser.add_argument("v1_pool", type=Path)
    args = parser.parse_args()
    os.environ.update(DOTNET_TieredPGO="0", GWENT_V2_ADAPTER="1")
    if sha(args.v1_pool) != POOL or (args.stage == 1 and sha(args.actor) != V1):
        raise ValueError("Unrecognized initial assets")
    chain = read(args.work/"chain.json") if (args.work/"chain.json").exists() else []
    if len(chain) != args.stage-1 or (chain and chain[-1]["result"] != sha(args.actor)):
        raise ValueError("Missing predecessor or already committed season")
    if (args.work/f"train{args.stage}").exists() or (args.work/"completed.json").exists():
        raise ValueError("Cannot replace a pool already used by training")
    season = DeepSeason(args.work/f"s{args.stage}", args.actor, args.stage,
                        season_seed=620000001+args.stage*1000000, fast=True)
    base = read(args.v1_pool)["decks"]
    cert = season.root/"certificate.json"
    if cert.exists() and refined_stage(args.work, args.stage):
        # A restart may find new elite/history files and the old certificate.
        # Authenticate the immutable measurements and regenerate all derivatives.
        previous = read(cert)
        if (previous["stage"], previous["model"], previous["field"]) != (
                args.stage, season.checkpoint, sha(season.root/"field.json")):
            raise ValueError("Changed measurements during promotion")
        check_field(season.root, season.checkpoint)
        season.promote(args.work, base, previous["proposals"])
    else:
        season.evolve_deep(args.work, base)


if __name__ == "__main__":
    main()
