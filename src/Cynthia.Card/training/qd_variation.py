"""Produce legal, distinct deck proposals using only the local card catalog and parents."""

from collections import Counter, defaultdict
from itertools import combinations
import random

from interaction import InteractionCatalog, TECH


GROUPS = ("Gold", "Silver", "Copper")
LIMITS = {"Gold": 1, "Silver": 1, "Copper": 3}


def variations(parents, cards, count, seed, *, deep=False):
    """Generate candidates; archive admission and diversity gates belong to the caller."""
    if count < 0:
        raise ValueError("Negative candidate count")
    if count == 0:
        return []
    if not parents:
        raise ValueError("At least one parent is required")

    rng = random.Random(seed)
    faction = parents[0]["faction"]
    catalog = {card["id"]: card for card in cards}
    pools = {
        group: sorted(
            card_id for card_id, card in catalog.items()
            if card["group"] == group and (
                card["faction"] == faction or (group != "Leader" and card["faction"] == "Neutral")
            )
        )
        for group in (*GROUPS, "Leader")
    }
    legal = {group: set(ids) for group, ids in pools.items()}
    if not pools["Leader"] or len(pools["Gold"]) < 4 or len(pools["Silver"]) < 6 or len(pools["Copper"]) < 5:
        raise ValueError(f"Insufficient standard card catalog for {faction}")

    interactions = InteractionCatalog(cards)
    playable = set().union(*(legal[g] for g in GROUPS))
    tech_pools = {name: sorted(interactions.pools[name] & playable) for name in TECH}
    tech_pools = {name: ids for name, ids in tech_pools.items() if ids}
    lock_sources = sorted(interactions.pools["lock"] & playable)
    lock_payoffs = sorted(interactions.pools["lock_payoff"] & playable)
    nova_cards = sorted(interactions.pools["nova"] & legal["Gold"])

    def key(leader, deck):
        return leader, tuple(sorted(deck))

    support = Counter()
    together = defaultdict(Counter)
    tags = {card_id: set(card.get("tags") or ()) for card_id, card in catalog.items()}
    rank_weights = [1 / (rank + 1) ** 0.5 for rank in range(len(parents))]
    seen = set()
    for parent, weight in zip(parents, rank_weights):
        if parent["faction"] != faction or parent["leader"] not in legal["Leader"]:
            raise ValueError("Invalid parent faction or leader")
        deck = parent["deck"]
        counts = Counter(deck)
        if any(card_id not in catalog or catalog[card_id]["group"] not in GROUPS or
               card_id not in legal[catalog[card_id]["group"]] or
               copies > LIMITS[catalog[card_id]["group"]] for card_id, copies in counts.items()):
            raise ValueError("Parent contains an illegal card or too many copies")
        if not 25 <= len(deck) <= 40 or sum(counts[c] for c in legal["Gold"]) != 4 or sum(counts[c] for c in legal["Silver"]) != 6:
            raise ValueError("Parent violates standard deck size or rarity limits")
        seen.add(key(parent["leader"], deck))
        ids = sorted(counts)
        for card_id in ids:
            support[card_id] += weight
        for left, right in combinations(ids, 2):
            together[left][right] += weight
            together[right][left] += weight

    def parent_choice():
        return rng.choices(parents, weights=rank_weights, k=1)[0]

    def cards_of(deck, group):
        return [card_id for card_id in deck if card_id in legal[group]]

    def choose_card(options, context, preferred=()):
        # Keep a random exploration path and bound the work per card selection.
        if not context or rng.random() < 0.30:
            return rng.choice(options)
        candidates = rng.sample(options, min(12, len(options)))
        anchors = rng.sample(sorted(set(context)), min(6, len(set(context))))
        preferred = set(preferred)
        weights = []
        for card_id in candidates:
            cooccurrence = sum(
                together.get(card_id, {}).get(anchor, 0) / max(1, support[anchor])
                for anchor in anchors
            ) / len(anchors)
            shared_tags = sum(
                len(tags[card_id] & tags[anchor]) / max(1, len(tags[card_id] | tags[anchor]))
                for anchor in anchors
            ) / len(anchors)
            weights.append(1 + 5 * cooccurrence + shared_tags + (2 if card_id in preferred else 0))
        return rng.choices(candidates, weights=weights, k=1)[0]

    def repair(deck, size, preferred=(), protected=()):
        """All operators share the same copy limits and exact rarity quotas."""
        quotas = {"Gold": 4, "Silver": 6, "Copper": size - 10}
        result = []
        copies = Counter()
        for group in GROUPS:
            target = quotas[group]
            group_cards = cards_of(deck, group)
            rng.shuffle(group_cards)
            group_cards.sort(key=lambda card_id: card_id not in protected)
            retained = 0
            for card_id in group_cards:
                if retained == target:
                    break
                if copies[card_id] < LIMITS[group]:
                    result.append(card_id)
                    copies[card_id] += 1
                    retained += 1
            while retained < target:
                available = [card_id for card_id in pools[group] if copies[card_id] < LIMITS[group]]
                if not available:
                    raise ValueError(f"Cannot fill {group} slots to build a {size}-card deck")
                card_id = choose_card(available, result, preferred)
                result.append(card_id)
                copies[card_id] += 1
                retained += 1
        return result

    def swap(deck, changes, protected=()):
        deck = list(deck)
        for _ in range(changes):
            indices = [index for index, card_id in enumerate(deck) if card_id not in protected]
            if not indices:
                break
            index = rng.choice(indices)
            old = deck.pop(index)
            group = catalog[old]["group"]
            copies = Counter(deck)
            available = [card_id for card_id in pools[group] if card_id != old and copies[card_id] < LIMITS[group]]
            deck.append(choose_card(available, deck) if available else old)
        return deck

    def copper_axis(donor):
        copper = cards_of(donor["deck"], "Copper")
        copies = Counter(copper)
        remaining = sorted(copies)
        if not remaining:
            return []
        first = rng.choices(remaining, weights=[copies[c] for c in remaining], k=1)[0]
        selected = [first]
        remaining.remove(first)
        for _ in range(min(len(remaining), rng.choice((1, 2)))):
            choice = choose_card(remaining, selected)
            selected.append(choice)
            remaining.remove(choice)
        # Give the donor's related core multiple copies, retaining an existing triple.
        return [card_id for card_id in selected for _ in range(max(2, copies[card_id]))]

    def crossover(base, donor, size):
        result = []
        for group, target in (("Gold", 4), ("Silver", 6), ("Copper", size - 10)):
            left, right = cards_of(base["deck"], group), cards_of(donor["deck"], group)
            rng.shuffle(left)
            rng.shuffle(right)
            left_count = round(target * rng.uniform(0.35, 0.65))
            result.extend(left[:left_count])
            result.extend(right[:target - left_count])
        return repair(result, size, donor["deck"])

    def size_for(base):
        # Most proposals use 25 cards; occasional larger decks explore legal size.
        return 25 if rng.random() < 0.85 else min(40, max(26, len(base["deck"]) + rng.choice((-1, 0, 1, 2))))

    operators = ("rarity_swap", "copper_axis", "elite_crossover", "leader_swap", "size_shift", "wide_recombine")
    weights = (32, 20, 18, 7, 8, 15)
    if deep:
        operators += ("single_tech", "core_transfer")
        weights = (14, 14, 16, 6, 5, 10, 14, 21)
        if tech_pools:
            operators += ("interaction_tech",)
            weights += (12,)
        if any(a != b for a in lock_sources for b in lock_payoffs):
            operators += ("lock_package",)
            weights += (6,)
        if nova_cards and len(pools["Copper"]) >= 8:
            operators += ("nova_pairs",)
            weights += (8,)
    candidates = []
    attempts = 0
    consecutive_duplicates = 0
    while len(candidates) < count:
        attempts += 1
        if attempts > max(1000, 40 * count):
            raise ValueError(f"Only {len(candidates)} distinct proposals possible in the attempt budget")
        operator = "wide_recombine" if consecutive_duplicates >= 5 else rng.choices(operators, weights=weights, k=1)[0]
        base, donor = parent_choice(), parent_choice()
        if donor is base:
            alternatives = [parent for parent in parents if parent is not base]
            if alternatives:
                donor = rng.choice(alternatives)
        leader, size = base["leader"], size_for(base)
        deck = repair(base["deck"], size)
        if operator == "single_tech":
            # Exactly one substitution, keeping the deck size and leader.
            deck = swap(base["deck"], 1)
        elif operator == "interaction_tech":
            # A functional tech test against the same parent, including cards
            # for which current co-occurrence support is sparse.
            options = [ids for ids in tech_pools.values() if any(c not in base["deck"] for c in ids)]
            if not options:
                continue
            card_id = rng.choice([c for c in rng.choice(options) if c not in base["deck"]])
            deck = list(base["deck"])
            old = rng.choice(cards_of(deck, catalog[card_id]["group"]))
            deck.remove(old)
            deck.append(card_id)
        elif operator == "lock_package":
            source = rng.choice([c for c in lock_sources if any(p != c for p in lock_payoffs)])
            payoff = rng.choice([p for p in lock_payoffs if p != source])
            bundle = [source, payoff]
            deck = repair([c for c in deck if c not in bundle] + bundle, size, bundle, set(bundle))
        elif operator == "nova_pairs":
            # The effect requires every bronze identity to occur exactly twice.
            # Retain a variable core from the actual parents and explore the
            # minimum legal even size as well as larger paired decks.
            size = min(40, 10 + 2 * len(pools["Copper"]), size + size % 2)
            nova = rng.choice(nova_cards)
            bronze_count = (size - 10) // 2
            available = pools["Copper"].copy()
            parent_copper = Counter(cards_of(base["deck"], "Copper"))
            core = []
            while len(core) < bronze_count:
                preferred = [c for c in available if c in parent_copper]
                if preferred and rng.random() < .75:
                    choice = rng.choices(preferred, weights=[parent_copper[c] for c in preferred], k=1)[0]
                else:
                    choice = choose_card(available, core, cards_of(donor["deck"], "Copper"))
                available.remove(choice)
                core.append(choice)
            deck = repair([c for c in deck if c not in legal["Copper"] and c != nova] +
                          [nova] + [c for c in core for _ in range(2)], size, protected={nova, *core})
        elif operator == "core_transfer":
            # Preserve a donor package across rarity boundaries. Estimate support
            # from this population alone, no fixed card/leader recommendations.
            axis = copper_axis(donor)
            bundle = axis.copy()
            for group in ("Gold", "Silver"):
                options = sorted(set(cards_of(donor["deck"], group)))
                for _ in range(rng.randint(1, 2)):
                    item = choose_card(options, bundle)
                    options.remove(item)
                    bundle.append(item)
            deck = repair([c for c in deck if c not in bundle] + bundle,
                          size, donor["deck"], set(bundle))
            if rng.random() < .5:
                leader = donor["leader"]
        elif operator == "rarity_swap":
            deck = swap(deck, rng.choice((1, 1, 2, 3, 5, 10)))
        elif operator == "copper_axis":
            axis = copper_axis(donor)
            kept = [card_id for card_id in deck if card_id not in axis]
            deck = repair(kept + axis, size, donor["deck"], set(axis))
            deck = swap(deck, rng.choice((0, 1, 2)), set(axis))
        elif operator == "elite_crossover":
            deck = crossover(base, donor, size)
        elif operator == "leader_swap":
            other_leaders = [card_id for card_id in pools["Leader"] if card_id != leader]
            if other_leaders:
                leader = rng.choice(other_leaders)
            deck = swap(deck, rng.choice((0, 1, 2)))
        elif operator == "size_shift":
            parent_size = len(base["deck"])
            if parent_size > 25 and rng.random() < 0.7:
                size = 25
            else:
                size = rng.choice([n for n in range(26, 41) if n != parent_size] if rng.random() < 0.15
                                  else [n for n in range(25, 30) if n != parent_size])
            deck = repair(base["deck"], size)
            deck = swap(deck, rng.choice((0, 1, 2)))
        else:
            # A donor core and a few elite cards retain a reason to play together,
            # while much of the list is rebuilt from the complete faction pool.
            axis = copper_axis(base)
            core = axis.copy()
            for group in ("Gold", "Silver"):
                elite = sorted(set(cards_of(donor["deck"], group)))
                core.extend(rng.sample(elite, min(len(elite), rng.choice((1, 2)))))
            deck = repair(core, size, base["deck"], set(axis))
            if rng.random() < 0.15:
                leader = rng.choice(pools["Leader"])

        identity = key(leader, deck)
        if identity in seen:
            consecutive_duplicates += 1
            continue
        consecutive_duplicates = 0
        seen.add(identity)
        if not (25 <= len(deck) <= 40 and len(cards_of(deck, "Gold")) == 4 and len(cards_of(deck, "Silver")) == 6 and
                all(copies <= LIMITS[catalog[card_id]["group"]] for card_id, copies in Counter(deck).items())):
            raise AssertionError("Variation did not satisfy shared deck constraints")
        rng.shuffle(deck)
        candidates.append({
            "name": f"Variation{seed & 0xffffffff:08x}{len(candidates):06d}",
            "faction": faction,
            "leader": leader,
            "style": base.get("style") or operator,
            "deck": deck,
            "operator": operator,
        })
    return candidates
