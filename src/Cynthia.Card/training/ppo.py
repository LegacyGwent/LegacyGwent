"""Terminal-only, seat-relative PPO. Frozen opponents are never part of GAE."""
from collections import deque
from concurrent.futures import ThreadPoolExecutor
from copy import deepcopy
import json
import math
import random
import time

import numpy as np
import torch
from torch.nn import functional as F

LAMBDA = .98
TARGET_KL = .018
MINIBATCH = 1024
MAX_BATCH = 16384
MAX_LAG = 3


def advantages(meta, value, matches):
    """Rows are interleaved, but a single table cannot submit its next choice until the reply."""
    results = {m["id"]: m["result0"] for m in matches}
    last = {}
    adv = np.empty(len(value), dtype=np.float32)
    for i in reversed(range(len(value))):
        _, game, step, seat, policy, *_ = meta[i]
        key = game, seat
        if policy or seat not in (0, 1):
            raise ValueError("Non-learner row in GAE")
        if key in last:
            j = last[key]
            if meta[j, 2] <= step:
                raise ValueError("Non-increasing decision clock")
            # gamma=1. Intermediate rewards are identically zero, including round boundaries.
            adv[i] = value[j] - value[i] + LAMBDA * adv[j]
        else:
            adv[i] = (1 if seat == 0 else -1) * results[game] - value[i]
        last[key] = i
    expected = {(m["id"], s) for m in matches for s in (0, 1) if m["frozen"] != s}
    if last.keys() != expected:
        raise ValueError("Incomplete seat trajectory")
    return adv


def pad_stack(tensors):
    width = max(t.shape[1] for t in tensors)
    return torch.cat([F.pad(t, (0, 0, 0, width-t.shape[1])) for t in tensors])


class Rollout:
    def __init__(self, version):
        self.version = version
        self.parts = []

    def add(self, meta, entities, actions, sampled):
        # Both model inputs were copied to CUDA before the response. Keep private tensors
        # and copies of IDs and predictions, never references to a reusable mapped slot.
        self.parts.append((meta.copy(), entities, actions, sampled))

    def finish(self, matches):
        ids, entities, actions, sampled = zip(*self.parts)
        meta = np.concatenate(ids)
        if not (meta[:, 5] == self.version).all():
            raise ValueError("Mixed actor versions")
        keep = meta[:, 4] == 0
        train_ids = meta[keep]
        sample = np.concatenate(sampled)[keep]
        adv = advantages(train_ids, sample[:, 2], matches)
        target = sample[:, 2] + adv
        index = torch.as_tensor(np.flatnonzero(keep), device="cuda")
        x = pad_stack(entities).index_select(0, index)
        y = pad_stack(actions).index_select(0, index)
        data = torch.as_tensor(np.column_stack((sample, adv, target)), device="cuda")
        return x, y, data


def check_finite(model, optimizer):
    with torch.no_grad():
        device = next(model.parameters()).device
        tensors = list(model.parameters()) + [
            x for s in optimizer.state.values() for x in s.values() if torch.is_tensor(x) and x.device == device]
        if not torch.isfinite(torch.stack([t.detach().abs().amax() for t in tensors])).all().item():
            raise FloatingPointError("Non-finite parameter or Adam state")


def update(model, optimizer, batch, step, waves):
    start = time.perf_counter()
    x, y, data = batch
    n = len(data)
    if n < 8192:
        raise ValueError(f"Only {n} learner rows, increase games per wave")
    if n > MAX_BATCH:
        # Subsample uniformly only AFTER whole-game GAE, never trim a trajectory before its terminal.
        take = torch.randperm(n, device="cuda")[:MAX_BATCH]
        x, y, data = (v.index_select(0, take) for v in (x, y, data))
    action, old_lp, _, adv, target = data.unbind(1)
    adv = (adv - adv.mean()) / (adv.std(unbiased=False) + 1e-8)
    progress = step / max(1, waves-1)
    anneal = max(0., (progress - .6) / .4)
    lr = (2.5e-4 - 1.5e-4 * anneal) * min(1., (step + 1) / 6)
    ent_coef = .015 - .01 * progress
    for group in optimizer.param_groups:
        group["lr"] = lr
    stats, stop_kl = [], None
    for _ in range(2):
        for idx in torch.randperm(len(data), device="cuda").split(MINIBATCH):
            if len(idx) < MINIBATCH // 4:
                continue
            a = y.index_select(0, idx)
            with torch.autocast("cuda", torch.bfloat16):
                lp, value = model(x.index_select(0, idx), a)
            log_ratio = lp.gather(1, action[idx, None].long()).squeeze(1) - old_lp[idx]
            ratio = log_ratio.exp()
            kl = (ratio - 1 - log_ratio).mean()
            entropy = -(lp.exp() * lp.masked_fill(~a[:, :, 1].bool(), 0.)).sum(1).mean()
            value_mse = F.mse_loss(value, target[idx])
            policy = -torch.minimum(ratio * adv[idx], ratio.clamp(.8, 1.2) * adv[idx]).mean()
            loss = policy + .5 * value_mse - ent_coef * entropy
            k, loss_value = torch.stack([kl, loss]).detach().tolist()
            if not (math.isfinite(k) and math.isfinite(loss_value)):
                raise FloatingPointError("Non-finite loss or KL, aborting update")
            if k > TARGET_KL:
                stop_kl = k
                break
            optimizer.zero_grad(set_to_none=True)
            loss.backward()
            norm = torch.nn.utils.clip_grad_norm_(model.parameters(), 1., error_if_nonfinite=True)
            optimizer.step()
            stats.append(torch.stack([kl.detach(), entropy.detach(), value_mse.detach(), norm.detach()]))
        if stop_kl is not None:
            break
    check_finite(model, optimizer)
    metrics = torch.stack(stats).mean(0).tolist() if stats else [None] * 4
    return dict(step=step+1, rows=len(data), available=n, lr=lr, ent_coef=ent_coef,
                kl=metrics[0], entropy=metrics[1], value_mse=metrics[2], grad_norm=metrics[3],
                kl_stop=stop_kl, minibatches=len(stats), update_s=time.perf_counter()-start)


class Learner:
    """Depth-limited FIFO with a single optimizer owner. One wave overlaps the next rollout."""
    def __init__(self, actor, args, signature):
        self.actor, self.args, self.signature = actor, args, signature
        self.model = deepcopy(actor).train()
        # Actor copies are immutable within a wave. Cast weights only at publication.
        self.actor.bfloat16()
        self.opt = torch.optim.AdamW(self.model.parameters(), lr=2.5e-4, eps=1e-5, fused=True)
        self.worker = ThreadPoolExecutor(max_workers=1)
        self.fifo = deque(maxlen=MAX_LAG + 1)
        self.pending = None
        self.rng = random.Random(args.seed)
        self.step = self.version = 0
        self.archive = {0: deepcopy(actor).requires_grad_(False)}
        self.rates = {0: .5}
        self.opponent = 0
        self.dropped = 0
        self.prepare()

    def prepare(self):
        self.rollout = Rollout(self.version)
        self.opponent = self.rng.choices(list(self.archive),
            weights=[.03 + (1-self.rates[v])**2 for v in self.archive])[0]
        (self.args.out / "version.txt").write_text(str(self.version), "ascii")

    def complete(self):
        if self.pending is None:
            return
        future, record = self.pending
        record.update(future.result())
        self.pending = None
        self.step += 1
        self.version = self.step
        self.actor.load_state_dict(self.model.state_dict())
        if self.step % 10 == 0:
            self.archive[self.step] = deepcopy(self.actor).requires_grad_(False)
            self.rates[self.step] = .5
            if len(self.archive) > 16:
                del self.archive[list(self.archive)[1]]
        if self.step % 20 == 0 or self.step == self.args.waves:
            tmp = self.args.out / "model.tmp"
            torch.save(dict(state=self.actor.state_dict(), step=self.step, signature=self.signature), tmp)
            tmp.replace(self.args.out / "candidate.pt")
        line = json.dumps(record, allow_nan=False)
        with (self.args.out / "metrics.jsonl").open("a", encoding="utf-8") as f:
            print(line, file=f)
        print(line, flush=True)

    def submit(self, record, matches):
        pfsp = [(1 + m["result0"] * (1 if m["frozen"] == 1 else -1)) / 2
                for m in matches if m["frozen"] != -1]
        win = sum(pfsp) / len(pfsp)
        self.rates[self.opponent] = .75*self.rates[self.opponent] + .25*win
        record.update(actor=self.version, opponent=self.opponent, pfsp_score=win, historical_games=len(pfsp))
        if len(self.fifo) == self.fifo.maxlen:
            self.fifo.popleft()
            self.dropped += 1
        self.fifo.append((self.rollout.version, self.rollout.finish(matches), record))
        self.complete()
        while self.fifo:
            version, batch, metrics = self.fifo.popleft()
            if version < self.step - MAX_LAG:
                self.dropped += 1
                continue
            metrics.update(lag=self.step-version, dropped=self.dropped)
            torch.cuda.synchronize()
            task = self.worker.submit(update, self.model, self.opt, batch, self.step, self.args.waves)
            self.pending = task, metrics
            break
        self.prepare()

    def close(self):
        self.worker.shutdown(wait=True, cancel_futures=True)
