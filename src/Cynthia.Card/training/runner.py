"""Windows collector / PyTorch process. One pipe message per batch, never per action."""
import argparse
import hashlib
import shutil
import ctypes as ct
import json
import mmap
import os
from pathlib import Path
import struct
import subprocess
import threading
import time
import uuid

import numpy as np
import torch

from model import EntityNet

DLL = Path(__file__).resolve().parents[1] / "test/Cynthia.Card.Collector/bin/Release/net10.0/Cynthia.Card.Collector.dll"
SLOT = 16 << 20
HEADER = struct.Struct("<8i")


def collector_dll():
    """Resolve the ordinary offline worker without changing the source-relative build path."""
    return Path(os.environ.get("GWENT_COLLECTOR_DLL", DLL))


class GpuMonitor:
    """Device-wide sample, including other processes. No clock or power changes."""
    def __init__(self):
        api = self.api = ct.WinDLL("nvml.dll")
        dev = self.dev = ct.c_void_p()
        if api.nvmlInit_v2() or api.nvmlDeviceGetHandleByIndex_v2(0, ct.byref(dev)):
            raise RuntimeError("NVML initialization failed")
        self.samples = []
        self.stop = threading.Event()
        self.thread = threading.Thread(target=self.record, daemon=True)
        self.thread.start()

    def record(self):
        rates = (ct.c_uint * 2)()
        while not self.stop.is_set():
            if not self.api.nvmlDeviceGetUtilizationRates(self.dev, rates):
                self.samples.append((time.perf_counter(), rates[0]))
            self.stop.wait(.2)

    def stats(self, since):
        values = [v for t, v in self.samples if t >= since]
        if not values:
            return {}
        return dict(gpu_avg=round(float(np.mean(values)), 2), gpu_median=float(np.median(values)),
                    gpu_peak=max(values), gpu_samples=len(values))

    def close(self):
        self.stop.set()
        self.thread.join()
        self.api.nvmlShutdown()


def connect(name, child):
    deadline = time.perf_counter() + 60
    while child.poll() is None and time.perf_counter() < deadline:
        try:
            return open(r"\\.\pipe" + "\\" + name, "r+b", buffering=0)
        except FileNotFoundError:
            time.sleep(.01)
    raise RuntimeError(f"Collector failed to connect, exit {child.poll()}")


def receive(pipe):
    msg = b""
    while len(msg) < HEADER.size:
        part = pipe.read(HEADER.size - len(msg))
        if not part:
            raise EOFError("Collector disconnected")
        msg += part
    return msg


def arrays(buf, slot, n, e, a):
    size = 64 + n * (72 + e * 256 + a * 32)
    if slot not in (0, 1) or not 1 <= n <= 256 or e < 1 or a < 2 or size > SLOT:
        raise ValueError("Bad batch dimensions")
    offset = SLOT * slot + 64
    meta = np.ndarray((n, 8), "<i4", buf, offset)
    x = np.ndarray((n, e, 64), "<f4", buf, offset + meta.nbytes)
    y = np.ndarray((n, a, 8), "<f4", buf, offset + meta.nbytes + x.nbytes)
    reply = np.ndarray((n, 10), "<i4", buf, SLOT * slot + size - n * 40)
    return meta, x, y, reply


@torch.inference_mode()
def predict(model, x, y, greedy=False):
    with torch.autocast("cuda", torch.bfloat16):
        lp, value = model(x, y)
    choice = (lp if greedy else lp - torch.empty_like(lp).exponential_().log()).argmax(1)
    chosen = lp.gather(1, choice[:, None]).squeeze(1)
    return torch.stack([choice.float(), chosen, value], 1)


@torch.inference_mode()
def stable_greedy(model, meta, entities, actions):
    # A BF16 tie between adjacent placements may change with unrelated tables' padding.
    # Bucket by each observation's own lengths, including the tail of the batch.
    # No deck, entity or action upper bound is assumed.
    buckets = {}
    for i, (ne, na) in enumerate(meta[:, 6:8].tolist()):
        key = (1 << (max(64, ne)-1).bit_length(), 1 << (max(32, na)-1).bit_length())
        buckets.setdefault(key, []).append(i)
    result = torch.empty(len(meta), 3, device=entities.device)
    tile = 64
    for (e, a), indices in buckets.items():
        for start in range(0, len(indices), tile):
            ids = indices[start:start+tile]
            selected = torch.tensor(ids + [ids[-1]] * (tile - len(ids)), device=entities.device)
            def fit(tensor, width):
                rows = tensor[:, :width].index_select(0, selected)
                return torch.nn.functional.pad(rows, (0, 0, 0, width - rows.shape[1]))
            pred = predict(model, fit(entities, e), fit(actions, a), greedy=True)
            result.index_copy_(0, selected[:len(ids)], pred[:len(ids)])
    return result


def process_batch(buf, header, model, learner, greedy, rival, *, evaluator=stable_greedy):
    _, _, slot, _, n, e, a, wave = header
    meta, x, y, reply = arrays(buf, slot, n, e, a)
    max_policy = 2 if learner and learner.generalize else int(learner is not None or rival is not None)
    if not (meta[:, 5] == wave).all() or np.any((meta[:, 4] < 0) | (meta[:, 4] > max_policy)):
        raise ValueError("Unexpected model or version")
    tx = torch.from_numpy(x).to("cuda", non_blocking=True)
    ty = torch.from_numpy(y).to("cuda", non_blocking=True)
    frozen = np.flatnonzero(meta[:, 4] == 1)
    if greedy and rival is not None:
        sampled = np.empty((n, 3), dtype=np.float32)
        for net, ids in ((model, np.flatnonzero(meta[:, 4] == 0)), (rival, frozen)):
            if len(ids):
                subset = torch.as_tensor(ids, device="cuda")
                sampled[ids] = stable_greedy(net, meta[ids], tx.index_select(0, subset),
                                             ty.index_select(0, subset)).cpu().numpy()
    elif greedy:
        sampled = evaluator(model, meta, tx, ty).cpu().numpy()
    elif len(frozen) and learner.opponent != learner.version:
        sampled = torch.empty(n, 3, device="cuda")
        for historical, ids in ((False, np.flatnonzero(meta[:, 4] != 1)), (True, frozen)):
            if len(ids):
                subset = torch.as_tensor(ids, device="cuda")
                pred = learner.predict(historical, tx.index_select(0, subset), ty.index_select(0, subset))
                sampled.index_copy_(0, subset, pred)
        sampled = sampled.cpu().numpy()
    elif learner is not None:
        sampled = learner.predict(False, tx, ty).cpu().numpy()
    else:
        sampled = predict(model, tx, ty, greedy).cpu().numpy()
    if learner is not None:
        if learner.host:
            # Shared slots are recycled immediately after the response. Own a copy.
            tx, ty = torch.from_numpy(x.copy()), torch.from_numpy(y.copy())
        learner.rollout.add(meta, tx, ty, sampled)
    reply[:, :6] = meta[:, :6]
    reply[:, 6] = sampled[:, 0]
    reply.view("<f4")[:, 7:9] = sampled[:, 1:]
    reply[:, 9] = 0


def service(args, pipe, buf, model, monitor, learner, rival, *, evaluator=None):
    seq = 0
    for wave in range(args.start_wave, args.stop_at):
        start = time.perf_counter()
        batches = []
        while True:
            msg = receive(pipe)
            header = HEADER.unpack(msg)
            magic, schema, slot, order, n, e, a, version = header
            expected_version = wave if slot == -1 else (learner.version if learner else 0)
            if (magic, schema, version) != (0x47575431, 1, expected_version):
                raise ValueError(f"Invalid wire header {header}")
            if slot == -1:
                if (order, n, e, a) != (wave, args.games, 0, 0):
                    raise ValueError("Invalid wave barrier")
                break
            seq += 1
            if order != seq:
                raise ValueError("Out-of-order batch")
            if evaluator is None:
                process_batch(buf, header, model, learner, args.mode not in ("probe", "train"), rival)
            else:
                if learner is not None or rival is not None or args.mode != "league":
                    raise ValueError("Fast ranking is reserved for single-model league play")
                process_batch(buf, header, model, None, True, None, evaluator=evaluator)
            batches.append(n)
            if pipe.write(msg) != len(msg):
                raise IOError("Incomplete batch echo")
        data = json.loads((args.out / "wave.json").read_text("utf-8"))
        matches = data["matches"]
        if data["wave"] != wave or len(matches) != n or sum(m["step"] for m in matches) != sum(batches):
            raise ValueError("Wave accounting mismatch")
        record = dict(wave=wave, games=n, decisions=sum(batches), batches=len(batches),
                      batch_avg=round(float(np.mean(batches)), 2), batch_median=float(np.median(batches)),
                      seconds=data["seconds"], dps=round(sum(batches) / data["seconds"], 1),
                      forced=sum(m["forced"] for m in matches), **monitor.stats(start))
        if learner is not None:
            if any(m["mode"] != ("overnight" if learner.block else "train2" if learner.joint else "train15" if learner.generalize else "train") or m["seed"] != args.seed + wave*n + i
                   or m["id"] != wave*n + i or m["fallbacks"] is not None for i, m in enumerate(matches)):
                raise ValueError("Unexpected training fixture")
            if learner.generalize:
                exposure = data["exposure"]
                fresh, learn, pressure = (400, 330, 100) if learner.joint else (n, n*3//4, n//4)
                historical = n//4
                if learner.block:
                    refined = args.refine_after is not None
                    fresh, learn, historical = (400, 320, 300) if refined else (300, 240, 300)
                    old, old_learn = (500, 400) if refined else (300, 240)
                    levels = [sum(m["strength"] == i for m in matches) for i in range(1, 4)]
                    if (exposure["historySeats"] != old or exposure["historyLearners"] != old_learn or
                            levels != [32, 34, 34] or any(bool(m["strength"]) != m["pressure"] for m in matches)):
                        raise ValueError("Incorrect overnight curriculum")
                    from overnight_metrics import policies
                    record.update(history_seats=old, history_learners=old_learn, pressure_levels=levels,
                                  tactics=policies(matches, training=True))
                if (exposure["randomSeats"] != fresh or exposure["randomLearners"] != learn or
                        sum(m["pressure"] for m in matches) != pressure or
                        sum(m["frozen"] != -1 for m in matches) != pressure+historical or
                        any(sum(m["frozen"] == seat and m["pressure"] == restricted for m in matches)
                            != (pressure//2 if restricted else historical//2)
                            for restricted in (True, False) for seat in (0, 1)) or
                        any((m["blockedR1"] or m["blockedR2"]) and not m["pressure"] for m in matches)):
                    raise ValueError("Invalid mixed wave")
                record.update(random_seats=fresh, random_learners=learn, pressure_games=pressure,
                              blocked_r1=sum(m["blockedR1"] for m in matches), blocked_r2=sum(m["blockedR2"] for m in matches),
                              masked_forced=sum(m["maskedForced"] for m in matches))
            elif sum(m["frozen"] != -1 for m in matches) != n * 3 // 10:
                raise ValueError("Unexpected PFSP share")
            record["rounds3"] = sum(m["rounds"] == 3 for m in matches)
            learner.submit(record, matches)
            if learner.generalize:
                gradients = record.pop("card_updates")
                counts = exposure["counts"]
                if set(counts) != set(learner.card_index):
                    raise ValueError("Coverage does not match the active card map")
                for card, stats in counts.items():
                    stats.append(gradients[learner.card_index[card]])
                with (args.out / "coverage.jsonl").open("a", encoding="utf-8") as f:
                    print(json.dumps(dict(step=record["step"], cards=counts, appearances=exposure["appearances"], receipt=record.get("receipt")), separators=(",", ":")), file=f)
            record.update(collect_gpu=record["gpu_avg"], **monitor.stats(start))
            record["wall_s"] = time.perf_counter() - start
            record["wall_dps"] = round(sum(batches)/record["wall_s"], 1)
            record["peak_mib"] = round(torch.cuda.max_memory_allocated()/2**20)
            record["shortfalls"] = sum(len(m["shortfalls"]) for m in matches)
        if pipe.write(msg) != len(msg):
            raise IOError("Incomplete barrier echo")
        with (args.out / "metrics.jsonl").open("a", encoding="utf-8") as f:
            print(json.dumps(record, allow_nan=False), file=f)
        print(json.dumps(record, allow_nan=False), flush=True)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("mode", choices=["probe", "train", "eval", "versus", "random", "greedy"])
    parser.add_argument("--checkpoint", type=Path, help="Initial actor weights (fresh optimizer)")
    parser.add_argument("--resume", type=Path, help="Restore complete training state")
    parser.add_argument("--rival", type=Path, help="Second actor for the standard paired test")
    parser.add_argument("--reference240", action="store_true", help="Require the pinned Stage 1-v2 rival")
    parser.add_argument("--checkpoint-dir", type=Path)
    parser.add_argument("--joint-pool", type=Path, help="Stage 2 internal elite archive")
    parser.add_argument("--block", type=int, help="Waves per overnight coevolution block")
    parser.add_argument("--anneal-waves", type=int, help="Keep final coefficients during an authorized extension")
    parser.add_argument("--refine-after", type=int, help="Switch overnight recipe at this completed wave")
    parser.add_argument("--refined-dll", type=Path, help="Pinned collector implementing the new seat mix")
    parser.add_argument("--history", type=Path, help="Previously certified overnight elites")
    parser.add_argument("--anchor250", type=Path, help="Stage 1.5 PFSP reference for overnight runs")
    parser.add_argument("--anchor", type=Path, help="Pinned Stage 1-v2 PFSP anchor")
    parser.add_argument("--generalize", action="store_true", help="Stage 1.5 mixed standard self-play")
    parser.add_argument("--host-rollout", action="store_true", help="Keep rollout buffers in system RAM")
    parser.add_argument("--microbatch", type=int, default=1024)
    parser.add_argument("--compare-amp", action="store_true", help="One-wave paired precision benchmark")
    parser.add_argument("--amp", action="store_true")
    parser.add_argument("--legacy-boss", action="store_true", help="Replay the old PvE reference seeds")
    parser.add_argument("--stop-at", type=int, help="Pause after this absolute wave, for resumption")
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--waves", type=int)
    parser.add_argument("--games", type=int)
    parser.add_argument("--tables", type=int, default=768)
    parser.add_argument("--batch", type=int, default=256)
    parser.add_argument("--wait-ms", type=int, default=2)
    parser.add_argument("--seed", type=int)
    args = parser.parse_args()
    if args.resume and (args.mode != "train" or args.checkpoint):
        parser.error("--resume is only for training and cannot be combined with --checkpoint")
    if args.resume:
        checkpoint = torch.load(args.resume, map_location="cpu", weights_only=True)
        if "optimizer" not in checkpoint:
            parser.error("No optimizer in this file. Use --checkpoint for a new run.")
    for name, default in (("games", 1000 if args.mode == "train" else 768), ("waves", 1), ("seed", 413007)):
        if getattr(args, name) is None:
            setattr(args, name, checkpoint[name] if args.resume else default)
    blind = json.loads(Path(__file__).with_name("blind.json").read_text("utf-8"))
    fair = json.loads(Path(__file__).with_name("fair.json").read_text("utf-8"))
    holdout = [(s, blind["games"]//2) for s in (blind["seed"], fair["boss_seed"])]
    holdout.extend((s, fair["games"]//2) for s in fair["seed"].values())
    if args.block is not None or args.history or args.anchor250:
        if (not args.joint_pool or not args.history or not args.block or args.block <= 0 or
                args.block % 10 or args.waves % args.block or args.waves // args.block > 9 or
                bool(args.anchor250) != bool(args.checkpoint)):
            parser.error("Supply the complete overnight schedule, history and initial anchors")
    if args.joint_pool:
        if args.mode != "train" or args.generalize or args.games != 1000 or (not args.block and args.waves != 360):
            parser.error("Stage 2 requires three 120-wave standard blocks")
        if bool(args.checkpoint) != bool(args.anchor) or not (args.checkpoint or args.resume):
            parser.error("Initialize Stage 2 with both anchors, or resume an existing Stage 2 run")
        args.generalize = True
    elif args.anchor:
        parser.error("PFSP anchors are exclusive to Stage 2")
    if args.generalize and not (args.checkpoint or args.resume):
        parser.error("Stage 1.5 requires --checkpoint or --resume")
    if args.compare_amp and args.amp:
        parser.error("Use --compare-amp without --amp to benchmark distinct precision paths")
    if args.generalize and (args.mode != "train" or args.games != 1000):
        parser.error("Stage 1.5 uses 1000 games per training wave")
    if not 1 <= args.microbatch <= 2048 or (args.compare_amp and (args.mode != "train" or args.waves != 1)):
        parser.error("Invalid microbatch or comparison schedule")
    if args.legacy_boss and args.mode != "eval":
        parser.error("PvE seeds are reserved for the optional evaluation only")
    if args.mode == "train" and any(args.seed < s + n and args.seed + args.waves*args.games > s
                                    for s, n in holdout):
        parser.error("Training seed range overlaps a reserved blind set")
    if (args.resume or args.stop_at or args.checkpoint_dir) and args.mode != "train":
        parser.error("Training options used outside train")
    if args.mode in fair["seed"]:
        args.waves, args.games, args.seed = 1, fair["games"], fair["seed"][args.mode]
        if not args.checkpoint:
            parser.error("Standard evaluation requires a checkpoint")
    if args.reference240 and args.mode != "versus":
        parser.error("Generation references are only for versus")
    if (args.mode == "versus") != bool(args.rival):
        parser.error("--rival is required only for versus")
    if args.mode == "eval":
        args.waves, args.games = 1, blind["games"]
        args.seed = blind["seed"] if args.legacy_boss else fair["boss_seed"]
        if args.checkpoint is None:
            parser.error("Blind evaluation requires a checkpoint")
    if args.mode == "train" and not 768 <= args.games <= 1024:
        parser.error("Use 768-1024 complete BO3s per training wave")
    args.start_wave = 0
    if args.stop_at is None:
        args.stop_at = args.waves
    if not 0 < args.stop_at <= args.waves:
        parser.error("Invalid stop wave")
    if args.joint_pool:
        span = args.block or 120
        stage = checkpoint["step"] // span + 1 if args.resume else 1
        if args.stop_at > stage*span:
            parser.error("Evolve the next pool before crossing a joint-training boundary")
    if (args.refine_after is None) != (args.refined_dll is None) or (args.refine_after is not None and
            (not args.block or not args.resume or args.refine_after <= 0 or args.refine_after % args.block or
             args.refine_after > checkpoint["step"])):
        parser.error("Refinement requires a sealed overnight checkpoint and its collector")
    if args.anneal_waves is not None and (args.refine_after is None or not args.resume or
            not args.refine_after < args.anneal_waves <= checkpoint["step"] or args.anneal_waves % args.block or
            args.anneal_waves != (checkpoint.get("anneal_waves") or checkpoint["waves"])):
        parser.error("Continuation must preserve the original annealing horizon")
    args.out = args.out.resolve()
    args.out.mkdir(parents=True, exist_ok=False)
    dll = args.refined_dll or collector_dll()
    if args.refined_dll:
        args.refined_sha256 = hashlib.sha256(dll.read_bytes()).hexdigest()
    if args.mode == "eval":
        # Isolate both output and intermediate directories from all normal server builds.
        collector = DLL.parents[3]
        artifacts = args.out / "blind-build"
        subprocess.run(["dotnet", "build", collector, "-c", "Release", "--artifacts-path", artifacts,
                        f"-p:CustomAfterMicrosoftCommonTargets={collector / 'SeededRules.targets'}"], check=True)
        dll = artifacts / "bin" / collector.name / "release" / DLL.name
    subprocess.run(["dotnet", dll, "catalog", args.out / "catalog.json"], check=True)
    catalog = json.loads((args.out / "catalog.json").read_text("utf-8"))
    signature = dict(schema=catalog["schema"], version=catalog["version"], ids=catalog["ids"])
    if args.mode != "probe":
        pool = args.out / "pool.json"
        original = Path(__file__).with_name("ai-deck-pool.json")
        shutil.copyfile(args.joint_pool or original, pool)
        subprocess.run(["dotnet", dll, "validate-pool" if args.joint_pool else "validate", pool], check=True)
        if args.joint_pool:
            from collections import Counter
            decks = json.loads(pool.read_text("utf-8"))["decks"]
            if (sorted(Counter(d["faction"] for d in decks).values()) != [25]*5 or
                    not all("screenElo" in d for d in decks)):
                raise ValueError("Expected 25 evolved elites per faction")
            args.elite_digest = hashlib.sha256(pool.read_bytes()).hexdigest()
            if args.block:
                history = args.out / "history.json"
                shutil.copyfile(args.history, history)
                subprocess.run(["dotnet", dll, "validate-pool", history], check=True)
                args.history_digest = hashlib.sha256(history.read_bytes()).hexdigest()
                cert = json.loads(args.joint_pool.with_name("certificate.json").read_text("utf-8"))
                if args.refine_after is not None and cert.get("axisLimit") != 5:
                    raise ValueError("Missing refinement axis cap")
                if (cert["stage"], cert["pool"], cert["history"]) != (stage, args.elite_digest, args.history_digest):
                    raise ValueError("Uncertified overnight source")
        # V1 was trained on a Windows checkout. Canonicalize line endings before
        # checking the exact deck file so a clean LF checkout has the same identity.
        payload = original.read_text("utf-8").replace("\n", "\r\n").encode("utf-8")
        signature["pool"] = hashlib.sha256(payload).hexdigest()
    torch.manual_seed(args.seed)
    model = EntityNet(len(catalog["ids"]) + 1).cuda().eval()
    if args.checkpoint or args.resume:
        if not args.resume:
            checkpoint = torch.load(args.checkpoint, map_location="cpu", weights_only=True)
        if checkpoint["signature"] != signature:
            raise ValueError("Card map, feature schema or fixed pool mismatch")
        model.load_state_dict(checkpoint["master"] if args.generalize and not args.resume else checkpoint["state"])
        print(f"Loaded step {checkpoint['step']}", flush=True)
    learner = rival = None
    if args.mode not in ("train", "probe"):
        model.bfloat16()
        if args.rival:
            old = torch.load(args.rival, map_location="cpu", weights_only=True)
            if old["signature"] != signature:
                raise ValueError("Rival schema mismatch")
            rival = EntityNet(len(catalog["ids"]) + 1).cuda().eval().bfloat16()
            rival.load_state_dict(old["state"])
    weights = {}
    for label, path in (("checkpoint", args.checkpoint or args.resume), ("rival", args.rival)):
        if path is not None:
            with path.open("rb") as f:
                weights[label] = hashlib.file_digest(f, "sha256").hexdigest()
    pin, step = ("v240_sha256", 240) if args.reference240 else ("reference_sha256", 100)
    if args.rival and (weights["rival"] != fair[pin] or old["step"] != step):
        raise ValueError(f"Generation fixture requires the pinned Stage 1 v{step} rival")
    anchor = second = None
    if args.block and args.checkpoint:
        from overnight_qd import V1
        from league import sha, V240, V250
        weights.update(anchor=sha(args.anchor), anchor250=sha(args.anchor250))
        if (weights["checkpoint"], weights["anchor"], weights["anchor250"]) != (V1, V240, V250):
            raise ValueError("Unrecognized overnight anchors")
        anchor, second = (torch.load(p, map_location="cpu", weights_only=True)
                          for p in (args.anchor, args.anchor250))
        if any(a["signature"] != signature for a in (anchor, second)):
            raise ValueError("Anchor signature mismatch")
    elif args.joint_pool and args.checkpoint:
        with args.anchor.open("rb") as f:
            weights["anchor"] = hashlib.file_digest(f, "sha256").hexdigest()
        if (weights["checkpoint"] != "857f8bc9daccf96cf8b652a44186c5d1df76e47943456b5aa75d6b5ff0b4834b"
                or weights["anchor"] != fair["v240_sha256"]):
            raise ValueError("Wrong Stage 2 anchors")
        anchor = torch.load(args.anchor, map_location="cpu", weights_only=True)
        if anchor["signature"] != signature:
            raise ValueError("Wrong anchor signature")
    elif args.generalize and args.checkpoint and weights["checkpoint"] != fair["v240_sha256"]:
        raise ValueError("Stage 1.5 warm start requires the pinned v240k master")
    info = dict(sha256=weights, gpu=torch.cuda.get_device_name(0), cuda=torch.version.cuda, torch=torch.__version__,
                parameters=sum(p.numel() for p in model.parameters()), card_map=catalog["version"],
                config=vars(args))
    x = torch.ones((args.batch, 56, 64), device="cuda")
    y = torch.ones((args.batch, 12, 8), device="cuda")
    for _ in range(10):
        predict(model, x, y)
    torch.cuda.synchronize()
    if args.mode == "train":
        from ppo import Learner
        args.checkpoint_dir = (args.checkpoint_dir or args.out / "checkpoints").resolve()
        args.checkpoint_dir.mkdir(parents=True, exist_ok=True)
        learner = Learner(model, args, signature, checkpoint if args.resume else None,
                          anchor=anchor["state"] if anchor else None,
                          second=second["state"] if second else None)
        del anchor, second
        if args.generalize:
            vocab = {card: i+1 for i, card in enumerate(catalog["ids"])}
            learner.card_index = {c["id"]: vocab[c["id"]] for c in catalog["cards"]}
        args.start_wave = learner.step
        if args.start_wave >= args.stop_at:
            parser.error("No waves to run after the checkpoint")
        if args.checkpoint or args.resume:
            del checkpoint
    (args.out / "config.json").write_text(json.dumps(info, default=str, indent=2), "utf-8")
    print(info, flush=True)
    name = "gwent-" + uuid.uuid4().hex
    monitor = GpuMonitor()
    started = time.perf_counter()
    child = subprocess.Popen(["dotnet", dll, "overnight" if args.block else "train2" if args.joint_pool else "train15" if args.generalize else args.mode, name, args.out, *map(str, (
        args.stop_at, args.games, args.tables, args.batch, args.wait_ms, args.seed))],
        env=dict(os.environ, GWENT_REFINE_MIX="1" if args.refine_after is not None else "0"))
    try:
        with connect(name, child) as pipe, mmap.mmap(-1, 2 * SLOT, tagname=name) as buf:
            service(args, pipe, buf, model, monitor, learner, rival)
        if child.wait(timeout=30):
            raise RuntimeError(f"Collector failed with {child.returncode}")
    except (EOFError, BrokenPipeError):
        # The failed server may still be unwinding its pipe while writing its exception.
        try:
            print("Collector exit code", child.wait(timeout=5), flush=True)
        except subprocess.TimeoutExpired:
            pass
        raise
    finally:
        if child.poll() is None:
            child.terminate()
            child.wait()
        monitor.close()
    elapsed = time.perf_counter() - started
    records = [json.loads(s) for s in (args.out / "metrics.jsonl").read_text("utf-8").splitlines()]
    if len(records) != args.stop_at - args.start_wave:
        raise ValueError("Incomplete run")
    decisions = sum(r["decisions"] for r in records)
    totals = dict(seconds=elapsed, games=args.games*len(records), decisions=decisions,
                  rows=sum(r.get("rows", 0) for r in records), dps=decisions/elapsed,
                  peak_allocated_mib=torch.cuda.max_memory_allocated()/2**20, **monitor.stats(started))
    (args.out / "gpu.json").write_text(json.dumps([(round(t-started, 3), v) for t,v in monitor.samples
                                                     if t >= started]), "utf-8")
    (args.out / "totals.json").write_text(json.dumps(totals, indent=2), "utf-8")
    print(totals)


if __name__ == "__main__":
    main()
