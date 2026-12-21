"""Final frozen-model A/B/C examinations. No learning, construction or selection."""
import argparse
from pathlib import Path
import os
import shutil

from arena_exam import HASHES, SNAPSHOT, build, require, run
from league import actor, play, read, sha, write
from qd_benchmark import audit_pool, frozen, summary
from standard_evaluation import canonical_digest, split


def check_external(g, decks, entries, native):
    for m in g:
        d = decks[m["id"]//100]
        e = entries[m["id"]//2%50]
        pilot = "BoardPlayer" if e["strategy"].get("pilot")=="board" else "ArenaPlayer"
        require((m["deck"],m["opponent"],m["rank"],m["pilot"],m["fallbacks"]) ==
                (d["name"],e["name"],e["overall_rank"],pilot if native else "EntityNet",0 if native else None),
                "Deck identity, opponent or policy mismatch")
        m["ownFaction"],m["rivalFaction"] = d["faction"],e["faction"]
        m["ownRank"] = d["rank"]
    top = [m for m in g if m["ownRank"]<=5]
    require(len(top)==2500 and len(g)==len(decks)*100, "Incomplete pool")
    def columns(rows):
        return dict(total=split(rows),top10=split([x for x in rows if x["rank"]<=10]))
    factions = sorted({d["faction"] for d in decks})
    return dict(**summary(g), digest=canonical_digest(g),full=columns(g), top5=columns(top),
        own={f:columns([x for x in g if x["ownFaction"]==f]) for f in factions},
        rival={f:columns([x for x in g if x["rivalFaction"]==f]) for f in factions},
        ownTop={f:columns([x for x in top if x["ownFaction"]==f]) for f in factions},
        matrix={f:{h:split([x for x in g if x["ownFaction"]==f and x["rivalFaction"]==h])["total"]
                for h in factions} for f in factions},
        ranks=[dict(name=e["name"],rank=e["overall_rank"],faction=e["faction"],
                    full=split([x for x in g if x["rank"]==e["overall_rank"]]),
                    top5=split([x for x in top if x["rank"]==e["overall_rank"]])) for e in entries],
        fallback=sum(m["fallbacks"] or 0 for m in g))


def main(work, save, pool):
    checkpoint,decks = frozen(pool,save,work)
    audit_pool(pool,decks)
    digest = sha(checkpoint)
    require(sha(pool/"ai-deck-pool.json")==read(pool/"qualification.json")["pool"], "Pool was modified")
    require(read(work/"chain.json")[-1]["stage"]==3 and
            read(work/"selection/winner.json")["selected"]==checkpoint.name, "Incomplete training or selection")
    for p,h in HASHES.items():
        require(sha(p)==h,"Unrecognized external input")
    entries = sorted(read(SNAPSHOT)["entries"],key=lambda x:x["overall_rank"])
    root = work/"external"
    root.mkdir(exist_ok=False)
    dll = build(root)
    net = actor(checkpoint,read(work/"s3/catalog.json"))
    write(root/"manifest.json",dict(model=digest,pool=sha(pool/"ai-deck-pool.json"),binary=sha(dll),
        inputs={str(p):h for p,h in HASHES.items()},worker=sha(root/"policy/Policy.cs")))
    first = run(dll,net,"mirror",root/"mirror",False)
    repeat = run(dll,net,"mirror",root/"mirror-repeat",True)
    require(first["digest"]==repeat["digest"], "Schedule-dependent mirror result")
    for mode,seed in (("field",823000001),("construction",824000001)):
        folder = root/mode
        folder.mkdir()
        shutil.copyfile(pool/"ai-deck-pool.json",folder/"pool.json")
        # In construction the collector creates two model seats. Both use policy 0 on the same net.
        games, elapsed = play(folder,net,mode,len(decks)*100,seed,dll=dll,
                              env=dict(os.environ,GWENT_ARENA_SNAPSHOT=str(SNAPSHOT)))
        result = check_external(games,decks,entries,mode=="field")
        result.update(elapsed=elapsed,seed=seed)
        write(folder/"results.json",result)
        print(mode,result["all"]["total"],result["full"]["top10"]["total"],result["top5"]["total"]["total"],flush=True)
    for p,h in HASHES.items():
        require(sha(p)==h,"External input changed")
    require(sha(checkpoint)==digest and sha(pool/"ai-deck-pool.json")==read(root/"manifest.json")["pool"],
            "Model or pool changed")


if __name__=="__main__":
    parser = argparse.ArgumentParser()
    for arg in ("work","save","pool"):
        parser.add_argument(arg,type=Path)
    main(**vars(parser.parse_args()))
