from collections import Counter
import unittest

from interaction import InteractionCatalog, audit, exploration_prefix
from qd_variation import variations


def card(card_id, group, info="", faction="M"):
    return dict(id=card_id, name=card_id, group=group, info=info, faction=faction)


class InteractionTests(unittest.TestCase):
    def setUp(self):
        self.cards = [card(f"{g}{i}", g) for g in ("Gold", "Silver", "Copper", "Leader") for i in range(24)]
        self.cards += [card("nova", "Gold", "若每张铜色牌在起始牌组中刚好有2张，则基础战力变为22点。", "Neutral"),
                       card("lock", "Copper", "改变1个单位的锁定状态。若为敌军单位，则对它造成4点伤害。"),
                       card("payoff", "Copper", "若目标处于锁定状态，则伤害变为7点。"),
                       card("draw", "Silver", "间谍、力竭。抽2张牌。保留1张，将另1张置于牌组底端。"),
                       card("fake_spy", "Silver", "从牌组打出1张非间谍单位牌，然后抽1张牌。"),
                       card("reset_self", "Copper", "重置自身。"),
                       card("reset", "Silver", "重置1个敌军单位。"),
                       card("ig", "Gold", "若对方某排总战力不低于25点，则摧毁其上所有最强的单位。"),
                       card("seize", "Gold", "魅惑1个战力不高于8点的敌军铜色/银色单位。"),
                       card("foreign", "Silver", "间谍、力竭。抽2张牌。", "F")]
        self.parent = dict(leader="Leader0", faction="M", deck=[f"{g}{i}" for g,n in
                           (("Gold",4),("Silver",6),("Copper",15)) for i in range(n)])

    def test_functional_audit(self):
        catalog = InteractionCatalog(self.cards)
        self.assertNotIn("fake_spy", catalog.pools["spy_draw"])
        self.assertNotIn("reset_self", catalog.pools["reset"])
        copper = [f"Copper{i}" for i in range(7)] + ["payoff"]
        valid = dict(self.parent, deck=["nova","ig","seize","Gold0","draw","reset"] +
                     [f"Silver{i}" for i in range(4)] + [c for c in copper for _ in range(2)])
        valid["deck"][-1] = "lock"
        invalid = valid.copy()
        valid = dict(valid, deck=valid["deck"][:-2] + ["lock","lock"])
        self.assertIn("nova_pairs", catalog.matches(valid))
        self.assertNotIn("nova_pairs", catalog.matches(invalid))
        self.assertIn("lock_package", catalog.matches(invalid))
        result = audit([valid, invalid], self.cards)
        self.assertEqual(result["categories"]["nova_card"]["decks"], 2)
        self.assertEqual(result["categories"]["nova_pairs"]["share"], .5)
        self.assertEqual(result["byFaction"]["M"]["categories"]["seize"]["cards"]["seize"]["decks"], 2)
        self.assertIn(valid, exploration_prefix([valid, invalid], catalog, 1))

    def test_legal_functional_operators(self):
        catalog = InteractionCatalog(self.cards)
        proposals = variations([self.parent], self.cards, 400, 875, deep=True)
        self.assertEqual(proposals, variations([self.parent], self.cards, 400, 875, deep=True))
        self.assertEqual(len({(d["leader"], tuple(sorted(d["deck"]))) for d in proposals}), 400)
        operators = Counter(d["operator"] for d in proposals)
        for name in ("nova_pairs", "lock_package", "interaction_tech"):
            self.assertGreater(operators[name], 0)
        for d in proposals:
            self.assertNotIn("foreign", d["deck"])
            self.assertTrue(25 <= len(d["deck"]) <= 40)
            if d["operator"] in ("nova_pairs", "lock_package"):
                self.assertIn(d["operator"], catalog.matches(d))
            if d["operator"] == "interaction_tech":
                self.assertEqual((Counter(d["deck"]) - Counter(self.parent["deck"])).total(), 1)
                self.assertTrue(catalog.matches(d))


if __name__ == "__main__":
    unittest.main()
