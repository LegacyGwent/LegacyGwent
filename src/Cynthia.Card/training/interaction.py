"""Functional niches derived from ordinary, localized standard card metadata."""
from collections import Counter, defaultdict
import re


TECH = ("spy_draw", "tall_removal", "seize", "lock", "reset")
NICHES = (*TECH, "lock_package", "nova_pairs")


def effects(card):
    text = card.get("info") or ""
    result = set()
    if re.match(r"间谍[、。]", text) and re.search(r"抽(?:取)?[0-9]", text):
        result.add("spy_draw")
    if re.search(r"摧毁[^。；]{0,18}所有最强的单位|摧毁1个敌军单位", text):
        result.add("tall_removal")
    if "魅惑" in text:
        result.add("seize")
    if re.search(r"改变[^。；]{0,36}锁定状态", text) and "改变自身的锁定状态" not in text:
        result.add("lock")
    if re.search(r"重置(?:单排|所有|一个|[0-9]+个)", text):
        result.add("reset")
    if re.search(r"(?:被|处于)锁定[^。；]*(?:生成|增益|减少|伤害)|若[^。；]*锁定[^。；]*(?:伤害|摧毁)|每当[^。；]*锁定|摧毁[^。；]*处于锁定状态", text):
        result.add("lock_payoff")
    if "每张铜色牌在起始牌组中刚好有2张" in text:
        result.add("nova")
    return result


class InteractionCatalog:
    def __init__(self, cards):
        self.cards = {c["id"]: c for c in cards}
        self.effects = {c["id"]: effects(c) for c in cards}
        self.pools = defaultdict(set)
        for card_id, features in self.effects.items():
            for feature in features:
                self.pools[feature].add(card_id)

    def axes(self, deck):
        # A shared support tag (e.g. locks) spans different engines. Count
        # repeated payoff identities, plus global deck-building conditions.
        matches = self.matches(deck)
        result = set()
        if "nova_pairs" in matches:
            result.add("nova_pairs")
        if "lock_package" in matches:
            counts = Counter(deck["deck"])
            result.update("lock:" + k for k in self.pools["lock_payoff"] if counts[k] >= 2)
        return result

    def matches(self, deck):
        counts = Counter(deck["deck"])
        ids = set(counts) | {deck["leader"]}
        result = {name: ids & self.pools[name] for name in TECH}
        payoff = ids & self.pools["lock_payoff"]
        # A package needs a lock source and a distinct card that benefits from it.
        if any(a != b for a in result["lock"] for b in payoff):
            result["lock_package"] = result["lock"] | payoff
        copper = {card_id: n for card_id, n in counts.items() if self.cards[card_id]["group"] == "Copper"}
        nova = ids & self.pools["nova"]
        if nova and copper and all(n == 2 for n in copper.values()):
            result["nova_pairs"] = nova | copper.keys()
        return {name: values for name, values in result.items() if values}


def audit(decks, cards):
    """Count deck incidence (not copies or resolved in-match effects)."""
    catalog = InteractionCatalog(cards)
    by_faction = defaultdict(list)
    all_features = (*NICHES, "nova_card")
    rows = []
    for d in decks:
        row = catalog.matches(d)
        nova = set(d["deck"]) & catalog.pools["nova"]
        if nova:
            row["nova_card"] = nova
        rows.append(row)
        by_faction[d["faction"]].append(row)

    def summarize(rows, faction=None):
        result = {}
        for name in all_features:
            matches = [r[name] for r in rows if name in r]
            counts = Counter(card_id for ids in matches for card_id in ids)
            # Include unused techs explicitly so zero exposure is visible.
            eligible = catalog.pools[name]
            if name in ("nova_card", "nova_pairs"):
                eligible = catalog.pools["nova"]
            elif name == "lock_package":
                eligible = catalog.pools["lock"] | catalog.pools["lock_payoff"]
            for card_id in eligible:
                if faction is None or catalog.cards[card_id]["faction"] in (faction, "Neutral"):
                    counts.setdefault(card_id, 0)
            result[name] = {
                "decks": len(matches), "share": len(matches) / len(rows) if rows else 0,
                "cards": {card_id: {"name": catalog.cards[card_id].get("name", card_id),
                                    "decks": n, "share": n / len(rows) if rows else 0}
                          for card_id, n in sorted(counts.items())},
            }
        return {"decks": len(rows), "categories": result}

    return dict(summarize(rows), byFaction={f: summarize(rs, f) for f, rs in sorted(by_faction.items())})


def exploration_prefix(ordered, catalog, per_niche, *, rank_limit=None):
    """Interleave a small number of independently ranked candidates per niche."""
    queues = {name: [] for name in NICHES}
    for d in ordered[:rank_limit]:
        for name in catalog.matches(d):
            if name in queues and len(queues[name]) < per_niche:
                queues[name].append(d)
        if all(len(q) >= per_niche for q in queues.values()):
            break
    return [queues[name][i] for i in range(per_niche) for name in NICHES if i < len(queues[name])]
