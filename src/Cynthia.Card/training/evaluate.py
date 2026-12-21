"""Audit the complete paired blind fixture. Never called by the learner."""
import collections
import json
from pathlib import Path
import sys


def rate(rows):
    wins = sum(m["result0"] > 0 for m in rows)
    draws = sum(m["result0"] == 0 for m in rows)
    return dict(n=len(rows), wins=wins, draws=draws, losses=len(rows) - wins - draws,
                pct=round(100 * wins / len(rows), 2) if rows else None)


def turns(game, round_id):
    return [x for x in game["trace"] if x["kind"] == "Turn" and x["round"] == round_id]


def gap(turn):
    return (turn["hand"] - turn["other"]) * (1 if turn["seat"] == 0 else -1)


def behavior(matches):
    counts = collections.Counter()
    groups = collections.defaultdict(list)
    for m in matches:
        r1, r2, r3 = (turns(m, k) for k in (1, 2, 3))
        passed = next((x for x in r1 if x["seat"] == 0 and x["choice"] == "Pass"), None)
        if passed:
            counts["r1_pass"] += 1
            counts["r1_pass_after_opponent" if passed["passed"] else "r1_pass_first"] += 1
            if not passed["passed"] and passed["my"] < passed["enemy"]:
                counts["r1_pass_behind"] += 1
                if r2 and gap(r2[0]) > 0:
                    counts["r1_pass_behind_then_up_cards"] += 1
            if not any(x["seat"] == 0 and x["choice"] == "Card" for x in r1):
                counts["r1_zero_plays"] += 1
        else:
            counts["r1_no_voluntary_pass"] += 1
        if m["score0"][0] > m["score1"][0]:
            counts["r1_won"] += 1
            own = sum(t["seat"] == 0 and t["choice"] == "Card" for t in r2)
            other = sum(t["seat"] == 1 and t["choice"] == "Card" for t in r2)
            if r2 and r2[0]["seat"] == 0 and r2[0]["choice"] == "Pass":
                groups["r2_dry"].append(m)
            if own >= 2 and other >= 2:
                groups["r2_contested"].append(m)
        if m["rounds"] == 3:
            groups["r3"].append(m)
            groups["r3_first" if m["starts"][2] == 0 else "r3_second"].append(m)
            last = next((t for t in reversed(r3) if t["choice"] == "Card"), None)
            if last and last["seat"] == 0:
                groups["r3_last_play"].append(m)
            if r3 and gap(r3[0]) > 0:
                groups["r3_hand_lead"].append(m)
    return {**counts, **{k: rate(groups[k]) for k in ("r2_dry", "r2_contested", "r3", "r3_first",
                                                     "r3_second", "r3_last_play", "r3_hand_lead")}}


def evaluate(directory):
    fixture = json.loads(Path(__file__).with_name("blind.json").read_text("utf-8"))
    config = json.loads((directory / "config.json").read_text("utf-8"))["config"]
    if config["mode"] != "eval":
        raise ValueError("Expected the optional PvE fixture")
    if not config.get("legacy_boss", True):
        fixture["seed"] = json.loads(Path(__file__).with_name("fair.json").read_text("utf-8"))["boss_seed"]
    matches = json.loads((directory / "wave.json").read_text("utf-8"))["matches"]
    decks = json.loads((directory / "pool.json").read_text("utf-8"))["decks"]
    if len(matches) != fixture["games"]:
        raise ValueError("Incomplete blind set")
    for i, match in enumerate(matches):
        if (match["id"], match["seed"], match["first"], match["opponent"], match["deck"]) != (
                i, fixture["seed"] + i // 2, i % 2, fixture["opponents"][i // 2 % 6], decks[i // 12 % 30]["name"]):
            raise ValueError(f"Fixture mismatch {i}")
        r = match["rounds"]
        deltas = [a-b for a, b in zip(match["score0"][:r], match["score1"][:r])]
        w, l = sum(d >= 0 for d in deltas), sum(d <= 0 for d in deltas)
        if r not in (2, 3) or max(w, l) != 2 or (w > l) - (w < l) != match["result0"]:
            raise ValueError(f"Score mismatch {i}")

    def split(group):
        return dict(total=rate(group), first=rate([m for m in group if m["first"] == 0]),
                    second=rate([m for m in group if m["first"] == 1]))

    summary = {key: split([m for m in matches if m["opponent"] == key]) for key in fixture["opponents"]}
    summary["seed"] = fixture["seed"]
    summary["ai1-5"] = split([m for m in matches if m["opponent"].startswith("ai")])
    summary["all"] = split(matches)
    summary["fallbacks"] = dict(collections.Counter(s for m in matches for s in m["reasons"]))
    summary["fallback_games"] = sum(bool(m["fallbacks"]) for m in matches)
    summary["no_fallback"] = split([m for m in matches if not m["fallbacks"]])
    summary["behavior"] = behavior(matches)
    summary["per_deck"] = {deck["name"]: split([m for m in matches if m["deck"] == deck["name"]])
                           for deck in decks}
    print(json.dumps(summary, ensure_ascii=False, indent=2))
    (directory / "blind-results.json").write_text(json.dumps(summary, indent=2, ensure_ascii=False), "utf-8")


if __name__ == "__main__":
    evaluate(Path(sys.argv[1]))
