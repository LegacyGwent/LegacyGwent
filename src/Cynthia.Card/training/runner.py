"""Windows collector / PyTorch process. One pipe message per batch, never per action."""
import argparse
import hashlib
import shutil
import ctypes as ct
import json
import mmap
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


def process_batch(buf, header, model, learner, greedy):
    _, _, slot, _, n, e, a, wave = header
    meta, x, y, reply = arrays(buf, slot, n, e, a)
    if not (meta[:, 5] == wave).all() or np.any((meta[:, 4] < 0) | (meta[:, 4] > int(learner is not None))):
        raise ValueError("Unexpected model or version")
    tx = torch.from_numpy(x).to("cuda", non_blocking=True)
    ty = torch.from_numpy(y).to("cuda", non_blocking=True)
    frozen = np.flatnonzero(meta[:, 4])
    if greedy:
        sampled = stable_greedy(model, meta, tx, ty).cpu().numpy()
    elif len(frozen) and learner.opponent != learner.version:
        sampled = torch.empty(n, 3, device="cuda")
        for net, ids in ((model, np.flatnonzero(meta[:, 4] == 0)), (learner.archive[learner.opponent], frozen)):
            if len(ids):
                subset = torch.as_tensor(ids, device="cuda")
                pred = predict(net, tx.index_select(0, subset), ty.index_select(0, subset))
                sampled.index_copy_(0, subset, pred)
        sampled = sampled.cpu().numpy()
    else:
        sampled = predict(model, tx, ty, greedy).cpu().numpy()
    if learner is not None:
        learner.rollout.add(meta, tx, ty, sampled)
    reply[:, :6] = meta[:, :6]
    reply[:, 6] = sampled[:, 0]
    reply.view("<f4")[:, 7:9] = sampled[:, 1:]
    reply[:, 9] = 0


def service(args, pipe, buf, model, monitor, learner):
    seq = 0
    for wave in range(args.waves):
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
            process_batch(buf, header, model, learner, args.mode == "eval")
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
            learner.submit(record, matches)
            if wave == args.waves - 1:
                learner.complete()
        if pipe.write(msg) != len(msg):
            raise IOError("Incomplete barrier echo")
        if learner is not None:
            continue
        with (args.out / "metrics.jsonl").open("a", encoding="utf-8") as f:
            print(json.dumps(record, allow_nan=False), file=f)
        print(json.dumps(record, allow_nan=False), flush=True)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("mode", choices=["probe", "train", "eval"])
    parser.add_argument("--checkpoint", type=Path)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--waves", type=int, default=1)
    parser.add_argument("--games", type=int)
    parser.add_argument("--tables", type=int, default=512)
    parser.add_argument("--batch", type=int, default=192)
    parser.add_argument("--wait-ms", type=int, default=2)
    parser.add_argument("--seed", type=int, default=413007)
    args = parser.parse_args()
    if args.games is None:
        args.games = 220 if args.mode == "train" else 768
    blind = json.loads(Path(__file__).with_name("blind.json").read_text("utf-8"))
    if args.mode == "train" and (args.seed < blind["seed"] + blind["games"] // 2
                                 and args.seed + args.waves * args.games > blind["seed"]):
        parser.error("Training seed range overlaps the reserved blind set")
    if args.mode == "eval":
        args.waves, args.games, args.seed = 1, blind["games"], blind["seed"]
        if args.checkpoint is None:
            parser.error("Blind evaluation requires a checkpoint")
    if args.mode == "train" and not 128 <= args.games <= 256:
        parser.error("Use 128-256 complete BO3s per training wave")
    args.out = args.out.resolve()
    args.out.mkdir(parents=True, exist_ok=False)
    dll = DLL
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
        shutil.copyfile(Path(__file__).with_name("ai-deck-pool.json"), pool)
        subprocess.run(["dotnet", dll, "validate", pool], check=True)
        # V1 was trained on a Windows checkout. Canonicalize line endings before
        # checking the exact deck file so a clean LF checkout has the same identity.
        payload = pool.read_text("utf-8").replace("\n", "\r\n").encode("utf-8")
        signature["pool"] = hashlib.sha256(payload).hexdigest()
    torch.manual_seed(args.seed)
    model = EntityNet(len(catalog["ids"]) + 1).cuda().eval()
    if args.checkpoint:
        checkpoint = torch.load(args.checkpoint, map_location="cpu", weights_only=True)
        if checkpoint["signature"] != signature:
            raise ValueError("Card map, feature schema or fixed pool mismatch")
        model.load_state_dict(checkpoint["state"])
        print(f"Loaded step {checkpoint['step']}", flush=True)
    learner = None
    if args.mode == "eval":
        model.bfloat16()
    if args.mode == "train":
        from ppo import Learner
        learner = Learner(model, args, signature)
    info = dict(gpu=torch.cuda.get_device_name(0), cuda=torch.version.cuda, torch=torch.__version__,
                parameters=sum(p.numel() for p in model.parameters()), card_map=catalog["version"],
                config=vars(args))
    (args.out / "config.json").write_text(json.dumps(info, default=str, indent=2), "utf-8")
    print(info, flush=True)
    x = torch.ones((args.batch, 56, 64), device="cuda")
    y = torch.ones((args.batch, 12, 8), device="cuda")
    for _ in range(10):
        predict(model, x, y)
    torch.cuda.synchronize()
    name = "gwent-" + uuid.uuid4().hex
    monitor = GpuMonitor()
    started = time.perf_counter()
    child = subprocess.Popen(["dotnet", dll, args.mode, name, args.out, *map(str, (
        args.waves, args.games, args.tables, args.batch, args.wait_ms, args.seed))])
    try:
        with connect(name, child) as pipe, mmap.mmap(-1, 2 * SLOT, tagname=name) as buf:
            service(args, pipe, buf, model, monitor, learner)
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
        if learner is not None:
            learner.close()
    elapsed = time.perf_counter() - started
    records = [json.loads(s) for s in (args.out / "metrics.jsonl").read_text("utf-8").splitlines()]
    if len(records) != args.waves:
        raise ValueError("Incomplete run")
    decisions = sum(r["decisions"] for r in records)
    totals = dict(seconds=elapsed, games=args.games*args.waves, decisions=decisions,
                  rows=sum(r.get("rows", 0) for r in records), dps=decisions/elapsed,
                  peak_allocated_mib=torch.cuda.max_memory_allocated()/2**20, **monitor.stats(started))
    (args.out / "totals.json").write_text(json.dumps(totals, indent=2), "utf-8")
    print(totals)


if __name__ == "__main__":
    main()
