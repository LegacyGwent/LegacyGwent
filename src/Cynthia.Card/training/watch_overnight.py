"""Read-only, low-priority CPU observer. Its outputs never feed the training coordinator."""
import os
os.environ.update(CUDA_VISIBLE_DEVICES="-1", DOTNET_TieredPGO="0", DOTNET_PROCESSOR_COUNT="2",
                  OMP_NUM_THREADS="4", MKL_NUM_THREADS="4", OPENBLAS_NUM_THREADS="1",
                  GWENT_V2_ADAPTER="1", GWENT_V1_RIVAL="1", PYTHONDONTWRITEBYTECODE="1")

import argparse
import csv
import ctypes
from collections import Counter
from datetime import datetime
import json
import mmap
from pathlib import Path
import shutil
import subprocess
import tempfile
import threading
import time
import traceback
import uuid

import numpy as np
import torch

from interaction import audit
from league import PROTOTYPES, read, sha, write
from overnight_metrics import describe
from overnight_qd import V1, POOL
from runner import HEADER, SLOT, EntityNet, arrays, connect, receive


def low_priority():
    api = ctypes.windll.kernel32
    proc = ctypes.c_void_p(-1)
    system, allowed = ctypes.c_size_t(), ctypes.c_size_t()
    if not api.GetProcessAffinityMask(proc, ctypes.byref(allowed), ctypes.byref(system)):
        raise OSError("Cannot read observer affinity")
    cores = [1<<i for i in range(64) if allowed.value & (1<<i)]
    if (not api.SetPriorityClass(proc, 0x40) or
            not api.SetProcessAffinityMask(proc, ctypes.c_size_t(sum(cores[-6:])))):
        raise OSError("Cannot restrict observer CPU")
    torch.set_num_threads(4)
    torch.set_num_interop_threads(1)
    print("CPU-only observer", cores[-6:], flush=True)


def load(path):
    ck = torch.load(path, map_location="cpu", weights_only=True)
    model = EntityNet(len(ck["signature"]["ids"])+1).eval().requires_grad_(False)
    model.load_state_dict(ck["state"])
    return model, ck["step"], ck["signature"], ck.get("pools", {})


@torch.inference_mode()
def respond(buf, header, models):
    _, _, slot, _, n,e,a,version = header
    meta,x,y,reply = arrays(buf,slot,n,e,a)
    if version or np.any(meta[:,5] != version) or not np.isin(meta[:,4], (0,1)).all():
        raise ValueError("Unexpected observer version or policy")
    reply[:,:6] = meta[:,:6]
    for policy in (0,1):
        ids = np.flatnonzero(meta[:,4] == policy)
        if len(ids):
            # Group only by model. No sampling, optimizer, CUDA or GPU monitor.
            lp, value = models[policy](torch.from_numpy(x[ids]),torch.from_numpy(y[ids]))
            choice = lp.argmax(-1)
            reply[ids,6] = choice.numpy()
            reply.view("<f4")[ids,7] = lp.gather(1,choice[:,None]).flatten().numpy()
            reply.view("<f4")[ids,8] = value.numpy()
    reply[:,9] = 0


def play(folder, dll, mode, models, pool, base, *, pairs=None):
    folder.mkdir()
    if pairs is None:
        trials, seed = {"watch-kit":(420,851000001),"benchmark":(210,852000001),"mirror":(300,821000001)}[mode]
    else:
        if mode not in ("league","benchmark") or len(pairs)!=210:
            raise ValueError("Wrong cross-pool control")
        trials, seed = 420,851000001
    shutil.copyfile(pool,folder/"pool.json")
    env = os.environ.copy()
    if mode=="watch-kit":
        shutil.copyfile(base,folder/"reference.json")
    if pairs is not None:
        write(folder/"pairs.json", pairs)
    elif mode=="benchmark":
        write(folder/"pairs.json", [[j,j] for j in range(105)])
    if mode=="mirror":
        from arena_exam import SNAPSHOT
        env["GWENT_ARENA_SNAPSHOT"] = str(SNAPSHOT)
    tag = "lg-v2-watch-"+uuid.uuid4().hex
    proc = subprocess.Popen(["dotnet",dll,mode,tag,folder,"1",str(trials),"48","128","2",str(seed)],
                            env=env,creationflags=subprocess.IDLE_PRIORITY_CLASS)
    watchdog = threading.Timer(900, lambda: proc.kill() if proc.poll() is None else None)
    watchdog.start()
    try:
        with connect(tag,proc) as pipe, mmap.mmap(-1,2*SLOT,tagname=tag) as buf:
            seq = 0
            while True:
                msg = receive(pipe)
                header = HEADER.unpack(msg)
                magic, schema, slot, order, n,e,a,version = header
                if (magic,schema,version) != (0x47575431,1,0):
                    raise ValueError("Wrong observer protocol")
                if slot == -1:
                    if (order,n,e,a) != (0,trials,0,0):
                        raise ValueError("Wrong observer barrier")
                else:
                    seq += 1
                    if order != seq:
                        raise ValueError("Wrong observer sequence")
                    respond(buf,header,models)
                if pipe.write(msg) != len(msg):
                    raise IOError("Observer pipe closed")
                if slot == -1:
                    break
        if proc.wait(30):
            raise RuntimeError("Observer table aborted")
    finally:
        watchdog.cancel()
        if proc.poll() is None:
            proc.terminate()
            proc.wait(30)
    games = read(folder/"wave.json")["matches"]
    if len(games)!=trials:
        raise ValueError("Incomplete observation")
    own, old = read(pool)["decks"], read(base)["decks"]
    for i,m in enumerate(games):
        if (m["mode"],m["id"],m["seed"]) != (mode,i,seed+i//2) or m["fallbacks"]:
            raise ValueError("Incorrect observer fixture")
        if mode=="watch-kit":
            s = i%2
            names = [m["deck"],m["opponent"]]
            if (names[s] != own[(i//2*73)%len(own)]["name"] or names[1-s] != old[i//2%105]["name"] or
                    m["diagnostics"]["bids"][1-s]!=1 or m["diagnostics"]["guarded"][1-s]):
                raise ValueError("Incorrect kit or v1 treatment")
        elif pairs is not None:
            left,right = pairs[i//2]
            if (m["first"]!=i%2 or (m["deck"],m["opponent"])!=(own[left]["name"],own[right]["name"])
                    or m["diagnostics"]["bids"] != [1,1] or any(m["diagnostics"]["unsafePass"][:2 if mode=="league" else 1])):
                raise ValueError("Incorrect cross-pool pairing or guard")
        elif m["first"]!=i%2 or (mode=="benchmark" and not m["deck"]==m["opponent"]==own[i//2]["name"]):
            raise ValueError("Incorrect identical deck or opening order")
    return games


def percent(num, den):
    return round(100*num/den,4) if den else None


def sample(work, tmp, snapshot, dll, base, reference, block, milestone, check_only=False):
    target = tmp/"read-only.pt"
    shutil.copyfile(snapshot,target)
    current, step, signature, pools = load(target)
    if reference[2] != signature:
        raise ValueError("Mismatched actor schema")
    stage = (step-1)//block+1
    folder = work/f"s{stage}"
    elite = folder/"elite.json"
    if pools[stage] != sha(elite) or (step!=10 and step%block != (0 if milestone else block//2)):
        raise ValueError("Stale actor or stage")
    decks = read(elite)["decks"]
    cards = read(folder/"catalog.json")["cards"]
    model = [current,reference[0]]
    combined = play(tmp/"combined",dll,"watch-kit",model,elite,base)
    same = play(tmp/"same",dll,"benchmark",model,base,base)
    if any(m["diagnostics"]["unsafePass"][0] for m in same):
        raise ValueError("Mirror guard failed")
    first = zero = early = guarded = wins = 0
    bids = []
    for i,m in enumerate(combined):
        seat = i%2
        stats = m["diagnostics"]
        wins += m["result0"]*(1-2*seat)>0
        bids.append(stats["bids"][seat])
        if not 0<=bids[-1]<=12 or stats["unsafePass"][seat]:
            raise ValueError("Bid or guard failure")
        guarded += stats["guarded"][seat]>0
        if m["first"]==seat:
            first += 1
            zero += stats["passed"][seat] and stats["cards"][seat]==0
            early += stats["passed"][seat] and stats["cards"][seat]<=1
    ext = None
    if milestone and not check_only:
        # This subprocess has no write path to training inputs or the selection archive.
        from arena_exam import HASHES, build, audit as exam
        if any(sha(p)!=h for p,h in HASHES.items()):
            raise ValueError("Unrecognized read-only holdout")
        arena = build(tmp)
        play(tmp/"holdout",arena,"mirror",model,PROTOTYPES,base)
        ext = exam(tmp/"holdout","mirror")["all"]["total"]["pct"]
        if any(sha(p)!=h for p,h in HASHES.items()):
            raise ValueError("Holdout changed")
    tech = audit(decks,cards)["categories"]
    share = lambda k: round(100*tech[k]["share"],3)
    card = lambda k: percent(sum(k in d["deck"] for d in decks),len(decks))
    summary = describe(bids)
    return dict(step=step,games=1000*step,stage=stage,milestone=milestone,
                time=datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
                full_win=percent(wins,420), mirror_win=percent(sum(m["result0"]>0 for m in same),210),
                arena_win=ext, bid_mean=round(summary["mean"],4), bid_min=min(bids), bid_max=max(bids),
                bid_boundary=round(100*summary["boundary"],4), r1_early=percent(early,first),
                r1_zero=percent(zero,first), guard_rate=percent(guarded,420), spy=share("spy_draw"),
                removal=share("tall_removal"), igni=card("12002"), muzzle=card("12036"),
                lock=share("lock"), reset=share("reset"), nova=card("12032"),
                first=first, bid_hist=summary["hist"], actor=sha(target), elite=sha(elite))


def refresh(output, rows):
    from live_dashboard import render
    if rows:
        temp = output/"progress.tmp"
        with temp.open("w",encoding="utf-8-sig",newline="") as stream:
            writer = csv.DictWriter(stream,fieldnames=list(rows[0]))
            writer.writeheader()
            writer.writerows(rows)
        temp.replace(output/"progress.csv")
    render(rows, output/"live-progress.html")


def main(work,save,assets,scratch,output,dll):
    low_priority()
    block = read(work/"schedule.json")["config"]["block"]
    base = assets/"deck-pools/Stage2/ai-deck-pool.json"
    actor = assets/"nn-checkpoints/Stage2/games-360000.pt"
    if sha(base)!=POOL or sha(actor)!=V1 or not dll.is_file():
        raise ValueError("Wrong observer dependencies")
    reference = load(actor)
    scratch.mkdir(exist_ok=True,parents=True)
    output.mkdir(exist_ok=True,parents=True)
    journal = output/"progress.jsonl"
    rows = [json.loads(line) for line in journal.read_text("utf-8").splitlines()] if journal.exists() else []
    refresh(output,rows)
    failed = Counter()
    seen = {r["step"] for r in rows}
    previous = None
    while True:
        try:
            candidates = {}
            baseline = save/"rolling.pt"
            if not rows and baseline.exists() and not (save/"observer.pt").exists():
                if torch.load(baseline,map_location="cpu",weights_only=True)["step"] == 10:
                    candidates[10] = baseline
            light = save/"observer.pt"
            if light.exists():
                key = (light.stat().st_mtime_ns,light.stat().st_size)
                if previous != key:
                    data = torch.load(light,map_location="cpu",weights_only=True)
                    step = data["step"]
                    del data
                    previous = key
                candidates[step] = light
            for path in save.glob("games-*.pt"):
                candidates[int(path.stem.split("-")[1])//1000] = path
            pending = [i for i in sorted(candidates) if i not in seen and failed[i] < 3]
            if pending:
                i = pending[0]
                try:
                    print(datetime.now(),"Observing",i,flush=True)
                    with tempfile.TemporaryDirectory(prefix=f"wave-{i}-",dir=scratch) as name:
                        row = sample(work,Path(name),candidates[i],dll,base,reference,block,i%block==0)
                    if row["step"] != i:
                        raise ValueError("Observer snapshot changed during copy")
                    with journal.open("a",encoding="utf-8") as f:
                        print(json.dumps(row,ensure_ascii=False,allow_nan=False),file=f,flush=True)
                    seen.add(i)
                    rows.append(row)
                    rows.sort(key=lambda r:r["step"])
                    refresh(output,rows)
                    print(row,flush=True)
                    continue
                except Exception:
                    failed[i] += 1
                    traceback.print_exc()
            elif (work/"completed.json").exists():
                refresh(output,rows)
                count = len(read(work/"chain.json"))
                missing = sorted(set(range(block//2,count*block+1,block//2)) - seen)
                write(output/"watch-status.json",dict(observed=sorted(seen),missing=missing,failures=failed))
                print("Observer incomplete" if missing else "Observer complete",len(rows),
                      "samples",failed,"missing",missing,flush=True)
                break
        except Exception:
            traceback.print_exc()
        time.sleep(20)


if __name__=="__main__":
    parser = argparse.ArgumentParser()
    for arg in ("work","save","assets","scratch","output","dll"):
        parser.add_argument(arg,type=Path)
    main(**vars(parser.parse_args()))
