import unittest

import numpy as np
import torch

from model import EntityNet
from ppo import advantages, check_finite


class PolicyTests(unittest.TestCase):
    def test_gae_uses_own_clock_and_only_terminal_result(self):
        meta = np.array([
            [0, 40, 1, 0, 0], [1, 41, 2, 1, 0], [0, 40, 2, 1, 0],
            [0, 40, 3, 0, 0], [0, 40, 5, 1, 0], [1, 41, 6, 1, 0]
        ])
        matches = [dict(id=40, frozen=-1, result0=1), dict(id=41, frozen=0, result0=0)]
        values = np.array([.3, .1, .2, .4, -.4, .25])
        actual = advantages(meta, values, matches)
        np.testing.assert_allclose(actual, [.1 + .98*.6, .15 - .98*.25, -.6 - .98*.6,
                                            .6, -.6, -.25], atol=1e-6)
        meta[1, 4] = 1
        with self.assertRaises(ValueError):
            advantages(meta, values, matches)

    def test_padding_is_invisible_and_illegal_logit_is_negative_infinity(self):
        torch.manual_seed(490)
        model = EntityNet(16).eval()
        x = torch.randn(1, 7, 64)
        x[:, :, :3] = torch.tensor([1., 1., 1.])
        a = torch.tensor([[[1., 1., 0, 0, 0, 0, 0, 0], [3., 1., 0, 0, 0, 0, 0, 0]]])
        with torch.no_grad():
            lp, value = model(x, a)
            masked = torch.zeros(1, 19, 64)
            masked[:, :, 3:] = 100.
            padded, critic = model(torch.cat((x, masked), 1), torch.cat((a, torch.zeros_like(a)), 1))
        torch.testing.assert_close(lp, padded[:, :2])
        torch.testing.assert_close(value, critic)
        self.assertTrue(padded[:, 2:].isneginf().all())
        self.assertLessEqual(abs(critic.item()), 1)

    def test_finite_guard_rejects_parameters_and_optimizer_moments(self):
        model = torch.nn.Linear(1, 1)
        opt = torch.optim.Adam(model.parameters())
        model(torch.ones(1, 1)).sum().backward()
        opt.step()
        check_finite(model, opt)
        with torch.no_grad():
            model.weight.fill_(torch.nan)
        with self.assertRaises(FloatingPointError):
            check_finite(model, opt)
        with torch.no_grad():
            model.weight.zero_()
            opt.state[model.weight]["exp_avg"].fill_(torch.inf)
        with self.assertRaises(FloatingPointError):
            check_finite(model, opt)


if __name__ == "__main__":
    unittest.main()
