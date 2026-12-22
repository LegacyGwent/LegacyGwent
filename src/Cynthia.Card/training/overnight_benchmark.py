"""Three mirrored ability tests and a complete paired cross-pool deck test after freeze."""
import argparse
import os
from pathlib import Path

from league import verify_freeze, PROTOTYPES, actor, nonterminating, paired, read, sha, write
from overnight_qd import V1, POOL, unique
from qd import FACTIONS, identity
from qd_benchmark import audit_pool, frozen, stratified, summary
from qd_final import prepared
from standard_evaluation import canonical_digest, fraction, split


def stats(matches):
    from overnight_metrics import policies
    result = summary(matches)
    result["tactics"] = policies(matches)
    result.update(conditional=fraction(result["extra"]["n"],result["eligible"]),
                  shortfalls=sum(len(m["shortfalls"]) for m in matches), digest=canonical_digest(matches))
    return result


def full_cross(new, old):
    decks = list(unique(new + old))
    index = {identity(d):i for i,d in enumerate(decks)}
    schedule = [(index[identity(d)], index[identity(e)]) for d in new for e in old]
    return prepared(decks), schedule


def main(work, save, pool, assets):
    os.environ.update(DOTNET_TieredPGO="0", GWENT_V2_ADAPTER="1", GWENT_V1_RIVAL="1")
    chosen, decks = frozen(pool, save, work)
    base = assets/"deck-pools/Stage2/ai-deck-pool.json"
    v1 = assets/"nn-checkpoints/Stage2/games-360000.pt"
    locked = verify_freeze(work, save, pool)
    if (sha(v1), sha(base), locked["model"], locked["pool"]) != (V1, POOL, sha(chosen), sha(pool/"ai-deck-pool.json")):
        raise ValueError("Invalid benchmark assets")
    audit_pool(pool, decks)
    stage = read(work/"chain.json")[-1]["stage"]
    catalog = read(work/f"s{stage}/catalog.json")
    learned, reference = actor(chosen, catalog), actor(v1, catalog)
    original, old = read(PROTOTYPES)["decks"], read(base)["decks"]
    results = {}
    target = work/"benchmark"

    def run(label, lists, schedule, seed, mode, rival=None):
        _, g, seconds = paired(target, lists, schedule, learned, seed, mode=mode, rival=rival)
        result = dict(**stats(g), seed=seed, seconds=seconds)
        results[label] = result
        print(label, result["all"]["total"], result["interval"], flush=True)
        return g

    for k,(label, lists) in enumerate((("original",original), ("v1",old), ("v2",decks))):
        offset = 650000001 + 1000000*k
        repeats = 36 if k == 0 else 14
        same = [(i,i) for _ in range(repeats) for i in range(len(lists))]
        void = []
        for attempt in range(4):
            import uuid
            target = work/"benchmark"/(label+"-"+uuid.uuid4().hex)
            mirror_seed = offset + attempt*10000
            try:
                g = run(label+"-mirror", lists, same, mirror_seed, "benchmark", reference)
                # Repeat each coin assignment with both guards disabled.
                os.environ["GWENT_V2_ADAPTER"] = "0"
                control = target/"bare"
                _, bare, seconds = paired(control, lists, same, learned, mirror_seed, mode="benchmark", rival=reference)
                break
            except (OSError, EOFError, RuntimeError):
                loops = nonterminating(target if os.environ["GWENT_V2_ADAPTER"]=="1" else control,mirror_seed,len(same))
                if not loops:
                    raise
                void.append(dict(seed=mirror_seed,failed=loops))
                print("Voided unscorable mirror and control",label,void[-1],flush=True)
            finally:
                os.environ["GWENT_V2_ADAPTER"] = "1"
        else:
            raise RuntimeError("Mirror reserve exhausted")
        results[label+"-mirror"]["void"] = void
        results[label+"-mirror"]["factions"] = {
            f:split([m for m in g if lists[same[m["id"]//2][0]]["faction"]==f])["total"] for f in FACTIONS}
        if any((a["id"],a["seed"],a["first"],a["deck"],a["opponent"]) !=
               (b["id"],b["seed"],b["first"],b["deck"],b["opponent"]) or b.get("diagnostics")
               for a,b in zip(g,bare,strict=True)):
            raise ValueError("Unmatched raw-policy control")
        result = summary(bare)
        results[label+"-bare"] = dict(**result, seed=mirror_seed, seconds=seconds,
            changed=sum(a["result0"] != b["result0"] for a,b in zip(g,bare,strict=True)),
            digest=canonical_digest(bare))
        print(label+"-bare", result["all"]["total"], result["interval"], flush=True)
        target = work/"benchmark"/"baselines"
        schedule = ([(i,j) for i in range(30) for j in range(30)] if k == 0 else stratified(lists, offset+900000))
        run(label+"-greedy", lists, schedule, offset+100000, "heuristic")
        run(label+"-random", lists, schedule, offset+200000, "uniform")

    lists, schedule = full_cross(decks, old)
    g = run("construction", lists, schedule, 655000001, "league")
    by_deck = []
    for i,d in enumerate(decks):
        chunk = g[i*2*len(old):(i+1)*2*len(old)]
        by_deck.append(dict(name=d["name"], **split(chunk)["total"]))
    results["construction"].update(
        factions={f:split([m for m in g if decks[m["id"]//(2*len(old))]["faction"]==f])["total"] for f in FACTIONS},
        top=split([m for m in g if decks[m["id"]//(2*len(old))]["rank"]<=5])["total"],
        decks=by_deck)
    verify_freeze(work, save, pool, locked)
    write(pool/"internal.json", results)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    for arg in ("work","save","pool","assets"):
        parser.add_argument(arg, type=Path)
    main(**vars(parser.parse_args()))
