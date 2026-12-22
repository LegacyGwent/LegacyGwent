#if !ARENA_HOLDOUT
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Cynthia.Card;
using Cynthia.Card.AI.Neural;
using Cynthia.Card.Server;
using Microsoft.Extensions.Logging.Abstractions;

// Post-examination CPU comparison of the two complete, independently frozen packages.
internal static class FullKit
{
    private const int ScheduleSeed = 841000001;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private sealed record Package(AisPool Pool, string ManifestFile, string ModelFile, string ManifestSha, string ModelSha);
    private sealed record Pair(int V2, int V1, int Seed);
    private sealed record Match(int V2Seat, int First, int V2Result, int Rounds, int Steps, int Forced,
        int[] UnsafeOpportunities, int[] HandCardsR1, ChallengeDiagnostics Diagnostics, string ChoicesSha);
    private sealed record PairedResult(Pair Pair, Match Left, Match Right)
    {
        public double V2Score => (Left.V2Result + Right.V2Result + 2) / 4.0;
        public IEnumerable<Match> Matches => new[] { Left, Right };
    }

    private static string Sha(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(file));
    }

    private static Package ReadPackage(string directory, string version)
    {
        string manifest = Path.Combine(directory, "ai-deck-pool.json");
        string model = Path.Combine(directory, "model.onnx");
        byte[] payload = File.ReadAllBytes(manifest);
        string manifestSha = Convert.ToHexStringLower(SHA256.HashData(payload));
        var pool = new AisPool(System.Text.Encoding.UTF8.GetString(payload));
        string modelSha = Sha(model);
        if (pool.PoolVersion != version || modelSha != pool.ModelSha256)
            throw new InvalidDataException($"Wrong package version or model digest for {version}.");
        return new Package(pool, manifest, model, manifestSha, modelSha);
    }

    private static void VerifyPackage(Package package)
    {
        if (Sha(package.ManifestFile) != package.ManifestSha || Sha(package.ModelFile) != package.ModelSha)
            throw new InvalidDataException($"Package {package.Pool.PoolVersion} changed during the comparison.");
    }

    private static Pair[] Schedule(int v2, int v1, int pairCount)
    {
        int size = checked(v2 * v1);
        int total = pairCount == 0 ? size : pairCount;
        var rng = new Random(ScheduleSeed);
        var result = new Pair[total];
        var indices = Enumerable.Range(0, size).ToArray();
        for (int i = 0; i < total; i++)
        {
            if (i % size == 0) rng.Shuffle(indices);
            int index = indices[i % size];
            result[i] = new Pair(index / v1, index % v1, checked(ScheduleSeed + i));
        }
        return result;
    }

    private static async Task<Match> Play(Pair pair, int v2Seat, Package v2, Package v1,
        NeuralInferenceService cpu2, NeuralInferenceService cpu1, GwentCardDataService cards, bool fixedPrice, CancellationToken token)
    {
        var seats = new AisDeck[2];
        seats[v2Seat] = v2.Pool.Decks[pair.V2];
        seats[1 - v2Seat] = v1.Pool.Decks[pair.V1];
        var diagnostics = new ChallengeDiagnostics();
        var unsafeOpportunities = new int[2];
        var handCardsR1 = new int[2];
        int decisions = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        GwentServerGame? game = null;

        Task<int> Choose(Decision d)
        {
            deadline.Token.ThrowIfCancellationRequested();
            var cpu = d.Seat == v2Seat ? cpu2 : cpu1;
            var view = PublicEncoder.View(game!, d);
            int round = game!.CurrentRoundCount;
            // The retired v1 policy exists only in this offline evaluator.
            int option;
            if (d.IsBid && (fixedPrice || d.Seat != v2Seat))
                option = NeuralActionPolicy.BidOption(d, 1);
            else if (d.Seat == v2Seat)
                option = cpu.Choose(d, () => PublicEncoder.Encode(view, round, d));
            else
            {
                var obs = PublicEncoder.Encode(view, round, d);
                option = obs.ToOption(cpu.Evaluate(obs).Action);
            }
            if (cpu.Fallbacks != 0 || (uint)option >= d.Options.Length)
                throw new InvalidDataException($"Fallback or illegal choice in {seats[d.Seat].AiId}.");
            var chosen = d.Options[option];
            if (d.IsBid && diagnostics.Bids[d.Seat] != int.MinValue)
                throw new InvalidDataException("Repeated opening bid.");
            if (d.Kind == DecisionKind.Turn)
            {
                if (view.EnemyWinCount == 1 && view.MyPoint <= view.EnemyPoint &&
                    d.Options.Any(op => op.Kind == PointerKind.Card)) ++unsafeOpportunities[d.Seat];
                if (round == 0 && chosen.Kind == PointerKind.Card && chosen.Location.RowPosition == RowPosition.MyHand)
                    ++handCardsR1[d.Seat];
            }
            diagnostics.Record(d, view, round, option);
            ++decisions;
            // Stable, compact evidence for serial/parallel reproducibility without retaining whole traces.
            Span<int> choice = stackalloc int[] { round, d.Seat, (int)d.Kind, option, d.Options.Length };
            hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(choice));
            return Task.FromResult(option);
        }

        try
        {
            game = GwentServerGame.CreateCollector(seats[0].Create(), seats[1].Create(), cards,
                pair.Seed, Choose, cancellationToken: deadline.Token);
            int initialFirst = game.RedCoin[0];
            for (int seat = 0; seat < 2; seat++)
            {
                var deck = game.Players[seat].Deck;
                if (deck.Id != seats[seat].AiId || deck.Leader != seats[seat].Leader ||
                    !deck.Deck.SequenceEqual(seats[seat].Deck))
                    throw new InvalidDataException("Deck identity did not follow the physical seat.");
            }
            var result = await game.Play().WaitAsync(deadline.Token);
            int first = game.RedCoin[0];
            int other = 1 - v2Seat;
            if (!game.IsFinished || result.isSurrender || result.isSpecial || result.ValidCount is not (2 or 3) ||
                game.RoundCount != result.ValidCount || Math.Max(result.RedWinCount, result.BlueWinCount) != 2 ||
                game.OperactionList.IsRunning || game.PlayersStay.Any(zone => zone.Count != 0) ||
                decisions + game.HeadlessForced != game.HeadlessSteps || first is not (0 or 1) ||
                diagnostics.Bids[other] != 1 || (fixedPrice && diagnostics.Bids[v2Seat] != 1) ||
                diagnostics.Bids[v2Seat] is < NeuralActionPolicy.MinBid or > NeuralActionPolicy.MaxBid ||
                (diagnostics.Bids[v2Seat] > diagnostics.Bids[other] && first != other) ||
                (diagnostics.Bids[v2Seat] < diagnostics.Bids[other] && first != v2Seat) ||
                (diagnostics.Bids[v2Seat] == diagnostics.Bids[other] && first != initialFirst) ||
                diagnostics.UnsafePass[v2Seat] != 0 || cpu1.Fallbacks != 0 || cpu2.Fallbacks != 0)
                throw new InvalidDataException("Incomplete BO3, bidding mismatch or policy violation.");
            int outcome = Math.Sign(game.PlayersWinCount[v2Seat] - game.PlayersWinCount[other]);
            if (outcome != Math.Sign(first == v2Seat ? result.RedWinCount - result.BlueWinCount : result.BlueWinCount - result.RedWinCount))
                throw new InvalidDataException("Settlement attributed to the wrong physical seat.");
            return new Match(v2Seat, first, outcome, result.ValidCount, game.HeadlessSteps, game.HeadlessForced,
                unsafeOpportunities, handCardsR1, diagnostics, Convert.ToHexStringLower(hash.GetHashAndReset()));
        }
        catch (Exception error)
        {
            throw new InvalidOperationException($"FullKit seed={pair.Seed}, v2 seat={v2Seat}, {seats[0].AiId} vs {seats[1].AiId}, decision={decisions}", error);
        }
    }

    private static double? Rate(int count, int total) => total == 0 ? null : (double)count / total;

    private static object Outcomes(IEnumerable<Match> source, bool v2)
    {
        var outcomes = source.Select(m => v2 ? m.V2Result : -m.V2Result).ToArray();
        int wins = outcomes.Count(x => x > 0), draws = outcomes.Count(x => x == 0), losses = outcomes.Count(x => x < 0);
        return new { games = outcomes.Length, wins, draws, losses, winRate = Rate(wins, outcomes.Length),
            scoreRate = outcomes.Length == 0 ? (double?)null : (wins + .5 * draws) / outcomes.Length };
    }

    private static object Confidence(PairedResult[] pairs, bool v2)
    {
        double[] scores = pairs.Select(p => v2 ? p.V2Score : 1 - p.V2Score).ToArray();
        double[] wins = pairs.Select(p => p.Matches.Count(m => (v2 ? m.V2Result : -m.V2Result) > 0) / 2.0).ToArray();
        object Interval(double[] values)
        {
            double mean = values.Average();
            double? margin = values.Length < 2 ? null : 1.959963984540054 *
                Math.Sqrt(values.Sum(x => Math.Pow(x - mean, 2)) / (values.Length - 1) / values.Length);
            return new { mean, lower = margin.HasValue ? Math.Max(0, mean - margin.Value) : (double?)null,
                upper = margin.HasValue ? Math.Min(1, mean + margin.Value) : (double?)null };
        }
        return new { pairs = scores.Length, confidence = .95,
            method = "normal approximation, standard error of paired-seed mean rates",
            scoreRate = Interval(scores), winRate = Interval(wins) };
    }

    private static object Diagnostics(IEnumerable<Match> source, bool v2)
    {
        var matches = source.ToArray();
        int Seat(Match m) => v2 ? m.V2Seat : 1 - m.V2Seat;
        var first = matches.Where(m => m.First == Seat(m)).ToArray();
        var second = matches.Where(m => m.First != Seat(m)).ToArray();
        int Sum(Func<Match, int, int> metric) => matches.Sum(m => metric(m, Seat(m)));
        int FirstPass(Func<Match, int, int> played, int limit) => first.Count(m =>
            m.Diagnostics.Passed[Seat(m)] && played(m, Seat(m)) <= limit);
        int[] histogram = Enumerable.Range(0, 13).Select(bid => matches.Count(m => m.Diagnostics.Bids[Seat(m)] == bid)).ToArray();
        int zero = FirstPass((m, s) => m.Diagnostics.Cards[s], 0), early = FirstPass((m, s) => m.Diagnostics.Cards[s], 1);
        int zeroHand = FirstPass((m, s) => m.HandCardsR1[s], 0), earlyHand = FirstPass((m, s) => m.HandCardsR1[s], 1);
        int unsafePass = Sum((m, s) => m.Diagnostics.UnsafePass[s]);
        int opportunities = Sum((m, s) => m.UnsafeOpportunities[s]);
        int exposedTurns = Sum((m, s) => m.Diagnostics.Turns[s]);
        int burn25 = Sum((m, s) => m.Diagnostics.Burn25[s]), burn45 = Sum((m, s) => m.Diagnostics.Burn45[s]);
        return new {
            outcomes = Outcomes(matches, v2), first = Outcomes(first, v2), second = Outcomes(second, v2),
            bid = new { histogram = Enumerable.Range(0, 13).ToDictionary(x => x, x => histogram[x]),
                mean = matches.Length == 0 ? (double?)null : (double)histogram.Select((count, bid) => count * bid).Sum() / matches.Length },
            openingPass = new { firstGames = first.Length, zero, atMostOne = early,
                zeroRate = Rate(zero, first.Length), atMostOneRate = Rate(early, first.Length),
                zeroHand, atMostOneHand = earlyHand, zeroHandRate = Rate(zeroHand, first.Length),
                atMostOneHandRate = Rate(earlyHand, first.Length) },
            unsafePass = new { opportunities, count = unsafePass, rate = Rate(unsafePass, opportunities) },
            burn = new { exposedTurns, burn25, burn45, rate25 = Rate(burn25, exposedTurns), rate45 = Rate(burn45, exposedTurns),
                games25 = matches.Count(m => m.Diagnostics.Peak[Seat(m)] >= 25),
                games45 = matches.Count(m => m.Diagnostics.Peak[Seat(m)] >= 45) }
        };
    }

    internal static async Task Run(string v2Directory, string output, int pairCount, int concurrency, bool fixedPrice)
    {
        if (pairCount < 0 || concurrency < 1) throw new ArgumentOutOfRangeException();
        string v1Directory = Environment.GetEnvironmentVariable("GWENT_OFFLINE_V1_PACKAGE")
            ?? throw new InvalidOperationException("Point GWENT_OFFLINE_V1_PACKAGE to an independent v1 package.");
        if (Path.GetFullPath(v2Directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Equals(Path.GetFullPath(v1Directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Require an independent offline v2 package directory.", nameof(v2Directory));
        if (File.Exists(output) || Directory.Exists(output)) throw new IOException("Output already exists.");
        var v1 = ReadPackage(v1Directory, "v1");
        var v2 = ReadPackage(Path.GetFullPath(v2Directory), "v2");
        var logger = NullLogger<NeuralInferenceService>.Instance;
        using var cpu1 = new NeuralInferenceService(v1.Pool, logger, v1.ModelFile);
        using var cpu2 = new NeuralInferenceService(v2.Pool, logger, v2.ModelFile);
        if (!cpu1.IsReady() || !cpu2.IsReady()) throw new InvalidDataException("Unable to initialize both validated CPU sessions.");
        VerifyPackage(v1);
        VerifyPackage(v2);
        var schedule = Schedule(v2.Pool.Decks.Count, v1.Pool.Decks.Count, pairCount);
        var results = new PairedResult[schedule.Length];
        var cards = new GwentCardDataService();
        var timer = Stopwatch.StartNew();
        Console.WriteLine(JsonSerializer.Serialize(new { phase = "full-kit", pairs = schedule.Length,
            v1 = v1.Pool.Decks.Count, v2 = v2.Pool.Decks.Count, concurrency }));
        for (int start = 0; start < schedule.Length; start += 100)
        {
            int count = Math.Min(100, schedule.Length - start);
            await Parallel.ForEachAsync(Enumerable.Range(start, count), new ParallelOptions { MaxDegreeOfParallelism = concurrency }, async (id, token) =>
            {
                Pair pair = schedule[id];
                var left = await Play(pair, 0, v2, v1, cpu2, cpu1, cards, fixedPrice, token);
                var right = await Play(pair, 1, v2, v1, cpu2, cpu1, cards, fixedPrice, token);
                results[id] = new PairedResult(pair, left, right);
            });
            Console.WriteLine(JsonSerializer.Serialize(new { pairsFinished = start + count,
                matchesFinished = 2 * (start + count), seconds = timer.Elapsed.TotalSeconds }));
        }
        if (results.Any(p => p == null || p.Left.V2Seat != 0 || p.Right.V2Seat != 1) || cpu1.Fallbacks != 0 || cpu2.Fallbacks != 0)
            throw new InvalidDataException("Missing paired results or CPU fallbacks.");
        VerifyPackage(v1);
        VerifyPackage(v2);
        var matches = results.SelectMany(p => p.Matches).ToArray();
        object Identity(Package p, NeuralInferenceService cpu) => new { version = p.Pool.PoolVersion, decks = p.Pool.Decks.Count,
            manifestSha256 = p.ManifestSha, modelSha256 = p.ModelSha, checkpointSha256 = p.Pool.CheckpointSha256, cpu.Fallbacks };
        object ByFaction(bool candidate) => results.GroupBy(p => candidate ? v2.Pool.Decks[p.Pair.V2].Faction : v1.Pool.Decks[p.Pair.V1].Faction)
            .OrderBy(g => g.Key).ToDictionary(g => g.Key, g => new { results = Outcomes(g.SelectMany(p => p.Matches), candidate), ci95 = Confidence(g.ToArray(), candidate) });
        var report = new {
            comparison = fixedPrice
                ? "bid control only; both locked to one, paired physical seats, CPU ONNX"
                : "v2 full package versus v1 full package; native bids, paired physical seats, CPU ONNX",
            scheduleSeed = ScheduleSeed, pairs = results.Length, matches = matches.Length, concurrency,
            uniqueDeckPairs = results.Select(p => (p.Pair.V2, p.Pair.V1)).Distinct().Count(),
            fullCrossPairs = v1.Pool.Decks.Count * v2.Pool.Decks.Count,
            scheduleSha256 = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(schedule))),
            resultsSha256 = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(results))),
            v2 = new { package = Identity(v2, cpu2), ci95 = Confidence(results, true), stats = Diagnostics(matches, true), byFaction = ByFaction(true) },
            v1 = new { package = Identity(v1, cpu1), ci95 = Confidence(results, false), stats = Diagnostics(matches, false), byFaction = ByFaction(false) },
            factionMatchups = results.GroupBy(p => $"{v2.Pool.Decks[p.Pair.V2].Faction}/{v1.Pool.Decks[p.Pair.V1].Faction}")
                .OrderBy(g => g.Key).ToDictionary(g => g.Key, g => new { v2 = Outcomes(g.SelectMany(p => p.Matches), true), ci95 = Confidence(g.ToArray(), true) }),
            definitions = new {
                openingPass = "Voluntary round-one Pass as natural first mover; card counts include leader unless named Hand.",
                unsafePass = "Voluntary Pass when the enemy has one round win, own visible score <= enemy score and a Card option exists.",
                burn = "Visible row >=25 or >=45 on an opposing non-forced turn decision; an exposure proxy, independent of actual enemy removal options."
            },
            thirds = matches.Count(m => m.Rounds == 3), decisions = matches.Sum(m => m.Steps - m.Forced),
            forced = matches.Sum(m => m.Forced), seconds = timer.Elapsed.TotalSeconds
        };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        await JsonSerializer.SerializeAsync(stream, report, Json);
    }
}
#endif
