"""Terminal-only, seat-relative PPO. Frozen opponents are never part of GAE."""
from copy import deepcopy
import uuid
from inference import ActorGraphs, bid_distribution
import math
import random
import time

import numpy as np
import torch
from torch.nn import functional as F

LAMBDA = .98
TARGET_KL = .02
MINIBATCH = 2048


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


def pad_stack(tensors, width):
    """At most one padded copy. Preserve full precision for card IDs and pointer indices."""
    result = tensors[0].new_zeros((sum(map(len, tensors)), width, tensors[0].shape[-1]))
    offset = 0
    for tensor in tensors:
        result[offset:offset + len(tensor), :tensor.shape[1]].copy_(tensor)
        offset += len(tensor)
    return result


class Rollout:
    def __init__(self, version):
        self.version = version
        self.parts = []

    def add(self, meta, entities, actions, sampled):
        self.parts.append((meta.copy(), entities, actions, sampled))

    def finish(self, matches):
        ids, entities, actions, sampled = zip(*self.parts)
        self.parts.clear()
        meta = np.concatenate(ids)
        if not (meta[:, 5] == self.version).all():
            raise ValueError("Mixed actor versions")
        # Match the policy tag to the actual seat for every decision, including
        # those excluded from optimization. A pressure seat uses actor weights.
        if matches:
            excluded = np.array([m["frozen"] for m in matches])
            labels = np.array([2 if m.get("pressure") else 1 for m in matches])
            ix = meta[:, 1] - matches[0]["id"]
            if (np.any(ix < 0) or np.any(ix >= len(matches)) or
                    not np.array_equal(np.where(excluded[ix] == meta[:, 3], labels[ix], 0), meta[:, 4])):
                raise ValueError("Learner/opponent tag mismatch")
        keep = meta[:, 4] == 0
        train_ids = meta[keep]
        sample = np.concatenate(sampled)[keep]
        adv = advantages(train_ids, sample[:, 2], matches)
        target = sample[:, 2] + adv
        # Keep the original indices. Do not make a second multi-GB copy of all training rows.
        x = pad_stack(entities, (int(meta[:, 6].max()) + 7) // 8 * 8)
        y = pad_stack(actions, int(meta[:, 7].max()))
        data = torch.as_tensor(np.column_stack((sample, adv, target)), device="cuda")
        return x, y, data, np.flatnonzero(keep), train_ids[:, 6:8].copy()


def check_finite(model, optimizer):
    with torch.no_grad():
        device = next(model.parameters()).device
        tensors = list(model.parameters()) + [
            x for s in optimizer.state.values() for x in s.values() if torch.is_tensor(x) and x.device == device]
        if not torch.isfinite(torch.stack([t.detach().abs().amax() for t in tensors])).all().item():
            raise FloatingPointError("Non-finite parameter or Adam state")


def minibatches(lengths, rng):
    """Randomized length buckets reduce attention padding. Each row appears exactly once."""
    order = np.argsort(lengths[:, 0] + rng.uniform(-4., 4., len(lengths)))
    parts = list(np.split(order, np.arange(MINIBATCH, len(order), MINIBATCH)))
    if len(parts) > 1 and len(parts[-1]) < MINIBATCH // 4:
        parts[-2:] = np.array_split(np.concatenate(parts[-2:]), 2)
    rng.shuffle(parts)
    for idx in parts:
        rng.shuffle(idx)
        e, a = lengths[idx].max(axis=0).tolist()
        yield idx, (e + 7) // 8 * 8, a


def overnight_schedule(step, waves):
    progress = step / max(1, waves-1)
    cosine = (1 + math.cos(math.pi*progress)) / 2
    warmup = .5 + .5*min(1., step/10)
    return (2.e-5 + 6.e-5*cosine)*warmup, .003 + .003*cosine


def refinement_schedule(step, waves, start):
    """Absolute clock, including resumes during the first 80 waves."""
    age = step - start
    if not start <= step < waves:
        raise ValueError("Refinement outside its schedule")
    def cosine(offset):
        t = max(0, age-offset) / max(1, waves-start-1-offset)
        return .5*(1 + math.cos(math.pi*t))
    warm = .8 + .2*min(1., age/8)
    return ((1.2e-5 + 2e-5*cosine(8))*warm, .003 + .002*cosine(0),
            .025 + .125*cosine(79))


def entropy_terms(lp, legal, bid, ordinary, auction):
    # Only legal pointers contribute. Reuse the exact sampling distribution.
    per_row = -(lp.exp()*lp.masked_fill(~legal, 0.)).sum(1)
    return per_row, (torch.where(bid, auction, ordinary)*per_row).mean()


def update(model, optimizer, batch, step, waves, rng, *, microbatch=1024, amp=False, audit=False,
           joint=False, overnight=False, refine_after=None, anneal_waves=None):
    start = time.perf_counter()
    x, y, data, keep, lengths = batch
    n = len(data)
    if n < 8192 or len(keep) != n or len(lengths) != n:
        raise ValueError("Invalid number of learner rows")
    action, old_lp, _, adv, target = data.unbind(1)
    adv = (adv - adv.mean()) / (adv.std(unbiased=False) + 1e-8)
    progress = step / max(1, waves-1)
    anneal = max(0., (progress - .6) / .4)
    lr = (2.e-4 - 1.e-4 * anneal) * min(1., (step + 1) / 6)
    ent_coef = .015 - .01 * progress
    if joint:
        # Continue a mature policy across all three blocks with a single annealing schedule.
        lr = (1.1e-4 - 6.e-5*progress)*min(1., (step+1)/4)
        ent_coef = .007 - .004*progress
    if overnight:
        lr, ent_coef = overnight_schedule(step, waves)
    bid_coef = ent_coef
    if refine_after is not None:
        horizon = anneal_waves or waves
        lr, ent_coef, bid_coef = refinement_schedule(min(step,horizon-1), horizon, refine_after)
    for group in optimizer.param_groups:
        group["lr"] = lr
    card_updates = torch.zeros(model.card.num_embeddings, dtype=torch.int32, device="cuda") if audit else None
    epochs = []
    first_kl = None
    widths = []
    for epoch in range(2):
        stats = []
        processed = 0
        for ids, e, a in minibatches(lengths, rng):
            widths.append(e)
            optimizer.zero_grad(set_to_none=True)
            sums = []
            # Accumulate a single Adam gradient for the whole minibatch, including its short tail.
            chunk = min(microbatch, 1024 if e <= 72 else 768)
            for offset in range(0, len(ids), chunk):
                piece = ids[offset:offset + chunk]
                idx = torch.as_tensor(piece, device="cuda")
                src = torch.as_tensor(keep[piece], device=x.device)
                inputs = x[src, :e].to("cuda", non_blocking=True)
                choices = y[src, :a].to("cuda", non_blocking=True)
                if amp:
                    with torch.amp.autocast("cuda", dtype=torch.bfloat16):
                        lp, value = model(inputs, choices)
                else:
                    weights = {k: p.bfloat16() for k, p in model.named_parameters()}
                    lp, value = torch.func.functional_call(model, weights, (inputs, choices))
                if overnight:
                    lp = bid_distribution(lp, inputs)
                log_ratio = lp.gather(1, action[idx, None].long()).squeeze(1) - old_lp[idx]
                ratio = log_ratio.exp()
                row_kl = ratio - 1 - log_ratio
                kl = row_kl.mean()
                bid = inputs[:, 0, 39] > .5
                row_h, bonus = entropy_terms(lp, choices[:, :, 1].bool(), bid, ent_coef, bid_coef)
                entropy = row_h.mean()
                value_mse = F.mse_loss(value, target[idx])
                policy = -torch.minimum(ratio * adv[idx], ratio.clamp(.8, 1.2) * adv[idx]).mean()
                loss = policy + .5 * value_mse - bonus
                (loss * (len(piece) / len(ids))).backward()
                with torch.no_grad():
                    sums.append(torch.stack([kl*len(piece), entropy*len(piece), value_mse*len(piece),
                                             loss*len(piece), bid.sum(), (row_kl*bid).sum(), (row_h*bid).sum()]))
            totals = torch.stack(sums).sum(0)
            if not torch.isfinite(totals).all().item():
                raise FloatingPointError("Non-finite loss or KL, aborting update")
            if first_kl is None:
                first_kl = totals[0].item() / len(ids)
            norm = torch.nn.utils.clip_grad_norm_(model.parameters(), 1., error_if_nonfinite=True)
            if card_updates is not None:
                card_updates.add_(model.card.weight.grad.detach().abs().amax(dim=1) > 0)
            optimizer.step()
            stats.append(torch.cat([totals[:3], (norm.detach() * len(ids)).view(1), totals[4:]]))
            processed += len(ids)
        if processed != n:
            raise RuntimeError("Incomplete PPO epoch")
        check_finite(model, optimizer)
        metrics = (torch.stack(stats).sum(0) / processed).tolist()
        epochs.append(dict(zip(("kl", "entropy", "value_mse", "grad_norm"), metrics),
                           rows=processed, minibatches=len(stats)))
        if refine_after is not None:
            share, bid_kl, bid_h = metrics[4:]
            if round(share*processed) != 1600:
                raise ValueError("Wrong number of bid decisions in PPO")
            epochs[-1].update(bid_rows=1600, bid_kl=bid_kl/share, bid_entropy=bid_h/share,
                              play_kl=(metrics[0]-bid_kl)/(1-share), play_entropy=(metrics[1]-bid_h)/(1-share))
        # The next epoch alone can be skipped. Weight the final short minibatch by its size.
        if metrics[0] > TARGET_KL:
            break
    mean = {k: sum(v[k] for v in epochs) / len(epochs) for k in ("kl", "entropy", "value_mse", "grad_norm")}
    extra = {"card_updates": card_updates.tolist()} if audit else {}
    if refine_after is not None:
        extra.update(bid_ent_coef=bid_coef, **{k:sum(v[k] for v in epochs)/len(epochs)
                     for k in ("bid_kl", "bid_entropy", "play_kl", "play_entropy")})
    return dict(**extra, step=step+1, avg_entities=np.mean(widths).item(), max_entities=max(widths), rows=n, available=n, optimized_rows=len(epochs)*n, lr=lr, ent_coef=ent_coef,
                **mean, first_kl=first_kl, epochs=epochs, kl_stop=epochs[0]["kl"] if len(epochs) == 1 else None,
                minibatches=sum(v["minibatches"] for v in epochs), update_s=time.perf_counter()-start)


class Learner:
    """The pipe barrier holds every table until the new policy is fully published."""
    def __init__(self, actor, args, signature, resume=None, *, anchor=None, second=None):
        self.actor, self.args, self.signature = actor, args, signature
        self.generalize = getattr(args, "generalize", False)
        self.joint = bool(getattr(args, "joint_pool", None))
        self.block = getattr(args, "block", None)
        self.refine_after = getattr(args, "refine_after", None)
        self.anneal_waves = getattr(args, "anneal_waves", None)
        self.history = {}
        self.pools = {}
        self.host = getattr(args, "host_rollout", False)
        self.amp = getattr(args, "amp", False)
        self.model = deepcopy(actor).train()
        self.actor.bfloat16()
        self.opt = torch.optim.AdamW(self.model.parameters(), lr=2e-4, eps=1e-5, fused=True)
        self.rng = random.Random(args.seed)
        self.permutation = np.random.default_rng(args.seed)
        self.step = 0
        self.archive = {0: deepcopy(actor).requires_grad_(False)}
        self.rates = {0: .5}
        if self.joint and resume is None:
            if anchor is None:
                raise ValueError("Missing PFSP reference")
            references = {-2: anchor, -1: second} if self.block else {-1: anchor}
            for version, params in references.items():
                snap = deepcopy(actor).requires_grad_(False)
                snap.load_state_dict(params)
                self.archive[version] = snap
                self.rates[version] = .5
        if resume is not None:
            if resume.get("anneal_waves") is not None and self.anneal_waves != resume["anneal_waves"]:
                raise ValueError("Missing original annealing horizon")
            if resume.get("block") != self.block:
                raise ValueError("Changed coevolution schedule")
            if resume.get("refine_after") != self.refine_after and not (
                    resume.get("refine_after") is None and self.refine_after == resume["step"]):
                raise ValueError("Refinement may start only from its designated checkpoint")
            self.history = dict(resume.get("history", {}))
            self.pools = dict(resume.get("pools", {}))
            if self.joint != bool(self.pools):
                raise ValueError("Wrong training stage")
            if resume.get("generalize", False) != self.generalize or resume.get("amp", False) != self.amp:
                raise ValueError("Cannot change training distribution or precision on resume")
            if (resume["signature"] != signature or resume["seed"] != args.seed or
                    resume["games"] != args.games or (resume["waves"] != args.waves and
                    not (resume["step"] == resume["waves"] < args.waves))):
                raise ValueError("Restore the original schedule. Extend --waves only at a completed checkpoint.")
            self.step = resume["step"]
            if self.step >= args.waves:
                raise ValueError("Training schedule is already complete")
            self.model.load_state_dict(resume["master"])
            self.opt.load_state_dict(resume["optimizer"])
            self.archive = {}
            for version, state in resume["archive"].items():
                snap = deepcopy(actor).requires_grad_(False)
                snap.load_state_dict(state)
                self.archive[version] = snap
            self.rates = resume["rates"]
            self.rng.setstate(resume["pfsp_rng"])
            self.permutation.bit_generator.state = resume["permutation_rng"]
            torch.set_rng_state(resume["cpu_rng"])
            torch.cuda.set_rng_state(resume["cuda_rng"])
        if self.joint:
            stage = 1+self.step//(self.block or 120)
            if self.block:
                if (self.history.setdefault(stage, args.history_digest) != args.history_digest or
                        set(self.history) != set(range(1, stage+1)) or -2 not in self.archive or
                        not set(range(self.block, self.step+1, self.block)) <= self.archive.keys()):
                    raise ValueError("Missing overnight anchors or changed training archive")
            if self.pools.setdefault(stage, args.elite_digest) != args.elite_digest:
                raise ValueError("A training block must use the same elite pool on resume")
            if set(self.pools) != set(range(1, stage+1)) or not {-1,0}.issubset(self.archive):
                raise ValueError("Incomplete Stage 2 archive")
        check_finite(self.model, self.opt)
        self.frozen = deepcopy(actor).requires_grad_(False)
        self.predict = ActorGraphs(self.actor, self.frozen, bid_exploration=bool(self.block))
        self.prepare()

    def prepare(self):
        self.version = self.step
        self.rollout = Rollout(self.version)
        self.opponent = self.rng.choices(list(self.archive),
            weights=[(.03 + (1-self.rates[v])**2)*(3 if self.joint and v<=0 else 1)
                     for v in self.archive])[0]
        self.frozen.load_state_dict(self.archive[self.opponent].state_dict())
        (self.args.out / "version.txt").write_text(str(self.version), "ascii")

    def publish_observer(self, root):
        import traceback
        temp = root / "observer.tmp"
        try:
            torch.save(dict(state=self.actor.state_dict(), step=self.step,
                            signature=self.signature, pools=self.pools), temp)
            temp.replace(root / "observer.pt")
        except (RuntimeError, OSError):
            traceback.print_exc()

    def save(self, milestone, receipt=None):
        root = self.args.checkpoint_dir
        tmp = root / "checkpoint.tmp"
        torch.save(dict(state=self.actor.state_dict(), master=self.model.state_dict(),
                        optimizer=self.opt.state_dict(), step=self.step, signature=self.signature,
                        block=self.block, history=self.history, receipt=receipt, refine_after=self.refine_after, anneal_waves=self.anneal_waves,
                        generalize=self.generalize, pools=self.pools, amp=self.amp, games=self.args.games, seed=self.args.seed, waves=self.args.waves,
                        archive={k: net.state_dict() for k, net in self.archive.items()}, rates=self.rates,
                        pfsp_rng=self.rng.getstate(), permutation_rng=self.permutation.bit_generator.state,
                        cpu_rng=torch.get_rng_state(), cuda_rng=torch.cuda.get_rng_state()), tmp)
        if milestone:
            path = root / f"games-{self.step*self.args.games:06d}.pt"
        else:
            path = root / "rolling.pt"
        tmp.replace(path)
        if self.block and self.step % self.block == self.block//2:
            # The watcher is an optional reader. No ACK, GPU synchronization
            # with its process, or dependency on any evaluation result.
            self.publish_observer(root)
        latest = root / "latest.tmp"
        latest.write_text(path.name, "ascii")
        latest.replace(root / "latest.txt")
        return path.name

    def submit(self, record, matches):
        if self.step != record["wave"] or self.version != self.step or self.rollout.version != self.step:
            raise ValueError("Off-policy wave")
        pfsp = [(1 + m["result0"] * (1 if m["frozen"] == 1 else -1)) / 2
                for m in matches if m["frozen"] != -1 and not m.get("pressure")]
        win = sum(pfsp) / len(pfsp)
        self.rates[self.opponent] = .75*self.rates[self.opponent] + .25*win
        record.update(actor=self.version, opponent=self.opponent, pfsp_score=win,
                      historical_games=len(pfsp), lag=0, dropped=0)
        data = self.rollout.finish(matches)
        # Windows charges CUDA allocations against system commit. Release slot and
        # packing temporaries before allocating the learner's first activation slab.
        torch.cuda.empty_cache()
        options = dict(microbatch=self.args.microbatch, audit=self.generalize, joint=self.joint, overnight=bool(self.block), refine_after=self.refine_after, anneal_waves=self.anneal_waves)
        if self.args.compare_amp:
            # Paired updates start from identical masters, Adam moments, rows and permutations.
            other, opt = deepcopy((self.model, self.opt))
            alt = update(other, opt, data, self.step, self.args.waves, deepcopy(self.permutation), amp=True, **options)
            alt.pop("card_updates", None)
            record["autocast"] = alt
            torch.cuda.empty_cache()
        record.update(update(self.model, self.opt, data, self.step, self.args.waves, self.permutation,
                             amp=self.amp, **options))
        if self.args.compare_amp:
            record["max_parameter_delta"] = max((x-y).detach().abs().max().item() for x,y in
                                                zip(self.model.parameters(), other.parameters(), strict=True))
        del data
        torch.cuda.empty_cache()
        self.step += 1
        self.actor.load_state_dict(self.model.state_dict())
        if self.step % 10 == 0:
            self.archive[self.step] = deepcopy(self.actor).requires_grad_(False)
            self.rates[self.step] = .5
            if len(self.archive) > 12:
                old = min(v for v in self.archive if v > 0 and (not self.block or v % self.block))
                del self.archive[old], self.rates[old]
        end = self.step * self.args.games
        targets = (120000,240000) if self.joint else (120000,) if self.generalize else (50000, 100000, 200000)
        milestone = self.step == self.args.waves or any(end-self.args.games < t <= end for t in targets)
        if self.block:
            milestone = self.step % self.block == 0
        if milestone or self.step % 10 == 0 or self.step == self.args.stop_at:
            if self.block:
                # Both logs must publish this exact checkpoint before it is resumable.
                record["receipt"] = uuid.uuid4().hex
                record["checkpoint"] = self.save(milestone, record["receipt"])
            else:
                record["checkpoint"] = self.save(milestone)
        self.prepare()
