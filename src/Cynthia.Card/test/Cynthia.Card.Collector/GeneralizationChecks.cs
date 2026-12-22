using Cynthia.Card;
using Cynthia.Card.AI.Neural;
using Cynthia.Card.Server;

// Offline contract checks and deterministic full-pool fuzzing. Does not produce rollouts.
internal static class GeneralizationChecks
{
    internal static async Task Run(StandardPool pool, int waves)
    {
        if (waves < 0) throw new ArgumentOutOfRangeException(nameof(waves));
        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidDataException(message);
        }
        foreach (var passed in new[] { false, true })
        foreach (var lead in new[] { -20, 34, 35, 44, 45, 80 })
        foreach (var hand in new[] { 0, 3 })
        {
            bool Block(int round, int won, int lost) =>
                GeneralizationWave.BlockPass(round, won, lost, passed, lead, hand);
            Check(Block(0, 0, 0) == (!passed && lead < 35), "R1 threshold");
            Check(Block(1, 1, 0) == (!passed && (hand > 0 || lead < 45)), "R2 threshold");
            Check(!Block(1, 0, 1) && !Block(1, 1, 1) && !Block(2, 1, 1), "Unexpected restriction");
        }
        var ids = GwentMap.CardMap.Keys.Where(DiyAiCardPool.IsUserDeckCard).ToHashSet();
        var decks = CoverageDecks.Generate(1000, 123);
        Check(ids.SetEquals(decks.SelectMany(d => d.Deck.Append(d.Leader))), "Incomplete active pool");
        Check(decks.All(d => d.Deck.Count == 25 && d.Deck.Count(id => GwentMap.CardMap[id].Group == Group.Gold) == 4
            && d.Deck.Count(id => GwentMap.CardMap[id].Group == Group.Silver) == 6), "Wrong deck quota");
        Check(decks.GroupBy(d => GwentMap.CardMap[d.Leader].Faction).All(g => g.Count() == 200), "Faction skew");
        Check(decks.Zip(CoverageDecks.Generate(1000, 123)).All(p =>
            p.First.Leader == p.Second.Leader && p.First.Deck.SequenceEqual(p.Second.Deck)), "Unstable seed");
        var history = pool.Decks.Select(p => p with { Name = $"Archive-{p.Name}" }).ToArray();
        var overnight = new GeneralizationWave(pool.Decks, 1000, 9123, new Random(9123), true, history);
        var tables = Enumerable.Range(0, 1000).ToArray();
        foreach (int seat in new[] { 0, 1 })
        {
            Check(tables.Count(i => overnight.Policy(i, seat) == 1) == 150, "Overnight PFSP seat skew");
            Check(tables.Count(i => overnight.Policy(i, seat) == 2) == 50, "Overnight pressure seat skew");
        }
        foreach (var group in Enumerable.Range(0, 2000).GroupBy(i => overnight.Policy(i/2, i%2)))
        {
            var names = group.Select(i => overnight.Deck(i/2, i%2).Name).ToArray();
            Check(names.Count(n => n.StartsWith("Coverage", StringComparison.Ordinal))*100 == 15*names.Length &&
                names.Count(n => n.StartsWith("Archive-", StringComparison.Ordinal))*100 == 15*names.Length,
                "Overnight distribution changed");
        }
        var refined = new GeneralizationWave(pool.Decks, 1000, 9123, new Random(9123), true, history, true);
        foreach (var group in Enumerable.Range(0, 2000).GroupBy(i => refined.Policy(i/2, i%2)))
        {
            var names = group.Select(i => refined.Deck(i/2, i%2).Name).ToArray();
            Check(names.Count(n => n.StartsWith("Coverage", StringComparison.Ordinal))*5 == names.Length &&
                names.Count(n => n.StartsWith("Archive-", StringComparison.Ordinal))*4 == names.Length,
                "Refinement deck ratios must also hold per policy");
        }
        Check(tables.All(t => refined.Strength(t) == overnight.Strength(t) &&
            refined.Excluded(t) == overnight.Excluded(t) && refined.Bid(t, refined.Excluded(t)) ==
            overnight.Bid(t, overnight.Excluded(t))), "Refinement changed opponent treatment");
        foreach (var (level, r1, r2, games) in new[] { (1, 0, 45, 32), (2, 22, 28, 34), (3, 35, 45, 34) })
        {
            bool Block(int round, int lead, bool passed = false, int hand = 0) =>
                GeneralizationWave.BlockPass(round, round, 0, passed, lead, hand, level);
            Check(tables.Count(i => overnight.Strength(i) == level) == games, "Pressure tier count");
            Check(Block(0, r1-1) == (level != 1) && !Block(0, r1) && !Block(0, r1-1, true), "R1 pressure tier");
            Check(Block(1, r2-1) && !Block(1, r2) && !Block(1, 0, true), "R2 pressure tier");
            Check(Block(1, r2, hand: 1) == (level != 2) && !Block(2, 0), "Overnight pressure leak");
        }
        var bids = tables.SelectMany(t => new[] { overnight.Bid(t, 0), overnight.Bid(t, 1) }).ToArray();
        Check(bids.Count(b => b == 0) == 1650 && Enumerable.Range(3, 7).All(b => bids.Count(v => v == b) == 50),
            "Unbalanced opponent valuations");
        Check(tables.All(t => overnight.Bid(t, 0) == 0 || overnight.Excluded(t) == 0) &&
              tables.All(t => overnight.Bid(t, 1) == 0 || overnight.Excluded(t) == 1), "Forced learner bid");
        var service = new GwentCardDataService();
        for (int wave = 0; wave < waves; ++wave)
        {
            int start = 79100001 + wave * 1000;
            var mix = new GeneralizationWave(pool.Decks, 1000, start, new Random(start));
            foreach (var policy in new[] { 0, 1, 2 })
            foreach (var seat in new[] { 0, 1 })
                Check(Enumerable.Range(0, 1000).Count(i => mix.Policy(i, seat) == policy) ==
                    (policy == 0 ? 750 : 125), "Seat skew");
            await Parallel.ForEachAsync(Enumerable.Range(0, 1000),
                new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (id, token) =>
                {
                    int seed = start + id;
                    var random = new Random(seed ^ 8081);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(30));
                    GwentServerGame? game = null;
                    Task<int> Choose(Decision d)
                    {
                        var view = PublicEncoder.View(game!, d);
                        var obs = PublicEncoder.Encode(view, game!.CurrentRoundCount, d);
                        int blocked = mix.Policy(id, d.Seat) == 2
                            ? GeneralizationWave.Restrict(obs, d, view, game.CurrentRoundCount) : -1;
                        int pick = random.Next(obs.Choices - (blocked < 0 ? 0 : 1));
                        if (blocked >= 0 && pick >= blocked) ++pick;
                        Check(obs.Actions[pick * PublicObservation.ActionWidth + PublicObservation.ActionMask] == 1,
                              "Masked legal alternative");
                        return Task.FromResult(obs.ToOption(pick));
                    }
                    game = GwentServerGame.CreateCollector(mix.Deck(id, 0), mix.Deck(id, 1), service, seed,
                        Choose, cancellationToken: deadline.Token);
                    try
                    {
                        var result = await game.Play().WaitAsync(deadline.Token);
                        Check(game.IsFinished && result.ValidCount is 2 or 3 && !result.isSurrender &&
                            !result.isSpecial && !game.OperactionList.IsRunning &&
                            game.PlayersStay.All(zone => zone.Count == 0), "Unsettled game");
                    }
                    catch (Exception ex) { throw new InvalidOperationException($"check15 seed {seed}", ex); }
                });
            Console.WriteLine($"check15 {start}..{start + 999} OK");
        }
        Console.WriteLine($"check15 {ids.Count} ids, {waves * 1000} games OK");
    }
}
