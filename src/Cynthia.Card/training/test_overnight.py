from collections import Counter
import json
from pathlib import Path
import tempfile
import unittest

import torch

from joint_cycle import resume_segment
from league import write
from overnight import over_budget
from overnight_benchmark import full_cross
from ppo import overnight_schedule
from qd import identity
from qd_variation import variations


class OvernightTests(unittest.TestCase):
    def test_global_warmup_and_annealing(self):
        values = [overnight_schedule(i,2450) for i in range(2450)]
        lr, entropy = zip(*values)
        self.assertAlmostEqual(lr[0],4e-5)
        self.assertAlmostEqual(max(lr),8e-5,places=7)
        self.assertAlmostEqual(lr[-1],2e-5)
        self.assertEqual(sorted(lr[10:],reverse=True),list(lr[10:]))
        self.assertAlmostEqual(entropy[0],.006)
        self.assertAlmostEqual(entropy[-1],.003)
        self.assertEqual(sorted(entropy,reverse=True),list(entropy))

    def test_bid_entropy_is_analytic_and_local(self):
        from ppo import entropy_terms, refinement_schedule
        from inference import bid_distribution
        x = torch.zeros((2,1,64))
        x[0,0,39] = 1
        logits = torch.zeros((2,35))
        logits[:,3:13] = -12
        logits.requires_grad_()
        legal = torch.arange(35).expand(2,-1) < 13
        lp = bid_distribution(logits.masked_fill(~legal,-torch.inf).log_softmax(1),x)
        h, bonus = entropy_terms(lp,legal,x[:,0,39]>.5,.005,.15)
        grad = torch.autograd.grad(bonus,logits)[0]
        self.assertTrue(torch.isfinite(grad).all() and torch.isfinite(h).all())
        self.assertTrue((grad[0,3:13]>0).all() and (grad[:,13:]==0).all())
        self.assertTrue((grad[1,3:13]>0).all())
        self.assertAlmostEqual(bonus.item(),(.15*h[0]+.005*h[1]).item()/2)
        schedule = [refinement_schedule(i,2380,680) for i in range(680,2380)]
        self.assertTrue(all(abs(x[2]-.15)<1e-8 for x in schedule[:80]))
        self.assertAlmostEqual(max(x[0] for x in schedule),3.2e-5)
        for a,b in zip(schedule[-1],(1.2e-5,.003,.025)):
            self.assertAlmostEqual(a,b)

    def test_axis_cap_checks_lists_instead_of_labels(self):
        from qd import diverse
        m = {str(i):dict(id=str(i),group="Copper") for i in range(12)}
        m["N"] = dict(id="N",group="Gold",info="每张铜色牌在起始牌组中刚好有2张")
        decks = [dict(leader="L",deck=[str(i),str(i),"N"],operator="crossover") for i in range(8)]
        decks += [dict(leader="L",deck=[str(i),str(i)],operator="nova_pairs") for i in range(8,12)]
        chosen = diverse(decks,10,.45,10,m,axis_limit=5)
        self.assertEqual(len(chosen),9)
        self.assertEqual(sum("N" in d["deck"] for d in chosen),5)

    def test_wall_clock_includes_final_reserve(self):
        self.assertTrue(over_budget(28000,[3200,3100],32400,2400))
        self.assertFalse(over_budget(25000,[3300,3200],32400,2400))

    def test_extension_requires_a_sealed_prefix_and_new_deadline(self):
        from datetime import datetime, timezone
        from league import sha
        from overnight import extend
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write(root/"schedule.json",{})
            write(root/"chain.json",[1,2])
            write(root/"completed.json",dict(actual=2,planned=2,reason="complete",sha256=sha(root/"chain.json")))
            start = datetime.now(timezone.utc).timestamp()
            deadline = datetime.fromtimestamp(start+7200,timezone.utc).isoformat()
            self.assertAlmostEqual(extend(root,start,2,3,deadline,900),2)
            self.assertTrue((root/"base-completed.json").exists())
            self.assertFalse((root/"completed.json").exists())
            self.assertAlmostEqual(extend(root,start,2,3,deadline,900),2)
            with self.assertRaises(ValueError):
                extend(root,start,2,4,deadline,900)
            with self.assertRaises(ValueError):
                extend(root,start,2,10,deadline,900)

    def test_pending_extension_releases_budget_stop_and_expired_request(self):
        from overnight import pending_handoff
        import time
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write(root/"extension.json",dict(deadline=time.time()+7200,reserve=600))
            self.assertTrue(pending_handoff(root))
            write(root/"completed.json",dict(reason="budget",actual=5,planned=7))
            self.assertFalse(pending_handoff(root))
            write(root/"completed.json",dict(reason="complete",actual=7,planned=7))
            self.assertTrue(pending_handoff(root))
            write(root/"extension.json",dict(deadline=time.time()+100,reserve=600))
            self.assertFalse(pending_handoff(root))

    def test_locked_evidence_required_in_addition_to_model_and_decks(self):
        from league import sha, verify_freeze
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root/"selection").mkdir()
            files = dict(model="games-1.pt", pool="ai-deck-pool.json",
                         selection="selection/winner.json", certificate="qualification.json", chain="chain.json")
            for name in files.values():
                write(root/name, {})
            lock = {k:sha(root/name) for k,name in files.items()}
            lock["file"] = files["model"]
            write(root/"frozen.json",lock)
            self.assertEqual(verify_freeze(root,root,root),lock)
            for name in files.values():
                write(root/name, {"changed":1})
                with self.assertRaises(ValueError):
                    verify_freeze(root,root,root,lock)
                write(root/name,{})

    def test_internal_reserve_requires_recursive_fault_at_exact_seed(self):
        from league import nonterminating
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp)
            evidence = folder/"failure-3.json"
            evt = dict(gameId=3,matchSeed=1002,error="Headless step limit 300 exceeded")
            write(evidence,evt)
            self.assertFalse(nonterminating(folder,1001,5))
            evt["error"] += "PlayNewStayCards"*51
            write(evidence,evt)
            self.assertEqual(nonterminating(folder,1001,5),[1002])
            self.assertFalse(nonterminating(folder,9001,5))
            self.assertFalse(nonterminating(folder,1001,1))

    def test_deep_moves_and_same_size_tech(self):
        cards = [dict(id=f"{g}{i}", faction="M", group=g) for g in
                 ("Gold","Silver","Copper","Leader") for i in range(30)]
        parent = dict(leader="Leader1", faction="M",
                      deck=[f"{g}{i}" for g,n in (("Gold",4),("Silver",6),("Copper",15)) for i in range(n)])
        children = variations([parent],cards,256,301,deep=True)
        self.assertEqual(len({identity(d) for d in children}),256)
        self.assertEqual(len({d["operator"] for d in children}),8)
        for d in children:
            self.assertTrue(25<=len(d["deck"])<=40)
            self.assertEqual(sum(c.startswith("Gold") for c in d["deck"]),4)
            self.assertEqual(sum(c.startswith("Silver") for c in d["deck"]),6)
            self.assertLessEqual(max(Counter(d["deck"]).values()),3)
            if d["operator"]=="single_tech":
                self.assertEqual(d["leader"],parent["leader"])
                self.assertEqual((Counter(d["deck"])-Counter(parent["deck"])).total(),1)
                self.assertEqual(len(d["deck"]),25)

    def test_cross_pool_shared_identity_still_has_one_fixture_per_pair(self):
        a = dict(name="A", leader="L", deck=["1","2"])
        b = dict(a, deck=["1","3"])
        decks, schedule = full_cross([a,b],[dict(a,deck=["2","1"])])
        self.assertEqual(len(decks),2)
        self.assertEqual(schedule,[(0,0),(1,0)])

    def test_resume_requires_matching_metrics_and_coverage_receipt(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            train = root/"train1"
            train.mkdir()
            write(train/"config.json",dict(config=dict(elite_digest="elite", history_digest="hist")))
            torch.save(dict(step=1,seed=97,history={1:"hist"},pools={1:"elite"},receipt="new"),root/"rolling.pt")
            def resume():
                return resume_segment(train,root,"elite",0,10,["original"],block=10,seed=97,history="hist")
            def log(name, receipt):
                (train/name).write_text(json.dumps(dict(step=1,receipt=receipt))+"\n",encoding="utf-8")
            log("metrics.jsonl","old")
            log("coverage.jsonl","old")
            self.assertEqual(resume()[2],0)
            log("metrics.jsonl","new")
            self.assertEqual(resume()[2],0)
            log("coverage.jsonl","new")
            self.assertEqual(resume()[2],1)
            self.assertEqual(resume()[1],["--resume",root/"rolling.pt"])


if __name__ == "__main__":
    unittest.main()
