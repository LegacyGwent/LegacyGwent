"""Deterministic small contract tests. Never open the benchmark snapshot."""
from collections import Counter
import random
import unittest

import numpy as np

from league import PROTOTYPES, read
from qd import FACTIONS, diverse, elo, similarity, within
from qd_benchmark import stratified
from qd_final import admitted
from qd_planner import _measured_targets, rank_proposals
from qd_variation import variations


class LeagueTests(unittest.TestCase):
    def test_two_logit_orientation_and_mirror(self):
        decks = read(PROTOTYPES)["decks"][:3]
        _, y, w = _measured_targets(decks,[(0,1,1,-1),(2,2,-1,1)])
        self.assertEqual(y,[[1.,0.],[1.,0.],[0.,1.]])
        self.assertAlmostEqual(w[-1],2**.5)
        scores = rank_proposals(decks,[(0,1,1,1),(1,2,0,-1)],
                                [decks[0],dict(decks[0],deck=decks[0]["deck"][::-1])],8)
        self.assertTrue(np.isfinite(scores).all())
        self.assertAlmostEqual(*scores,places=5)

    def test_balanced_pairings(self):
        decks = read(PROTOTYPES)["decks"]
        pairs = within(decks,2,random.Random(2))
        self.assertEqual(len(pairs),120)
        self.assertEqual(len({tuple(sorted(pair)) for pair in pairs}),120)
        self.assertTrue(all(decks[i]["faction"]!=decks[j]["faction"] for i,j in pairs))
        self.assertEqual(set(Counter(x for p in pairs for x in p).values()),{8})
        pairs = stratified(decks,4)
        for i in range(len(decks)):
            self.assertEqual(Counter(decks[j]["faction"] for a,j in pairs if a==i),
                             Counter({f:3 for f in FACTIONS}))

    def test_bradley_terry_signs_and_regularization(self):
        ratings = elo(3,[(0,1,1,1),(1,2,1,1),(2,0,-1,-1)])
        self.assertTrue(ratings[0]>ratings[1]>ratings[2])
        self.assertTrue(np.isfinite(ratings).all())
        self.assertAlmostEqual(ratings[1],1500,places=4)
        np.testing.assert_allclose(elo(2,[(0,1,1,-1),(0,1,0,0)]),[1500,1500])

    def test_multiset_and_leader_do_not_bypass_similarity(self):
        a = dict(deck=["a"]*3+["b"]*2,leader="L1")
        b = dict(deck=["a"]+["b"]*3,leader="L2")
        self.assertEqual(similarity(a,b),.5)
        self.assertEqual(len(diverse([a,b],2,.45,2,{})),1)
        self.assertEqual(len(diverse([a,b],2,.5,2,{})),2)
        self.assertEqual(len(diverse([a,dict(a,leader="L3")],2,.45,2,{})),1)

    def test_outright_wins_gate_draws_dont_pad(self):
        sample = read(PROTOTYPES)["decks"][0]
        mapping = {k:{"group":"Gold"} for k in sample["deck"]}
        panel = [dict(sample,leader=str(i)) for i in range(40)]
        for wins in (36,37):
            scores = [1]*wins+[0]*(80-wins)
            rows = [(sample,[(i,scores[2*i],scores[2*i+1]) for i in range(40)])]
            chosen, count = admitted(panel,rows,mapping)
            self.assertEqual(count,int(wins>=37))
            self.assertEqual(len(chosen[sample["faction"]]),count)

    def test_exact_quotas_and_mutation(self):
        cards = [dict(id=f"{group}{j}",faction="M",group=group,tags=["tag"]) for group in
                 ("Leader","Gold","Silver","Copper") for j in range(24)]
        parent = dict(leader="Leader0",faction="M",deck=[f"{g}{j}" for g,n in
                      (("Gold",4),("Silver",6),("Copper",15)) for j in range(n)])
        with self.assertRaises(ValueError):
            variations([dict(parent,deck=["Copper18"]+parent["deck"][1:])],cards,1,23)
        proposals = variations([parent],cards,160,703)
        self.assertEqual(proposals,variations([parent],cards,160,703))
        self.assertEqual(len({p["operator"] for p in proposals}),6)
        self.assertTrue(any(len(p["deck"])>25 for p in proposals))
        for d in proposals:
            self.assertEqual(sum(k.startswith("Gold") for k in d["deck"]),4)
            self.assertEqual(sum(k.startswith("Silver") for k in d["deck"]),6)
            self.assertLessEqual(max(Counter(d["deck"]).values()),3)
            self.assertTrue(25<=len(d["deck"])<=40)


if __name__=="__main__":
    unittest.main()
