import math
from pathlib import Path
import tempfile
from types import SimpleNamespace
import unittest

import numpy as np
import torch

from inference import ActorGraphs
from model import EntityNet
from ppo import Learner, MINIBATCH, Rollout, TARGET_KL, minibatches, update


class TinyPolicy(torch.nn.Module):
    def __init__(self):
        super().__init__()
        self.v = torch.nn.Parameter(torch.tensor(.2))

    def forward(self, x, y):
        return torch.full((len(x), 2), -math.log(2), device=x.device), self.v.float().expand(len(x))


class SynchronizationTests(unittest.TestCase):
    def test_all_rows_used_once_with_short_tail(self):
        rng = np.random.default_rng(2113)
        for n in [8192, 8193, 32768, 65537, 78149]:
            lengths = rng.integers(2, 151, (n, 2))
            seen = []
            for indices, width, actions in minibatches(lengths, rng):
                self.assertLessEqual(len(indices), MINIBATCH)
                self.assertGreaterEqual(width, lengths[indices, 0].max())
                self.assertGreaterEqual(actions, lengths[indices, 1].max())
                seen.extend(indices)
            np.testing.assert_array_equal(np.sort(seen), np.arange(n))

    def test_wrong_opponent_tag_never_reaches_gae(self):
        matches = [{"id": 1001, "frozen": 0, "pressure": True, "result0": 1}]
        for wrong in ((0, 0), (1, 0), (2, 2), (0, 2)):
            rollout = Rollout(0)
            meta = np.array([[0, 1001, 1, 0, wrong[0], 0, 8, 2],
                             [0, 1001, 2, 1, wrong[1], 0, 8, 2]], dtype=np.int32)
            rollout.add(meta, None, None, None)
            with self.assertRaisesRegex(ValueError, "tag mismatch"):
                rollout.finish(matches)

    @unittest.skipUnless(torch.cuda.is_available(), "requires CUDA")
    def test_constrained_and_frozen_seats_are_excluded_before_gae(self):
        matches = [{"id": 7, "frozen": 0, "pressure": True, "result0": 1},
                   {"id": 8, "frozen": 1, "pressure": False, "result0": 0}]
        meta = np.array([[0, 7, 1, 0, 2, 3, 8, 2], [0, 7, 2, 1, 0, 3, 8, 2],
                         [1, 8, 1, 0, 0, 3, 8, 2], [1, 8, 2, 1, 1, 3, 8, 2]])
        sampled = np.zeros((4, 3), dtype=np.float32)
        sampled[[0, 3], :] = np.nan
        rollout = Rollout(3)
        rollout.add(meta, torch.ones(4, 8, 64), torch.ones(4, 2, 8), sampled)
        _, _, data, kept, _ = rollout.finish(matches)
        np.testing.assert_array_equal(kept, [1, 2])
        self.assertTrue(torch.isfinite(data).all())
        self.assertEqual(data[:, 4].tolist(), [-1., 0.])

    def test_stale_and_mixed_actors_are_rejected(self):
        for versions in [[2, 2], [2, 3]]:
            rollout = Rollout(3)
            meta = np.zeros((2, 8), dtype=np.int32)
            meta[:, 5] = versions
            rollout.add(meta, None, None, None)
            with self.assertRaisesRegex(ValueError, "Mixed actor"):
                rollout.finish([])

    @unittest.skipUnless(torch.cuda.is_available(), "requires CUDA")
    def test_first_minibatch_kl_never_skips_the_epoch(self):
        n = 8209
        lengths = np.tile([8, 2], (n, 1))
        x = torch.ones((n, 8, 64), device="cuda")
        y = torch.ones((n, 2, 8), device="cuda")
        for all_high in (False, True):
            data = torch.zeros((n, 5), device="cuda")
            data[:, 1] = -math.log(2)
            first = next(minibatches(lengths, np.random.default_rng(31)))[0]
            data[:, 1] -= .25 if all_high else 0
            if not all_high:
                data[first, 1] -= .25
            model = TinyPolicy().cuda()
            optimizer = torch.optim.AdamW(model.parameters())
            stats = update(model, optimizer, (x, y, data, np.arange(n), lengths), 0, 4, np.random.default_rng(31))
            self.assertGreater(stats["first_kl"], TARGET_KL)
            self.assertEqual(len(stats["epochs"]), 1 if all_high else 2)
            expected_kl = (math.exp(.25) - 1.25) * (1 if all_high else len(first)/n)
            for epoch in stats["epochs"]:
                self.assertAlmostEqual(epoch["kl"], expected_kl, places=6)
                self.assertEqual(epoch["rows"], n)
            self.assertEqual(stats["minibatches"], 5 if all_high else 10)
            self.assertEqual(optimizer.state[model.v]["step"].item(), stats["minibatches"])

    @unittest.skipUnless(torch.cuda.is_available(), "requires CUDA")
    def test_actor_replay_samples_again_and_sees_published_weights(self):
        torch.manual_seed(43)
        actor = EntityNet(16).eval().cuda().bfloat16()
        frozen = EntityNet(16).eval().cuda().bfloat16()
        run = ActorGraphs(actor, frozen)
        x = torch.ones((64, 64, 64), device="cuda")
        y = torch.ones((64, 32, 8), device="cuda")
        y[:, 2:] = 0
        with torch.inference_mode():
            early = run(False, x, y).clone()
            rival = run(True, x, y).clone()
            again = run(False, x, y).clone()
            self.assertGreater((early[:, 0] != again[:, 0]).sum().item(), 0)
            self.assertLess(early[:, 0].max().item(), 2)
            actor.critic[2].bias.fill_(3.)
            late = run(False, x, y).clone()
            self.assertGreater((early[:, 2] - late[:, 2]).abs().min().item(), .5)
            torch.testing.assert_close(rival[:, 2], run(True, x, y)[:, 2])
            lp, values = actor(x, y)
            torch.testing.assert_close(late[:, 1], lp.gather(1, late[:, :1].long()).flatten())
            torch.testing.assert_close(late[:, 2], values)

    @unittest.skipUnless(torch.cuda.is_available(), "requires CUDA")
    def test_resume_restores_optimizer_archive_and_next_draw(self):
        with tempfile.TemporaryDirectory() as tmp:
            args = SimpleNamespace(out=Path(tmp), checkpoint_dir=Path(tmp), seed=8, games=1000, waves=100)
            original = Learner(TinyPolicy().cuda(), args, {"schema": 1})
            original.model.v.square().backward()
            original.opt.step()
            original.actor.load_state_dict(original.model.state_dict())
            original.step = 10
            original.archive[10] = original.actor
            original.rates[10] = .55
            state = torch.load(Path(tmp)/original.save(False), map_location="cpu", weights_only=True)
            original.prepare()
            expected = torch.rand(4, device="cuda")
            actor = TinyPolicy().cuda()
            actor.load_state_dict(state["state"])
            restored = Learner(actor, args, {"schema": 1}, state)
            torch.testing.assert_close(torch.rand(4, device="cuda"), expected, rtol=0, atol=0)
            self.assertEqual(restored.opponent, original.opponent)
            self.assertEqual(restored.step, original.version)
            self.assertEqual(restored.rates, original.rates)
            self.assertEqual(restored.permutation.bit_generator.state, original.permutation.bit_generator.state)
            torch.testing.assert_close(original.opt.state_dict(), restored.opt.state_dict(), rtol=0, atol=0)
            for learner in (original, restored):
                learner.opt.zero_grad()
                learner.model.v.square().backward()
                learner.opt.step()
            torch.testing.assert_close(original.model.v, restored.model.v, rtol=0, atol=0)


if __name__ == "__main__":
    unittest.main()
