using Cynthia.Card;
using Cynthia.Card.AI.Neural;
using Cynthia.Card.Server;
using System.Text.Json;

// Post-decision counters only. No inputs to the policy, rewards or fitness.
internal sealed class ChallengeDiagnostics
{
    public int[] Bids { get; } = { int.MinValue, int.MinValue };
    public int[] Cards { get; } = new int[2];
    public bool[] Passed { get; } = new bool[2];
    public int[] Guarded { get; } = new int[2];
    public int[] UnsafePass { get; } = new int[2];
    public int[] Turns { get; } = new int[2];
    public int[] Burn25 { get; } = new int[2];
    public int[] Burn45 { get; } = new int[2];
    public int[] Peak { get; } = new int[2];

    internal void Record(Decision d, ClientGameData view, int round, int option)
    {
        int seat = d.Seat, exposed = 1-seat;
        if (d.IsBid) Bids[seat] = NeuralActionPolicy.Bid(d, option);
        if (d.Kind != DecisionKind.Turn) return;
        var chosen = d.Options[option].Kind;
        if (round == 0)
        {
            if (chosen == PointerKind.Card) ++Cards[seat];
            if (chosen == PointerKind.Pass) Passed[seat] = true;
        }
        if (chosen == PointerKind.Pass && view.EnemyWinCount == 1 && view.MyPoint <= view.EnemyPoint &&
            d.Options.Any(x => x.Kind == PointerKind.Card)) ++UnsafePass[seat];
        int top = Math.Max(view.EnemyRow1Point, Math.Max(view.EnemyRow2Point, view.EnemyRow3Point));
        ++Turns[exposed];
        Peak[exposed] = Math.Max(Peak[exposed], top);
        if (top >= 25) ++Burn25[exposed];
        if (top >= 45) ++Burn45[exposed];
    }

#if !ARENA_HOLDOUT
    private sealed class Captured : Exception { }

    internal static async Task Openings(string source, string destination, int seed)
    {
        using var stream = new StreamWriter(destination);
        var pool = StandardPool.Read(source, false);
        var service = new GwentCardDataService();
        for (int i = 0; i < pool.Decks.Length; ++i)
        {
            GwentServerGame? table = null;
            Task<int> Capture(Decision d)
            {
                if (!d.IsBid || d.Seat != 0) throw new InvalidDataException("Expected first public bid.");
                var obs = PublicEncoder.Encode(table!, d);
                var bids = Enumerable.Range(0, obs.Choices).Select(j => NeuralActionPolicy.Bid(d, obs.ToOption(j))).ToArray();
                NeuralActionPolicy.Apply(obs, d, false);
                stream.WriteLine(JsonSerializer.Serialize(new { obs.Entities, obs.Actions, bids }));
                throw new Captured();
            }
            table = GwentServerGame.CreateCollector(pool.Decks[i].Create(), pool.Decks[(i+1)%pool.Decks.Length].Create(),
                service, seed+i, Capture);
            try { await table.Play(); throw new InvalidOperationException("No bid"); }
            catch (Captured) { }
        }
    }
#endif
}
