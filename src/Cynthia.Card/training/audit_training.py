"""Offline integrity checks for a synchronous run. No optimization or blind games."""
import argparse
import hashlib
import json
import math
from pathlib import Path
import statistics


def require(cond, detail):
    if not cond:
        raise ValueError(detail)


def read(path):
    return json.loads(path.read_text("utf-8"))


def verify_checkpoint(file, config, step, updates):
    import torch
    state = torch.load(file, map_location="cpu", weights_only=True)
    require((state["seed"], state["games"], state["waves"], state["step"]) ==
            (config["seed"], config["games"], config["waves"], step), f"Schedule mismatch in {file.name}")
    require(state.get("anneal_waves") == config.get("anneal_waves"), "Wrong extension schedule")
    require(state.get("refine_after") == config.get("refine_after"), "Wrong refinement boundary")
    require(state.get("generalize", False) == config.get("generalize", False) and
            state.get("amp", False) == config.get("amp", False), "Training regime mismatch")
    require(set(state["archive"]) == set(state["rates"]) and 0 in state["archive"], "Missing PFSP state")
    joint = bool(config.get("joint_pool"))
    block = config.get("block")
    require(all((-2 if block else -1 if joint else 0) <= v <= step for v in state["archive"]) and
            len(state["archive"]) <= 12, "Archive mismatch")
    if joint:
        stage = (step-1)//(block or 120)+1
        if block:
            require(state["block"] == block and state["history"][stage] == config["history_digest"] and
                    {-2, -1, 0, *range(block, step+1, block)} <= set(state["archive"]),
                    "Incorrect overnight anchors or history")
        require(-1 in state["archive"] and set(state["pools"])==set(range(1,stage+1)) and
                state["pools"][stage] == config["elite_digest"], "Missing PFSP anchors or stale elites")
    require(all(0 <= r <= 1 for r in state["rates"].values()), "Invalid PFSP rates")
    require(all(k in state for k in ("pfsp_rng", "permutation_rng", "cuda_rng", "cpu_rng")), "No RNG state")
    require(set(state["state"]) == set(state["master"]), "Master and actor parameters differ")
    for name, param in state["master"].items():
        require(param.dtype == torch.float32 and torch.isfinite(param).all(), f"Invalid master {name}")
        require(torch.equal(param.bfloat16(), state["state"][name]), f"Stale actor {name}")
    moments = state["optimizer"]["state"]
    require(len(moments) == len(state["master"]), "Missing optimizer state")
    for m in moments.values():
        require(m["step"].item() == updates, f"Wrong Adam clock at {step}")
        for k in ("exp_avg", "exp_avg_sq"):
            require(m[k].dtype == torch.float32 and torch.isfinite(m[k]).all(), f"Invalid Adam {k}")
    with file.open("rb") as f:
        digest = hashlib.file_digest(f, "sha256").hexdigest()
    if block:
        require(all(torch.equal(state["state"][k], tensor) for k, tensor in state["archive"][step].items()),
                "Current snapshot differs from published actor")
    return dict(step=step, updates=updates, versions=list(state["archive"]), sha256=digest,
                receipt=state.get("receipt"))


def verify_waves(records, config):
    require(config["mode"] == "train", "Expected train")
    start, stop, games = config["start_wave"], config["stop_at"], config["games"]
    require(len(records) == stop-start, "Missing waves")
    require(768 <= games <= 1024 and 128 <= config["batch"] <= 256, "Out-of-range batch")
    for wave, m in enumerate(records, start):
        require((m["wave"], m["actor"], m["step"], m["lag"], m["dropped"]) ==
                (wave, wave, wave+1, 0, 0), f"Version error at {wave}")
        if config.get("generalize"):
            mix = (1000,250,100,400,330) if config.get("joint_pool") else (1000,250,250,1000,750)
            if config.get("block"):
                tactics = m["tactics"]
                require(tactics["bid"]["n"] == 1600 and tactics["fixed"]["n"] == 350 and
                        not tactics["guarded"] and all(0<=int(v)<=12 for v in tactics["bid"]["hist"]),
                        "Out-of-range bid or intervention")
                from ppo import overnight_schedule, refinement_schedule
                start = config.get("refine_after")
                mix = (1000,300,100,300,240) if start is None else (1000,300,100,400,320)
                old = (300,240) if start is None else (500,400)
                require((m["history_seats"], m["history_learners"]) == old and
                        m["pressure_levels"] == [32,34,34], "Incorrect overnight cohort")
                if start is None:
                    require((m["lr"], m["ent_coef"]) == overnight_schedule(wave, config["waves"]), "Annealing drift")
                else:
                    horizon = config.get("anneal_waves") or config["waves"]
                    require((m["lr"], m["ent_coef"], m["bid_ent_coef"]) ==
                            refinement_schedule(min(wave,horizon-1), horizon, start), "Refinement schedule drift")
                    require(all(e["bid_rows"] == 1600 and all(math.isfinite(e[k]) for k in
                            ("bid_kl","play_kl","bid_entropy","play_entropy")) for e in m["epochs"]),
                            "Invalid bid diagnostics")
            require((m["games"], m["historical_games"], m["pressure_games"], m["random_seats"],
                     m["random_learners"]) == mix, "Bad mixed wave")
            require(0 <= m["masked_forced"] <= m["blocked_r1"]+m["blocked_r2"], "Invalid mask accounting")
        else:
            require(m["historical_games"] == games*3//10 and m["games"] == games, "Bad opponent ratio")
        require((config.get("block") and m["opponent"] == -2) or
                (config.get("joint_pool") and m["opponent"] == -1) or
                (0 <= m["opponent"] <= wave and m["opponent"] % 10 == 0), "Invalid historical version")
        n, epochs = m["rows"], m["epochs"]
        require(m["available"] == n < m["decisions"] and n >= 8192, "Lost rows")
        require(len(epochs) == (1 if epochs[0]["kl"] > .02 else 2), "Premature or missed stop")
        require(all(e["rows"] == n and e["minibatches"] == math.ceil(n/2048) for e in epochs),
                f"Incomplete epoch {wave}")
        require(m["optimized_rows"] == len(epochs)*n and
                m["minibatches"] == sum(e["minibatches"] for e in epochs), "Update count mismatch")
        for key in ("kl", "entropy", "value_mse", "grad_norm"):
            require(math.isfinite(m[key]) and math.isclose(m[key], statistics.mean(e[key] for e in epochs)),
                    f"Invalid {key} at {wave}")
        require(math.isfinite(m["first_kl"]), "Non-finite initial KL")


def coverage(directory, records):
    ids = {c["id"] for c in read(directory/"catalog.json")["cards"]}
    totals = {card: [0]*5 for card in sorted(ids)}
    observed = 0
    with (directory/"coverage.jsonl").open(encoding="utf-8") as stream:
        for m, line in zip(records, stream, strict=True):
            item = json.loads(line)
            cards = item["cards"]
            require(item.get("receipt") == m.get("receipt"), "Mixed checkpoint receipts")
            require(item["step"] == m["step"] and set(cards) == ids, "Wrong coverage wave or vocabulary")
            # Early logs counted inclusion and nonzero embedding gradients only.
            played = item.get("appearances")
            if played is not None:
                require(set(played) == ids, "Incomplete event counters")
                observed += m["games"]
            for card, (seats, generated, learners, updates) in cards.items():
                events = played[card] if played is not None else 0
                require(0 <= generated <= min(seats, 1000) and 0 <= learners <= min(seats, 2*m["games"]-m["historical_games"]-m["pressure_games"])
                        and 0 <= updates <= m["minibatches"] and 0 <= events <= m["games"], "Bad counters")
                for j, v in enumerate((seats, generated, learners, updates, events)):
                    totals[card][j] += v
    fields = ["seats", "generated", "learner", "nonzero_embedding_updates", "played_games"]
    result = dict(fields=fields, observed_games=observed, cards=totals)
    (directory/"card_totals.json").write_text(json.dumps(result, indent=2), "utf-8")
    return dict(vocabulary=len(ids), observed_games=observed, **{
        k: dict(covered=sum(v > 0 for v in values), minimum=min(values), median=statistics.median(values),
                maximum=max(values)) for k, values in zip(fields, zip(*totals.values()))})


def audit(directory, checkpoint_dir=None, prior_updates=0):
    config = read(directory/"config.json")["config"]
    totals = read(directory/"totals.json")
    records = [json.loads(s) for s in (directory/"metrics.jsonl").read_text("utf-8").splitlines()]
    verify_waves(records, config)
    counts = {k: sum(m[k] for m in records) for k in (
        "decisions", "games", "rows", "forced", "historical_games", "minibatches", "optimized_rows",
        "rounds3", "shortfalls", "dropped", "batches")}
    if config.get("generalize"):
        for key in ("pressure_games", "random_seats", "random_learners", "blocked_r1", "blocked_r2", "masked_forced"):
            counts[key] = sum(m[key] for m in records)
    for k in ("decisions", "games", "rows"):
        require(totals[k] == counts[k], f"Wrong {k} total")
    require(math.isclose(totals["dps"], counts["decisions"]/totals["seconds"]), "Wrong throughput")
    require(totals["gpu_samples"] == len(read(directory/"gpu.json")), "GPU sample count mismatch")
    milestones = {}
    if checkpoint_dir is not None:
        import torch
        torch.set_num_threads(2)
        for row in records:
            prior_updates += row["minibatches"]
            name = row.get("checkpoint", "")
            if name.startswith("games-"):
                milestones[name] = verify_checkpoint(checkpoint_dir/name, config, row["step"], prior_updates)
                require(milestones[name]["receipt"] == row.get("receipt"), "Mixed checkpoint and metrics")
    summary = dict(counts=counts, totals=totals, milestones=milestones,
                   epochs=sum(len(m["epochs"]) for m in records),
                   stopped_after_one=sum(len(m["epochs"]) == 1 for m in records),
                   max_first_kl=max(m["first_kl"] for m in records),
                   max_lag=max(m["lag"] for m in records),
                   opponents=sorted(set(m["opponent"] for m in records)),
                   anchor_games={str(v):sum(m["historical_games"] for m in records if m["opponent"]==v)
                                 for v in ((-2,-1,0) if config.get("block") else (-1,0))},
                   all_selfplay=counts["games"]-counts["historical_games"]-counts.get("pressure_games", 0),
                   update_s=sum(m["update_s"] for m in records), collect_s=sum(m["seconds"] for m in records),
                   batch_mean=counts["decisions"]/counts["batches"],
                   learning_rows_per_second=counts["rows"]/totals["seconds"],
                   waves_gpu_70=sum(m["gpu_avg"] >= 70 for m in records))
    if config.get("generalize"):
        summary["coverage"] = coverage(directory, records)
    (directory/"audit.json").write_text(json.dumps(summary, indent=2), "utf-8")
    print(json.dumps(summary, indent=2))
    return summary


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("directory", type=Path)
    parser.add_argument("--checkpoint-dir", type=Path)
    parser.add_argument("--prior-updates", type=int, default=0, help="Adam steps before a resumed segment")
    args = parser.parse_args()
    audit(args.directory, args.checkpoint_dir, args.prior_updates)
