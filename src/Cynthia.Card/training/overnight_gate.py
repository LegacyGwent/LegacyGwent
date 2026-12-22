"""Select the overnight champion and certify individual decks using internal evidence only."""
import argparse
import itertools
import math
import os
from pathlib import Path
import statistics
import uuid

from league import verify_freeze, COLLECTOR, PROTOTYPES, actor, nonterminating, paired, read, sha, verify_pairs, write
from joint_cycle import check_pool
from overnight_qd import V1, POOL, by_faction, unique
from qd import FACTIONS, Season, diverse, elo, identity
from qd_benchmark import frozen, audit_pool
from qd_final import admitted, certify, export

GATE_SEED = 645000001


def verify_chain(work, save, base):
    chain = read(work/"chain.json")
    if (read(work/"completed.json")["sha256"] != sha(work/"chain.json") or
            not chain or sha(base) != POOL):
        raise ValueError("Incomplete overnight run")
    config = read(work/"schedule.json")["config"]
    block = config["block"]
    from overnight import pending_handoff
    if pending_handoff(work):
        raise ValueError("Await extension handoff before assessment")
    if (work/"base-completed.json").exists():
        ext = read(work/"extension.json")
        base_seal = read(work/"base-completed.json")
        import hashlib, json
        prefix = json.dumps(chain[:config["blocks"]],ensure_ascii=False,separators=(",",":")).encode()
        if (ext["schedule"] != sha(work/"schedule.json") or
                hashlib.sha256(prefix).hexdigest() != base_seal["sha256"] or
                not config["blocks"] <= len(chain) <= ext["blocks"]):
            raise ValueError("Wrong original sealed prefix or extension")
    elif len(chain) > config["blocks"]:
        raise ValueError("Unbound extension")
    change = read(work/"refinement.json") if (work/"refinement.json").exists() else None
    previous = V1
    for stage, row in enumerate(chain, 1):
        folder = work/f"s{stage}"
        path = save/row["file"]
        train = work/f"train{stage}"
        report = read(train/"audit.json")
        cfg = read(train/"config.json")["config"]
        if stage > config["blocks"] and cfg["anneal_waves"] != config["blocks"]*block:
            raise ValueError("Changed annealing horizon in the extension")
        if change and (stage-1)*block >= change["after"]:
            if (cfg["refine_after"],cfg["refined_sha256"]) != (change["after"],change["collector"]):
                raise ValueError("Wrong refinement recipe")
        elif cfg.get("refine_after") is not None:
            raise ValueError("Unscheduled refinement")
        if any(sha(train/name) != digest for name, digest in row.get("evidence", {}).items()):
            raise ValueError("Training audit changed after its block")
        if (stage != row["stage"] or row["model"] != previous or
                row["elite"] != check_pool(folder, stage, previous) or
                row["history"] != sha(folder/"history.json") or
                row["result"] != sha(path) or report["counts"]["games"] != block*1000 or
                report["milestones"][path.name]["sha256"] != row["result"] or
                report["counts"]["dropped"] or report["max_lag"]):
            raise ValueError(f"Invalid provenance at block {stage}")
        previous = row["result"]
    return chain


def select(work, save, base, chain, catalog, *, replay=False):
    root = work/("selection-replay" if replay else "selection")
    collector = sha(COLLECTOR)
    flags = dict(GWENT_V2_ADAPTER="1",GWENT_V1_RIVAL="0",DOTNET_TieredPGO="0")
    env = dict(os.environ,**flags)
    root.mkdir(exist_ok=True)
    paths = [save/r["file"] for r in chain]
    actors = [actor(path, catalog) for path in paths]
    hashes = [row["result"] for row in chain]
    points = [[0., 0., 0.] for _ in paths]
    results = []
    for index,(label, source, repeats) in enumerate([
        ("original", PROTOTYPES, 4), ("v1", base, 1), ("elite", work/f"s{len(chain)}/elite.json", 1)
    ]):
        decks = read(source)["decks"]
        schedule = [(k,k) for _ in range(repeats) for k in range(len(decks))]
        # A deterministic generation loop is an unscorable fixture. Discard
        # that panel for *all* actors and use the next fixed seed block.
        for attempt in range(4):
            seed = 641000001 + index*1000000 + attempt*10000
            name = label if not attempt else f"{label}-reserve{attempt}"
            evidence = root/f"{name}-void.json"
            common = dict(pool=sha(source),seed=seed,collector=collector,flags=flags,mode="benchmark")
            if evidence.exists():
                event = read(evidence)
                a,b = event["actors"]
                tables = root/event["tables"]
                if (tables.resolve().parent != root.resolve() or not 0 <= a < b < len(paths)
                        or any(event.get(k) != value for k,value in common.items())
                        or event["models"] != [hashes[a],hashes[b]]
                        or event["logs"] != {p.name:sha(p) for p in tables.glob("failure-*.json")}
                        or not event["failed"] or event["failed"] != nonterminating(tables,seed,len(schedule))):
                    raise ValueError("Changed reserve evidence")
                continue
            panel = []
            for i,j in itertools.combinations(range(len(paths)), 2):
                cache = root/f"{name}-{i}-{j}.json"
                contract = dict(**common,models=[hashes[i],hashes[j]])
                if not cache.exists():
                    tables = root/f"tables-{name}-{i}-{j}-{uuid.uuid4().hex}"
                    try:
                        pairs, matches, seconds = paired(tables, decks, schedule, actors[i], seed,
                                                         mode="benchmark", rival=actors[j], env=env)
                    except (OSError, EOFError, RuntimeError):
                        loops = nonterminating(tables,seed,len(schedule))
                        if not loops:
                            raise
                        write(evidence,dict(**contract,failed=loops,actors=[i,j],tables=tables.name,
                            logs={p.name:sha(p) for p in tables.glob("failure-*.json")}))
                        print("Voided nonterminating panel",name,seed,flush=True)
                        break
                    guards = [sum(m["diagnostics"]["guarded"][s] for m in matches) for s in range(2)]
                    if any(any(m["diagnostics"]["unsafePass"]) for m in matches):
                        raise ValueError("Missing symmetric match-point treatment")
                    write(cache, dict(**contract, outcomes=pairs, guards=guards, seconds=seconds))
                    for key in ("pool.json","pairs.json","wave.json","metrics.jsonl"):
                        (tables/key).unlink(missing_ok=True)
                    if not any(tables.iterdir()):
                        tables.rmdir()
                data = read(cache)
                if any(data[k] != value for k,value in contract.items()):
                    raise ValueError("Stale internal tournament")
                if len(data.get("guards",[])) != 2 or min(data["guards"]) < 0:
                    raise ValueError("Missing per-seat guard diagnostics")
                verify_pairs(schedule, data["outcomes"])
                scores = [x for row in data["outcomes"] for x in row[2:]]
                panel.append(dict(pool=label, i=i, j=j, seed=seed, n=len(scores), wins=scores.count(1),
                                  draws=scores.count(0), losses=scores.count(-1), seconds=data["seconds"]))
            else:
                for row in panel:
                    p = (row["wins"]+.5*row["draws"])/row["n"]
                    points[row["i"]][index] += p/(len(paths)-1)
                    points[row["j"]][index] += (1-p)/(len(paths)-1)
                results.extend(panel)
                break
        else:
            raise RuntimeError("Internal seed reserve exhausted")
        print("Played", label, len(results), "fixtures in total", flush=True)
    if sha(COLLECTOR) != collector:
        raise ValueError("Collector changed during selection")
    winner = max(range(len(paths)), key=lambda k:(statistics.mean(points[k]), k))
    write(root/"winner.json", dict(checkpoints=[p.name for p in paths], sha256=hashes,
          points=points, results=results, selected=paths[winner].name))
    print("Selected", paths[winner].name, points, flush=True)
    return paths[winner]


def challengers(work, stages, mapping):
    # Requalify candidates from every generation. A repeated identity gets
    # its latest evidence only. Never carry forward a previous qualification.
    last = {}
    for i in range(1, stages+1):
        field = read(work/f"s{i}/field.json")
        decks = field["decks"]
        quality = elo(len(decks), field["pairs"])
        for j in field["shortlist"]:
            d = decks[j]
            if "operator" in d:
                last[identity(d)] = (quality[j] + i*10, d)
    order = [d for _,d in sorted(last.values(), key=lambda t: -t[0])]
    result = {}
    for f in FACTIONS:
        group = by_faction(order, f)
        # Seed the queue with a spread of competitive archetypes. Still allow
        # nearby challengers to win their place on measured strength.
        breadth = diverse(group, 72, .45, 18, mapping)
        head = group[:36 if f != "Monsters" else 54]
        result[f] = list(unique(head + breadth + group))
    return result


def qualify(work, output, checkpoint, stage, base):
    season = Season(work/"gate", checkpoint, stage, season_seed=GATE_SEED, fast=False)
    elite = read(work/f"s{stage}/elite.json")["decks"]
    panel = read(PROTOTYPES)["decks"].copy()
    for source, quota in ((read(base)["decks"], 6), (elite, 8)):
        for f in FACTIONS:
            keys = set(map(identity, panel))
            options = [d for d in by_faction(source, f) if identity(d) not in keys]
            if len(options) < quota:
                raise ValueError("Too few distinct internal references")
            panel.extend(options[math.floor((i+.5)*len(options)/quota)] for i in range(quota))
    if len(set(map(identity,panel))) != 100:
        raise ValueError("Bad reference panel")
    queues = challengers(work, stage, season.mapping)
    rows = []
    need = list(FACTIONS)
    batch = 0
    while need:
        pending = []
        for f in need:
            n = (120 if f == "Monsters" else 96) if not batch else 32
            if not queues[f] or batch > 40:
                raise ValueError(f"Not enough strong independent {f} decks")
            pending.extend(queues[f][:n])
            queues[f] = queues[f][n:]
        for offset in range(0, len(pending), 80):
            rows.extend(certify(season, panel, pending[offset:offset+80], batch))
            batch += 1
        winners, passed = admitted(panel, rows, season.mapping, limit=25, axis_limit=5)
        sizes = {f:len(group) for f,group in winners.items()}
        print("Qualification", len(rows), passed, sizes, flush=True)
        need = [f for f in FACTIONS if sizes[f] < 21]
    export(season, winners, output, panel, rows, checkpoint, seed=GATE_SEED)


def main(work, save, pool, base):
    os.environ.update(DOTNET_TieredPGO="0", GWENT_V2_ADAPTER="1")
    if (work/"frozen.json").exists():
        raise ValueError("A frozen result is immutable")
    chain = verify_chain(work, save, base)
    stage = len(chain)
    catalog = read(work/f"s{stage}/catalog.json")
    winner = select(work, save, base, chain, catalog)
    qualify(work, pool, winner, stage, base)
    chosen, decks = frozen(pool, save, work)
    from interaction import InteractionCatalog
    from collections import Counter
    interactions = InteractionCatalog(catalog["cards"])
    axes = Counter((d["faction"], k) for d in decks for k in interactions.axes(d))
    if max(axes.values(),default=0)>5:
        raise ValueError("Qualified deck axis cap exceeded")
    if chosen != winner or not all(21 <= len(by_faction(decks,f)) <= 25 for f in FACTIONS):
        raise ValueError("Invalid locked candidate")
    from interaction import audit
    write(pool/"interactions.json", dict(v1=audit(read(base)["decks"],catalog["cards"]),
          v2=audit(decks,catalog["cards"])))
    write(pool/"diversity.json", audit_pool(pool,decks))
    write(work/"frozen.json", dict(model=sha(winner), file=winner.name, pool=sha(pool/"ai-deck-pool.json"),
          chain=sha(work/"chain.json"), certificate=sha(pool/"qualification.json"), selection=sha(work/"selection/winner.json")))
    print("FROZEN", read(work/"frozen.json"), flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    for arg in ("work","save","pool","base"):
        parser.add_argument(arg, type=Path)
    parser.add_argument("--replay-selection",action="store_true")
    args = parser.parse_args()
    if args.replay_selection:
        chain = verify_chain(args.work,args.save,args.base)
        lock = verify_freeze(args.work,args.save,args.pool)
        original = read(args.work/"selection/winner.json")
        select(args.work,args.save,args.base,chain,read(args.work/f"s{len(chain)}/catalog.json"),replay=True)
        root = args.work/"selection-replay"
        repeat = read(root/"winner.json")
        def outcomes(w):
            return [{k:v for k,v in row.items() if k!="seconds"} for row in w["results"]]
        checked = 0
        guards = [0,0]
        for row in repeat["results"]:
            pos = ("original","v1","elite").index(row["pool"])
            attempt = (row["seed"]-641000001-pos*1000000)//10000
            stem = row["pool"]+(f"-reserve{attempt}" if attempt else "")
            filename = f"{stem}-{row['i']}-{row['j']}.json"
            current = read(root/filename)
            previous = read(args.work/"selection"/filename)
            if current["outcomes"]!=previous["outcomes"] or current["models"]!=previous["models"]:
                raise ValueError("Different action outcomes during selection replay")
            checked += 2*len(current["outcomes"])
            for s in (0,1):
                guards[s]+=current["guards"][s]
        if outcomes(original)!=outcomes(repeat) or original["selected"]!=repeat["selected"]:
            raise ValueError("Selection replay mismatch")
        verify_freeze(args.work,args.save,args.pool,lock)
        write(root/"verified.json",dict(games=checked,guards=guards,selected=repeat["selected"],
              collector=sha(COLLECTOR),source=sha(args.work/"selection/winner.json"),matched=True))
    else:
        del args.replay_selection
        main(**vars(args))
