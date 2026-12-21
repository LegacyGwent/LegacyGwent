"""Audit fixed standard BO3 pairs, including both seats' decision clocks. No learner imports."""
from collections import Counter
import hashlib
import json
import math
from pathlib import Path
import statistics
import sys

from evaluate import behavior, gap, rate, turns


def read(path):
    return json.loads(path.read_text("utf-8"))


def verify(matches, decks, mode, fixture):
    n = fixture["decks"]
    if (n != len(decks) or len(matches) != 2*n*n or len(matches) != fixture["games"]
            or fixture["ruleset"] != "standard" or fixture["bid"] != 1):
        raise ValueError("Incomplete standard paired fixture")
    for i, m in enumerate(matches):
        r = m["rounds"]
        if (m["mode"], m["id"], m["seed"], m["first"], m["starts"][0], m["deck"], m["opponent"],
            m["frozen"], m["fallbacks"]) != (mode, i, fixture["seed"][mode] + i//2, i % 2, i % 2,
                                             decks[i//(2*n)]["name"], decks[i//2 % n]["name"], -1, None):
            raise ValueError(f"Fixture mismatch {i}")
        bids = sorted((t["seat"], t["menu"]) for t in m["trace"] if t["isBid"])
        # Menu indices start at Balance.ComparePointMin = -5.
        if bids != [(0, 6), (1, 6)] or len(m["trace"]) != m["step"] + m["local"]:
            raise ValueError(f"Missing decision or unexpected bid in BO3 {i}")
        deltas = [a-b for a, b in zip(m["score0"][:r], m["score1"][:r])]
        w, l = sum(d >= 0 for d in deltas), sum(d <= 0 for d in deltas)
        if len(deltas) != r or r not in (2, 3) or max(w, l) != 2 or (w > l) - (w < l) != m["result0"]:
            raise ValueError(f"Score mismatch {i}")


def split(matches):
    return dict(total=rate(matches), first=rate([m for m in matches if m["first"] == 0]),
                second=rate([m for m in matches if m["first"] == 1]))


def paired_interval(matches):
    """Approximate 95% CI for raw wins, clustering two coin orders on each seed."""
    pairs = [sum(m["result0"] > 0 for m in matches[i:i+2]) / 2 for i in range(0, len(matches), 2)]
    center = statistics.mean(pairs)
    half = 1.96 * statistics.stdev(pairs) / math.sqrt(len(pairs))
    return [round(100 * max(0., center-half), 2), round(100 * min(1., center+half), 2)]


def fraction(num, den):
    return dict(n=num, of=den, pct=round(100 * num / den, 3) if den else None)


def diagnostics(matches, seat):
    # 16.8% in the previous PvE report counted games. Keep that denominator and
    # also report conditional rates. A row effect flag is not a counterfactual.
    counts = Counter()
    lead = Counter()
    sign = 1 if seat == 0 else -1
    for m in matches:
        r2, r3 = turns(m, 2), turns(m, 3)
        at_risk = [t for t in r2 if t["seat"] == seat and t["passed"] and t["my"] > t["enemy"]]
        extra = [t for t in at_risk if t["choice"] == "Card"]
        counts.update(games=1, eligible_games=int(bool(at_risk)), extra_games=int(bool(extra)),
                      opportunities=len(at_risk), extra=len(extra),
                      without_row_effect=sum(t.get("ongoing") is False for t in at_risk),
                      extra_without_row_effect=sum(t.get("ongoing") is False for t in extra))
        if not r2:
            counts["missing_r2_turn"] += 1
            continue
        if sign * gap(r2[0]) <= 0:
            continue
        lead["r2_lead"] += 1
        if m["rounds"] == 2:
            lead["ended_in_two"] += 1
            lead["won_in_two"] += int(sign * m["result0"] > 0)
            continue
        if not r3:
            lead["missing_r3_turn"] += 1
            continue
        still_up = sign * gap(r3[0]) > 0
        second = m["starts"][2] != seat
        last = next((t["seat"] for t in reversed(r3) if t["choice"] == "Card"), None)
        lead.update(reached_r3=1, cards=int(still_up), second=int(second), both=int(still_up and second),
                    either=int(still_up or second), last_play=int(last == seat),
                    won=int(sign * m["result0"] > 0))
    return dict(counts=dict(counts), overplay_per_game=fraction(counts["extra_games"], counts["games"]),
                overplay_per_eligible_game=fraction(counts["extra_games"], counts["eligible_games"]),
                overplay_per_decision=fraction(counts["extra"], counts["opportunities"]),
                without_row_effect=fraction(counts["extra_without_row_effect"], counts["without_row_effect"]),
                carry=dict(lead), retention={k: fraction(lead[k], lead["reached_r3"])
                    for k in ("cards", "second", "both", "either", "last_play", "won")})


def canonical_digest(matches):
    h = hashlib.sha256()
    for match in matches:
        data = {k: v for k, v in match.items() if k != "table"}
        h.update(json.dumps(data, sort_keys=True, separators=(",", ":")).encode() + b"\n")
    return h.hexdigest()


def audit(directory):
    fixture = read(Path(__file__).with_name("fair.json"))
    config = read(directory / "config.json")
    mode = config["config"]["mode"]
    pin = "v240_sha256" if config["config"].get("reference240") else "reference_sha256"
    if mode == "versus" and config["sha256"]["rival"] != fixture[pin]:
        raise ValueError("Unexpected generation reference")
    pool = read(directory / "pool.json")
    if pool != read(Path(__file__).with_name("ai-deck-pool.json")):
        raise ValueError("Deck pool changed")
    decks = pool["decks"]
    matches = read(directory / "wave.json")["matches"]
    verify(matches, decks, mode, fixture)
    summary = dict(mode=mode, sha256=config["sha256"], all=split(matches), paired_ci95=paired_interval(matches),
                   actor=diagnostics(matches, 0), opponent=diagnostics(matches, 1), behavior=behavior(matches),
                   record_sha256=canonical_digest(matches), shortfalls=sum(len(m["shortfalls"]) for m in matches),
                   per_deck={d["name"]: split([m for m in matches if m["deck"] == d["name"]]) for d in decks})
    (directory / "results.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), "utf-8")
    print(mode, summary["all"]["total"], summary["paired_ci95"], summary["actor"]["overplay_per_game"])
    return summary


if __name__ == "__main__":
    for path in sys.argv[1:]:
        audit(Path(path))
