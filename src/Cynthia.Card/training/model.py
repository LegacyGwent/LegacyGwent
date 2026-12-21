"""One variable-length entity policy and one global critic for all five decisions."""
import torch
from torch import nn
from torch.nn import functional as F


class Block(nn.Module):
    def __init__(self):
        super().__init__()
        self.norm = nn.LayerNorm(256)
        self.qkv = nn.Linear(256, 768)
        self.proj = nn.Linear(256, 256)
        self.ff = nn.Sequential(nn.LayerNorm(256), nn.Linear(256, 1024),
                                nn.GELU(approximate="tanh"), nn.Linear(1024, 256))

    def forward(self, h, valid):
        b, e, _ = h.shape
        q, k, v = self.qkv(self.norm(h)).view(b, e, 3, 4, 64).permute(2, 0, 3, 1, 4).unbind(0)
        update = F.scaled_dot_product_attention(q, k, v, attn_mask=valid[:, None, None, :])
        h = h + self.proj(update.transpose(1, 2).reshape(b, e, 256))
        return h + self.ff(h)


class EntityNet(nn.Module):
    def __init__(self, vocab):
        super().__init__()
        self.card = nn.Embedding(vocab, 256, padding_idx=0)
        self.zone = nn.Embedding(24, 256)
        self.numeric = nn.Linear(61, 256)
        self.blocks = nn.ModuleList(Block() for _ in range(6))
        self.norm = nn.LayerNorm(256)
        self.kind = nn.Embedding(5, 32)
        self.pointer = nn.Sequential(nn.Linear(550, 512), nn.GELU(approximate="tanh"), nn.Linear(512, 1))
        self.critic = nn.Sequential(nn.Linear(768, 512), nn.GELU(approximate="tanh"),
                                    nn.Linear(512, 1), nn.Tanh())
        nn.init.normal_(self.card.weight, std=.10)
        nn.init.zeros_(self.card.weight[0])
        nn.init.normal_(self.zone.weight, std=.10)
        for head in (self.pointer[2], self.critic[2]):
            nn.init.normal_(head.weight, std=.003)
            nn.init.zeros_(head.bias)

    def forward(self, entities, actions):
        valid = entities[:, :, 2].bool()
        h = self.card(entities[:, :, 0].long()) + self.zone(entities[:, :, 1].long())
        h = h + self.numeric(entities[:, :, 3:].to(h.dtype))
        for layer in self.blocks:
            h = layer(h, valid)
        h = self.norm(h)
        g = h[:, 0]
        mask = valid.unsqueeze(-1)
        mean = (h * mask).sum(1) / mask.sum(1)
        peak = h.masked_fill(~mask, -torch.inf).amax(1)
        value = self.critic(torch.cat([g, mean, peak], -1)).squeeze(-1).float()
        target = h.gather(1, actions[:, :, :1].long().expand(-1, -1, h.shape[-1]))
        kind = self.kind(entities[:, 0, 19:24].argmax(-1))
        query = torch.cat([g, kind], -1)[:, None, :].expand(-1, actions.shape[1], -1)
        features = torch.cat([target, query, actions[:, :, 2:].to(h.dtype)], -1)
        logits = self.pointer(features).squeeze(-1).float()
        return F.log_softmax(logits.masked_fill(~actions[:, :, 1].bool(), -torch.inf), -1), value
