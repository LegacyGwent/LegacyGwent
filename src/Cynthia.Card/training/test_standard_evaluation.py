import unittest
from copy import deepcopy

from standard_evaluation import canonical_digest, diagnostics, paired_interval, verify


def turn(r, seat, choice, passed=False, my=2, enemy=1, hand=6, other=5):
    return dict(kind="Turn", round=r, seat=seat, choice=choice, passed=passed, my=my,
                enemy=enemy, hand=hand, other=other, ongoing=False, isBid=False)


class StandardTests(unittest.TestCase):
    def test_different_denominators_and_physical_seats(self):
        matches = [
            dict(result0=1, rounds=3, starts=[0, 1, 1], trace=[
                turn(2, 1, "Pass", hand=4, other=5),
                turn(2, 0, "Card", True), turn(2, 0, "Card", True), turn(2, 0, "Pass", True),
                turn(3, 1, "Card", hand=1, other=3), turn(3, 0, "Card"), turn(3, 1, "Pass")]),
            dict(result0=-1, rounds=2, starts=[1, 0, 0], trace=[
                turn(2, 0, "Pass"), turn(2, 1, "Pass", True)]),
            dict(result0=-1, rounds=3, starts=[0, 0, 0], trace=[
                turn(2, 0, "Card", True, my=1), turn(2, 0, "Pass", True),
                turn(3, 0, "Card", hand=2, other=2)]),
            dict(result0=0, rounds=2, starts=[1, 1, 0], trace=[turn(2, 1, "Pass")])
        ]
        a = diagnostics(matches, 0)
        self.assertEqual(a["overplay_per_game"]["pct"], 25.)
        self.assertEqual(a["overplay_per_eligible_game"]["pct"], 50.)
        self.assertEqual(a["overplay_per_decision"]["pct"], 50.)
        self.assertEqual(a["carry"]["ended_in_two"], 1)
        self.assertEqual(a["retention"]["both"]["n"], 1)
        self.assertEqual(a["retention"]["last_play"]["pct"], 100.)
        self.assertEqual(a["retention"]["either"]["of"], 2)
        self.assertEqual(diagnostics(matches, 1)["overplay_per_decision"]["pct"], 0.)

    def test_paired_fixture_rejects_misordered_or_wrong_deck_or_bid(self):
        config = dict(seed={"greedy": 7}, decks=2, games=8, ruleset="standard", bid=1)
        decks = [{"name": "A"}, {"name": "B"}]
        matches = [dict(id=i, seed=7 + i//2, first=i%2, starts=[i%2, 0, 0], mode="greedy",
                        deck="AB"[i//4], opponent="AB"[i//2 % 2], frozen=-1, fallbacks=None,
                        score0=[5, 6, 0], score1=[1, 5, 0], result0=1, rounds=2, step=0,
                        local=2, trace=[dict(isBid=True, menu=6, seat=s) for s in range(2)])
                   for i in range(8)]
        verify(matches, decks, "greedy", config)
        self.assertEqual(paired_interval(matches), [100., 100.])
        original = canonical_digest(matches)
        for i, m in enumerate(matches):
            m["table"] = i
        self.assertEqual(original, canonical_digest(matches))
        for field, value in [("opponent", "boss"), ("first", 1), ("seed", 19), ("result0", -1),
                             ("trace", []), ("id", 1), ("frozen", 1)]:
            changed = deepcopy(matches)
            changed[0][field] = value
            self.assertNotEqual(original, canonical_digest(changed))
            with self.assertRaises(ValueError):
                verify(changed, decks, "greedy", config)


if __name__ == "__main__":
    unittest.main()
