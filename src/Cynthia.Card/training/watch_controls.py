"""One-shot internal diagnostics for a sealed observer point. No external data or feedback."""
from watch_overnight import low_priority, load, play
import argparse
import os
from pathlib import Path
import tempfile

from league import sha, write, read
from overnight_benchmark import full_cross
from overnight_qd import V1, POOL
from qd_benchmark import summary


def main(work, save, assets, scratch, output, dll, stage):
    low_priority()
    row = read(work/"chain.json")[stage-1]
    snap = save/row["file"]
    elite = work/f"s{stage}/elite.json"
    old = assets/"deck-pools/Stage2/ai-deck-pool.json"
    actor = assets/"nn-checkpoints/Stage2/games-360000.pt"
    if (sha(snap),sha(elite),sha(old),sha(actor)) != (row["result"],row["elite"],POOL,V1):
        raise ValueError("Unsealed internal comparison")
    current, step, signature, pools = load(snap)
    baseline, _, schema, _ = load(actor)
    if schema!=signature or pools[stage]!=sha(elite):
        raise ValueError("Different policy schema or pool")
    own, rival = read(elite)["decks"],read(old)["decks"]
    decks, all_pairs = full_cross(own,rival)
    pairs = [all_pairs[((73*j)%len(own))*len(rival)+j%len(rival)] for j in range(210)]
    result = dict(snapshot=sha(snap),elite=sha(elite),step=step)
    for name,mode,fixture in [("construction","league",pairs),("fixed","benchmark",pairs),
                              ("bare","benchmark",None)]:
        with tempfile.TemporaryDirectory(dir=scratch,prefix="control-") as tmp:
            folder = Path(tmp)
            cross = folder/"cross.json"
            write(cross,dict(ruleset="standard",decks=decks))
            os.environ["GWENT_V2_ADAPTER"] = "1" if fixture else "0"
            games = play(folder/name,dll,mode,[current,baseline],cross if fixture else old,old,pairs=fixture)
            if not fixture and any(m.get("diagnostics") for m in games):
                raise ValueError("Guarded raw comparison")
            result[name] = summary(games)
            print(name,result[name]["all"]["total"],result[name]["interval"],flush=True)
            write(output/f"control-{step}.json",result)


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    for key in ("work","save","assets","scratch","output","dll"):
        p.add_argument(key,type=Path)
    p.add_argument("stage",type=int)
    main(**vars(p.parse_args()))
