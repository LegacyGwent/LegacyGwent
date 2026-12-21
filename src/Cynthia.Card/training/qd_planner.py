"""Round-local deck quality estimator using only measured BO3 outcomes."""

from collections import Counter
from dataclasses import asdict, is_dataclass
import math

import torch
from torch import nn
from torch.nn import functional as F


_PAD = 0
_UNKNOWN_CARD = 1
_UNKNOWN_LEADER = 2
_WIDTH = 24
_HEADS = 2
_BATCH_SIZE = 128
_EPOCHS = 20


def _measured_targets(decks, pairs):
    points = [[0.0, 0.0] for _ in decks]
    games = [0 for _ in decks]
    for i, j, first, second in pairs:
        if not (0 <= i < len(decks) and 0 <= j < len(decks)):
            raise ValueError("Planner pair refers to an unknown deck")
        if first not in (-1, 0, 1) or second not in (-1, 0, 1):
            raise ValueError("Planner pair must contain two BO3 results in {-1, 0, 1}")

        # The reversed opening order is also a label for the other deck.
        points[i][0] += (1 + first) * 0.5
        points[i][1] += (1 + second) * 0.5
        points[j][0] += (1 - second) * 0.5
        points[j][1] += (1 - first) * 0.5
        games[i] += 1
        games[j] += 1

    measured = [i for i, n in enumerate(games) if n]
    return ([decks[i] for i in measured],
            [[score / games[i] for score in points[i]] for i in measured],
            [math.sqrt(games[i]) for i in measured])


def _vocabulary(decks):
    # Leader and main-card IDs are separate roles even if the raw IDs coincide.
    keys = {("leader", d["leader"]) for d in decks}
    keys.update(("card", card) for d in decks for card in d["deck"])
    return {key: index for index, key in enumerate(sorted(keys), start=3)}


def _pack(decks, vocabulary):
    ids, copies = [], []
    for deck in decks:
        counts = sorted(Counter(deck["deck"]).items())
        ids.append([vocabulary.get(("leader", deck["leader"]), _UNKNOWN_LEADER)] +
                   [vocabulary.get(("card", card), _UNKNOWN_CARD) for card, _ in counts])
        # Zero copies identifies the leader token. Each distinct main card has
        # its actual multiplicity, independent of the source list ordering.
        copies.append([0] + [count for _, count in counts])

    width = max(map(len, ids))
    for row_ids, row_copies in zip(ids, copies):
        padding = width - len(row_ids)
        row_ids.extend([_PAD] * padding)
        row_copies.extend([0] * padding)
    return (torch.tensor(ids, dtype=torch.long, device="cpu"),
            torch.tensor(copies, dtype=torch.float32, device="cpu"))


def _rule_features(ruleset):
    # One ruleset is shared by the measured field and every proposal. The
    # fixed standard caller can omit it. Other callers may supply the central
    # ruleset config without duplicating its construction limits in this model.
    if ruleset is None:
        return []
    config = asdict(ruleset) if is_dataclass(ruleset) else ruleset
    return [math.copysign(math.log1p(abs(v)), v) for _, v in sorted(config.items())
            if isinstance(v, (bool, int, float))]


class _DeckPlanner(nn.Module):
    def __init__(self, vocabulary_size, rule_features):
        super().__init__()
        self.identity = nn.Embedding(vocabulary_size, _WIDTH, padding_idx=_PAD)
        self.multiplicity = nn.Linear(1, _WIDTH)
        self.attention_norm = nn.LayerNorm(_WIDTH)
        self.qkv = nn.Linear(_WIDTH, 3 * _WIDTH)
        self.projection = nn.Linear(_WIDTH, _WIDTH)
        self.feedforward = nn.Sequential(nn.LayerNorm(_WIDTH), nn.Linear(_WIDTH, 2 * _WIDTH),
                                         nn.GELU(), nn.Linear(2 * _WIDTH, _WIDTH))
        self.norm = nn.LayerNorm(_WIDTH)
        self.register_buffer("rules", torch.tensor(rule_features, dtype=torch.float32, device="cpu"))
        self.output = nn.Sequential(nn.Linear(2 * _WIDTH + len(rule_features), _WIDTH),
                                    nn.GELU(), nn.Linear(_WIDTH, 2))
        nn.init.normal_(self.identity.weight, std=0.2)
        with torch.no_grad():
            self.identity.weight[_PAD].zero_()

    def forward(self, ids, copies):
        valid = ids.ne(_PAD)
        h = self.identity(ids) + self.multiplicity(copies.unsqueeze(-1).log1p())
        b, e, _ = h.shape
        q, k, v = (self.qkv(self.attention_norm(h)).view(b, e, 3, _HEADS, _WIDTH // _HEADS)
                   .permute(2, 0, 3, 1, 4).unbind(0))
        update = F.scaled_dot_product_attention(q, k, v, attn_mask=valid[:, None, None, :])
        h = h + self.projection(update.transpose(1, 2).reshape(b, e, _WIDTH))
        h = self.norm(h + self.feedforward(h))
        mask = valid.unsqueeze(-1)
        mean = (h * mask).sum(1) / mask.sum(1)
        peak = h.masked_fill(~mask, -torch.inf).amax(1)
        return self.output(torch.cat((mean, peak, self.rules.expand(b, -1)), dim=-1))

    @torch.no_grad()
    def initialize_unseen(self, vocabulary):
        # An unplayed identity has no measured evidence. Use the learned mean
        # of its role, avoiding arbitrary random scores for new cards/leaders.
        for role, unknown in (("card", _UNKNOWN_CARD), ("leader", _UNKNOWN_LEADER)):
            known = [index for (kind, _), index in vocabulary.items() if kind == role]
            if known:
                self.identity.weight[unknown].copy_(self.identity.weight[known].mean(0))
            else:
                self.identity.weight[unknown].zero_()


def rank_proposals(decks, pairs, proposals, seed, *, ruleset=None) -> list[float]:
    """Predict equal-opening-order BO3 scores against this round's sampled field.

    Every pair is (first_deck, second_deck, first_deck_opening,
    first_deck_responding), where both outcomes are relative to first_deck.
    Draws contribute half a win. Output is aligned with proposals, in [0, 1].
    The model is fitted afresh on this round, using no opponent inputs.
    """
    if not proposals:
        return []
    measured, targets, weights = _measured_targets(decks, pairs)
    if not measured:
        return [0.5] * len(proposals)

    vocabulary = _vocabulary(measured)
    # Small CPU batches can be slower with a large intra-op thread pool. Keep
    # the adjustment local to this synchronous call, restoring the host setting.
    threads = torch.get_num_threads()
    try:
        torch.set_num_threads(min(threads, 4))
        # The surrounding game trainer can be on CUDA. Seed and restore only
        # the CPU RNG, explicitly constructing and running all tensors on CPU.
        with torch.random.fork_rng(devices=[]), torch.device("cpu"), torch.inference_mode(False), torch.enable_grad():
            torch.random.default_generator.manual_seed(seed)
            model = _DeckPlanner(len(vocabulary) + 3, _rule_features(ruleset))
            ids, copies = _pack(measured, vocabulary)
            targets = torch.tensor(targets, dtype=torch.float32, device="cpu")
            weights = torch.tensor(weights, dtype=torch.float32, device="cpu")
            optimizer = torch.optim.AdamW(model.parameters(), lr=0.003, weight_decay=0.02)
            model.train()
            for _ in range(_EPOCHS):
                for indices in torch.randperm(len(measured), device="cpu").split(_BATCH_SIZE):
                    logits = model(ids[indices], copies[indices])
                    losses = F.binary_cross_entropy_with_logits(logits, targets[indices], reduction="none").mean(1)
                    batch_weights = weights[indices]
                    loss = (losses * batch_weights).sum() / batch_weights.sum()
                    optimizer.zero_grad(set_to_none=True)
                    loss.backward()
                    optimizer.step()

            model.eval()
            model.initialize_unseen(vocabulary)
            ids, copies = _pack(proposals, vocabulary)
            with torch.no_grad():
                result = []
                for i in range(0, len(proposals), _BATCH_SIZE):
                    logits = model(ids[i:i + _BATCH_SIZE], copies[i:i + _BATCH_SIZE])
                    result.extend(logits.sigmoid().mean(1).tolist())
            if not all(math.isfinite(score) for score in result):
                raise ValueError("Non-finite planner prediction")
            return result
    finally:
        torch.set_num_threads(threads)
