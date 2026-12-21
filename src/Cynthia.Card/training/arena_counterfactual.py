"""Post-gate mirror interventions. Offline only, with unchanged fixtures. Never save modified weights."""
import json
import sys
from pathlib import Path
import numpy as np
import torch

import arena_exam as exam
import runner


def run(root, actor):
    meta = exam.read(root/"manifest.json")
    results = exam.read(root/"mirror/results.json")
    exam.require(results["all"]["total"]["wins"] < 240, "Counterfactuals are for failed gates only")
    exam.require(meta["actor_sha256"] == exam.sha(actor), "Wrong endpoint")
    dll = root/"build/bin/Cynthia.Card.Collector/release"/runner.DLL.name
    exam.require(meta["binary"] == exam.sha(dll), "Wrong evaluation binary")
    for path, digest in exam.HASHES.items():
        exam.require(exam.sha(path) == digest, "Changed exam input")
    base = exam.read(root/"mirror/wave.json")["matches"]
    endpoint = torch.load(actor, map_location="cpu", weights_only=True)
    ids = endpoint["signature"]["ids"]
    net = exam.EntityNet(len(ids)+1).cuda().eval().bfloat16()
    net.load_state_dict(endpoint["state"])
    original = runner.process_batch
    report = {}
    for label in ("delay", "r1", "r2", "both", "reset_unseen"):
        directory = root/("cf-"+label)
        changed = set()
        if label == "reset_unseen":
            # Defined only by the original internal 30, before considering any exam deck.
            decks = exam.read(exam.HERE/"ai-deck-pool.json")["decks"]
            known = {card for d in decks for card in [d["leader"], *d["deck"]]}
            eligible = {c["id"] for c in exam.read(root/"catalog.json")["cards"]}
            indices = [1+i for i, card in enumerate(ids) if card in eligible-known]
            old = torch.load(exam.CHECKPOINT, map_location="cpu", weights_only=True)
            exam.require(endpoint["signature"] == old["signature"], "Mismatched vocabulary")
            with torch.no_grad():
                net.card.weight[indices] = old["state"]["card.weight"][indices].cuda()

        def intervene(buf, header, model, learner, greedy, rival):
            exam.require(learner is None and greedy and rival is None, "Diagnostics are inference only")
            _, _, slot, _, n, e, a, _ = header
            info, x, y, reply = runner.arrays(buf, slot, n, e, a)
            g = x[:, 0]
            lead = np.rint(50*g[:, 11])
            mask1 = (g[:, 3] == 1) & (lead < 35) & (label in ("delay", "r1", "both"))
            mask2 = ((g[:, 4] == 1) & (g[:, 6] == 1) & (g[:, 7] == 0) &
                     ((lead < 45) | (g[:, 13] > 0)) & (label in ("r2", "both")))
            eligible = np.flatnonzero((info[:, 3] == 0) & (g[:, 12] == 0) & (mask1 | mask2))
            if label == "delay":
                original(buf, header, model, learner, greedy, rival)
            for i in eligible:
                game = int(info[i, 1])
                options = np.flatnonzero((y[i, :, 1] == 1) & (x[i, y[i, :, 0].astype(int), 1] == 21))
                if not len(options):
                    continue
                if label == "delay" and (game in changed or reply[i, 6] != options[0]):
                    continue
                exam.require(len(options) == 1 and y[i, :, 1].sum() >= 2, "No legal alternative")
                changed.add(game)
                y[i, options[0], 1] = 0
            original(buf, header, model, learner, greedy, rival)

        runner.process_batch = intervene
        try:
            exam.run(dll, net, "mirror", directory, False)
        finally:
            runner.process_batch = original
        matches = exam.read(directory/"wave.json")["matches"]
        flips = []
        for b, m in zip(base, matches, strict=True):
            exam.require((b["seed"], b["first"], b["id"]) == (m["seed"], m["first"], m["id"]), "Unpaired")
            if b["trace"] != m["trace"] and label != "reset_unseen":
                first, alt = next((x, y) for x, y in zip(b["trace"], m["trace"]) if x != y)
                exam.require(first["seat"] == alt["seat"] == 0 and first["choice"] == "Pass"
                             and alt["choice"] == "Card" and not first["passed"], "Unexpected divergence")
            if b["result0"] != m["result0"]:
                flips.append([b["id"], b["result0"], m["result0"]])
        report[label] = dict(flips=flips, interventions=len(changed))
        (root/"counterfactuals.json").write_text(json.dumps(report, indent=2), "utf-8")


if __name__ == "__main__":
    run(Path(sys.argv[1]), Path(sys.argv[2]))
