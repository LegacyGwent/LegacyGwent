"""Fixed CUDA graph workspaces for the common training shapes only."""
import torch


@torch.inference_mode()
def sample(net, x, y, bid_exploration=False):
    logp, value = net(x, y)
    if bid_exploration:
        logp = bid_distribution(logp, x)
    pick = (logp - torch.empty_like(logp).exponential_().log()).argmax(1)
    chosen = logp.gather(1, pick[:, None]).squeeze(1)
    return torch.stack([pick.float(), chosen, value], 1)


def bid_distribution(logp, x):
    # Bid menus have 35 pointers. Widen exploration for this decision only.
    # Use the identical distribution in the behavior policy and PPO ratios.
    # A positive temperature never changes the greedy production argmax.
    if logp.shape[1] < 35:
        return logp
    return torch.where(x[:,0,39:40].bool(), torch.log_softmax(logp / 2.5, dim=-1), logp)


class ActorGraphs:
    """All replays are serialized. Consume each output before reusing the shared pool."""
    def __init__(self, actor, opponent, bid_exploration=False):
        self.bid_exploration = bid_exploration
        self.actor = actor
        self.opponent = opponent
        self.cache = {}
        self.pool = torch.cuda.graph_pool_handle()

    @torch.inference_mode()
    def __call__(self, frozen, x, y):
        net = self.opponent if frozen else self.actor
        n, e, _ = x.shape
        a = y.shape[1]
        if e > 96 or a > 32 or n > 256:
            return sample(net, x, y, self.bid_exploration)
        b = 16 if n <= 16 else 64 if n <= 64 else 128 if n <= 128 else 256
        w = 64 if e <= 64 else 96
        key = frozen, b, w
        if key not in self.cache:
            features = x.new_zeros((b, w, 64))
            moves = y.new_zeros((b, 32, 8))
            features[:, 0, 2] = 1
            moves[:, 0, 1] = 1
            graph = torch.cuda.CUDAGraph()
            stream = torch.cuda.Stream()
            stream.wait_stream(torch.cuda.current_stream())
            with torch.cuda.stream(stream):
                net(features, moves)
            torch.cuda.current_stream().wait_stream(stream)
            with torch.cuda.graph(graph, pool=self.pool, stream=stream):
                output = sample(net, features, moves)
            self.cache[key] = graph, features, moves, output
        graph, features, moves, output = self.cache[key]
        features.zero_()
        moves.zero_()
        features[:, 0, 2] = 1
        moves[:, 0, 1] = 1
        features[:n, :e].copy_(x)
        moves[:n, :a].copy_(y)
        graph.replay()
        return output[:n]
