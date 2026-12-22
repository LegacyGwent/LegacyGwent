using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using Cynthia.Card;
using Cynthia.Card.AI.Neural;
using Cynthia.Card.Server;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
if (args is ["catalog", var path])
{
    var cards = GwentMap.CardMap.Where(kv => DiyAiCardPool.IsUserDeckCard(kv.Key)).Select(kv =>
    {
        var c = kv.Value;
        return new { id = kv.Key, c.Name, faction = c.Faction.ToString(), group = c.Group.ToString(),
            c.Strength, c.Info, tags = c.Categories.Select(t => t.ToString()) };
    });
    File.WriteAllText(path, JsonSerializer.Serialize(new { schema = PublicObservation.Version,
        version = GwentMap.CardMapVersion.ToString(), ids = GwentMap.CardIdIndexMap, cards }, json));
    return;
}
if (args is ["validate" or "validate-pool", var file])
{
    var pool = StandardPool.Read(file, args[0] == "validate");
    Console.WriteLine(JsonSerializer.Serialize(new { pool.Ruleset, decks = pool.Decks.Length,
        leaders = pool.Decks.Select(d => d.Leader).Distinct().Count(),
        distinctCards = pool.Decks.SelectMany(d => d.Deck).Distinct().Count(),
        factions = pool.Decks.CountBy(d => d.Faction).ToDictionary() }, json));
    return;
}
#if !ARENA_HOLDOUT
if (args is ["openings", var openingPool, var destination, var seedText])
{
    await ChallengeDiagnostics.Openings(openingPool, destination, int.Parse(seedText));
    return;
}
if (args is ["full-kit" or "full-kit-fixed", var kitDirectory, var resultFile, var pairsToTest, var kitConcurrency])
{
    await FullKit.Run(kitDirectory, resultFile, int.Parse(pairsToTest), int.Parse(kitConcurrency), args[0] == "full-kit-fixed");
    return;
}
if (args is ["offline-stress", var package, var samplePath, var total, var parallel])
{
    await AisStress.Run(samplePath, int.Parse(total), int.Parse(parallel), package);
    return;
}
if (args is ["ais-stress", var stressFolder, var matchesToPlay, var concurrency])
{
    await AisStress.Run(stressFolder, int.Parse(matchesToPlay), int.Parse(concurrency));
    return;
}
if (args is ["generate", var output, var count, var shuffleSeed])
{
    var generated = CoverageDecks.Generate(int.Parse(count), int.Parse(shuffleSeed)).Select(deck =>
        new Prototype(deck.Name, GwentMap.CardMap[deck.Leader].Faction.ToString(), deck.Leader,
                      "coverage", deck.Deck.ToArray())).ToArray();
    File.WriteAllText(output, JsonSerializer.Serialize(new StandardPool(DeckRuleset.Standard.Id, generated), json));
    return;
}
if (args is ["check15", var poolPath, var waveCount])
{
    await GeneralizationChecks.Run(StandardPool.Read(poolPath), int.Parse(waveCount));
    return;
}
#endif
if (args.Length != 9) throw new ArgumentException("mode pipe directory waves games tables batch waitMs seed");
string mode = args[0], name = args[1], directory = args[2];
int waves = int.Parse(args[3]), games = int.Parse(args[4]), tables = int.Parse(args[5]),
    batch = int.Parse(args[6]), wait = int.Parse(args[7]), seed = int.Parse(args[8]);
if (batch is < 128 or > 256 || wait is < 1 or > 2 || waves < 1 || games < 1 || tables < 1)
    throw new ArgumentException("Invalid collection configuration.");
bool scheduled = mode is "league" or "benchmark" or "heuristic" or "uniform";
bool watch = mode == "watch-kit";
bool live = watch || mode == "live-bids";
bool adapter = live || Environment.GetEnvironmentVariable("GWENT_V2_ADAPTER") == "1";
bool compact = scheduled || live || mode is "field" or "construction";
bool joint = mode is "train2" or "overnight";
var history = mode == "overnight" ? StandardPool.Read(Path.Combine(directory, "history.json"), false).Decks : null;
bool dynamicPool = compact || joint;
var watchRival = watch ? StandardPool.Read(Path.Combine(directory, "reference.json"), false).Decks : null;
if (watch && (games != 420 || seed != 851000001 || waves != 1 || watchRival!.Length != 105))
    throw new InvalidDataException("Bad watcher sample");
var decks = mode == "probe" ? null : StandardPool.Read(Path.Combine(directory, "pool.json"), !dynamicPool).Decks;
#if ARENA_HOLDOUT
if (waves != 1 || !((mode, games, seed) is ("mirror", 300, 821000001) or ("cross", 3000, 822000001) ||
    ((mode, seed) is ("field", 823000001) or ("construction", 824000001) && games == decks!.Length * 100)))
    throw new ArgumentException("External binary accepts sealed evaluations only.");
var arena = ArenaFixture.Load(Environment.GetEnvironmentVariable("GWENT_ARENA_SNAPSHOT")!);
bool eval = true;
#else
if (!live && !scheduled && !joint && mode is not ("probe" or "train15" or "train" or "eval" or "random" or "greedy" or "versus")) throw new ArgumentException(mode);
bool boss = mode == "eval";
bool fair = mode is "random" or "greedy" or "versus";
bool eval = boss || fair || scheduled || live;
if (fair && (waves != 1 || games != 2 * 30 * 30)) throw new ArgumentException("Incomplete standard fixture.");
if (boss && (waves != 1 || games % 360 != 0)) throw new ArgumentException("Incomplete blind set.");
#endif
var pairs = scheduled ? JsonSerializer.Deserialize<int[][]>(File.ReadAllText(Path.Combine(directory, "pairs.json"))) : null;
if (scheduled && (waves != 1 || pairs == null || games != 2 * pairs.Length ||
    pairs.Any(pair => pair.Length != 2 || pair.Any(i => i < 0 || i >= decks!.Length))))
    throw new InvalidDataException("Wrong paired schedule.");
var service = new GwentCardDataService();
using var pipe = new BatchPipe(name, batch, wait);
bool generalize = joint || mode == "train15";
bool training = generalize || mode == "train";
int startWave = training ? int.Parse(File.ReadAllText(Path.Combine(directory, "version.txt"))) : 0;
for (int wave = startWave; wave < waves; ++wave)
{
    int next = -1;
    // Version belongs to the actual frozen actor, independent of the collection wave.
    var version = training ? int.Parse(File.ReadAllText(Path.Combine(directory, "version.txt"))) : 0;
    if (training && version != wave) throw new InvalidDataException("Unpublished actor version.");
    var rng = new Random(unchecked(seed * 397 ^ wave));
    int[] opponents = Enumerable.Range(0, games).Select(i => mode == "train" && i < games * 3 / 10 ? i % 2 : -1).ToArray();
    rng.Shuffle(opponents);
    int[] deckIds = Enumerable.Range(0, games * 2).Select(i => i % 30).ToArray();
    rng.Shuffle(deckIds);
    var mix = generalize ? new GeneralizationWave(decks!, games, unchecked(seed * 31 + wave), rng, joint, history,
        mode == "overnight" && Environment.GetEnvironmentVariable("GWENT_REFINE_MIX") == "1") : null;
    if (mix != null)
        for (int j = 0; j < games; ++j) opponents[j] = mix.Excluded(j);
    var matches = new object[games];
    var played = generalize ? new IReadOnlyList<string>[games] : null;
    var start = Stopwatch.GetTimestamp();
    async Task Table(int table)
    {
        while (true)
        {
            int id = Interlocked.Increment(ref next);
            if (id >= games) return;
            int gameId = checked(wave * games + id);
            int matchSeed = checked(seed + (eval && (!live || watch) ? id / 2 : gameId));
            int rivalSeat = watch ? 1-id%2 : 1;
            int step = 0, local = 0, blockedR1 = 0, blockedR2 = 0, maskedForced = 0;
#if ARENA_HOLDOUT
            var entry = arena[mode == "mirror" ? id / 6 : id / 2 % arena.Length];
            var a = (mode == "mirror" ? entry.Deck : decks![id / (2 * arena.Length)]).Create();
            var b = entry.Deck.Create();
            var rule = mode == "construction" ? null : entry.Create(matchSeed);
#else
            var a = live ? decks![id % decks.Length].Create() : scheduled ? decks![pairs![id/2][0]].Create() : mix != null ? mix.Deck(id, 0) : decks == null ? GwentDeck.CreateBasicDeck(0) : decks[fair ? id / 60 : boss ? id / 12 % 30 : deckIds[2 * id]].Create();
            var b = live ? decks![(id*37+1+id/decks.Length) % decks.Length].Create() : scheduled ? decks![pairs![id/2][1]].Create() : mix != null ? mix.Deck(id, 1) : decks == null ? GwentDeck.CreateBasicDeck(0) : decks[fair ? id / 2 % 30 : deckIds[2 * id + 1]].Create();
            if (watch)
            {
                var primary = decks![(id/2 * 73) % decks.Length].Create();
                var rival = watchRival![id/2 % watchRival.Length].Create();
                (a,b) = rivalSeat == 1 ? (primary,rival) : (rival,primary);
            }
            var rule = boss ? new RuleSeat(id / 2 % 6, matchSeed) : null;
#endif
            var baseline = mode is "random" or "greedy" or "heuristic" or "uniform" ? new StandardBaseline(mode switch { "heuristic" => "greedy", "uniform" => "random", _ => mode }, unchecked(matchSeed ^ 0x31415926)) : null;
            var trace = eval && !compact ? new List<object>() : null;
            bool risk = false, extra = false;
            int bids = 0;
            var diagnostics = (mode == "overnight" || adapter) ? new ChallengeDiagnostics() : null;
            var firstMover = eval && !live ? (int?)(id % 2) : null;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            GwentServerGame? game = null;
            async Task<int> Choose(Decision d)
            {
                var view = PublicEncoder.View(game!, d);
                bool hasLeader = view.IsMyLeader;
                int index;
                if (rule != null && d.Seat == 1)
                {
                    ++local;
                    index = rule.Choose(view, d);
                }
                else if (d.IsBid && ((live && d.Seat == rivalSeat) || (mix?.Bid(id, d.Seat) ?? 0) > 0))
                {
                    ++local;
                    index = NeuralActionPolicy.BidOption(d, watch ? 1 : live ? 3+(id/decks!.Length)%7 : mix!.Bid(id, d.Seat));
                }
                else if (eval && !live && d.IsBid)
                {
                    ++local;
                    index = Array.FindIndex(d.Options, o => d.Menu.SelectList[o.Index].Name == "1");
                }
                else if (baseline != null && d.Seat == 1)
                {
                    ++local;
                    index = baseline.Choose(view, d);
                }
                else
                {
                    var obs = PublicEncoder.Encode(view, game!.CurrentRoundCount, d);
                    int policy = mix?.Policy(id, d.Seat) ??
                        (d.Seat == opponents[id] || (watch && d.Seat == rivalSeat) || (mode is "versus" or "benchmark" && d.Seat == 1) ? 1 : 0);
                    if (mode == "overnight" || (adapter && eval))
                    {
                        // Training only constrains bids. No learner Pass restriction.
                        bool guard = eval && !(watch && d.Seat == rivalSeat) && !(mode == "benchmark" && d.Seat == 1 &&
                            Environment.GetEnvironmentVariable("GWENT_V1_RIVAL") == "1");
                        if (NeuralActionPolicy.Apply(obs, d, guard))
                            ++diagnostics!.Guarded[d.Seat];
                    }
                    if (policy == 2)
                    {
                        int pass = GeneralizationWave.Restrict(obs, d, view, game.CurrentRoundCount, mix!.Strength(id));
                        if (pass >= 0)
                        {
                            if (game.CurrentRoundCount == 0) ++blockedR1;
                            else ++blockedR2;
                            if (obs.Choices == 2)
                            {
                                ++local;
                                ++maskedForced;
                                int forced = obs.ToOption(1 - pass);
                                diagnostics?.Record(d, view, game.CurrentRoundCount, forced);
                                return forced;
                            }
                        }
                    }
                    var reply = await pipe.Infer(obs, table, gameId, ++step, d.Seat, policy, version);
                    index = obs.ToOption(reply.Action);
                }
                diagnostics?.Record(d, view, game!.CurrentRoundCount, index);
                if (compact && d.IsBid)
                {
                    if (!live && d.Menu.SelectList[d.Options[index].Index].Name != "1")
                        throw new InvalidDataException("Paired evaluation bid mismatch.");
                    ++bids;
                }
                if (compact && d.Seat == 0 && d.Kind == DecisionKind.Turn && game!.CurrentRoundCount == 1 &&
                    view.IsEnemyPlayerPass && view.MyPoint > view.EnemyPoint)
                {
                    risk = true;
                    extra |= d.Options[index].Kind == PointerKind.Card;
                }
                if (trace != null)
                {
                    var op = d.Options[index];
                    var card = d.Kind == DecisionKind.Turn && op.Kind == PointerKind.Card
                        ? view.GetCard(op.Location) : null;
                    trace.Add(new {
                        round = game!.CurrentRoundCount + 1, seat = d.Seat, d.First, kind = d.Kind.ToString(),
                        choice = op.Kind.ToString(), index, row = op.Location?.RowPosition.ToString(),
                        position = op.Location?.CardIndex, menu = op.Index, d.IsBid,
                        card = card == null || (d.Seat == 1 && card.IsConcealCard) ? null : card.CardId,
                        my = view.MyPoint, enemy = view.EnemyPoint, passed = view.IsEnemyPlayerPass,
                        hand = view.MyHandCard.Count, other = view.EnemyHandCard.Count,
                        leader = hasLeader, otherLeader = view.IsEnemyLeader,
                        ongoing = view.MyRowStatus.Concat(view.EnemyRowStatus).Any(status => (int)status != 0)
                    });
                }
                return index;
            }
            GameResult result;
            try
            {
                game = GwentServerGame.CreateCollector(a, b, service, matchSeed, Choose, firstMover, rule?.Player,
                    cancellationToken: deadline.Token);
                result = await game.Play().WaitAsync(deadline.Token);
            }
            catch (Exception error)
            {
                File.WriteAllText(Path.Combine(directory, $"failure-{gameId}.json"), JsonSerializer.Serialize(
                    new { gameId, matchSeed, deck = a.Name, opponent = rule?.Name ?? b.Name,
                        trainingDecks = generalize ? new[] { a, b } : null,
                        step, trace, error = error.ToString() }, json));
                throw new InvalidOperationException($"BO3 {gameId}, seed={matchSeed}, {a.Name} vs {rule?.Name ?? b.Name}, step={step}", error);
            }
            if ((compact && bids != 2) || !game.IsFinished || result.isSurrender || result.isSpecial || result.ValidCount is not (2 or 3) ||
                game.RoundCount != result.ValidCount || game.OperactionList.IsRunning ||
                game.PlayersStay.Any(zone => zone.Count != 0) || Math.Max(result.RedWinCount, result.BlueWinCount) != 2 ||
                step + local + game.HeadlessForced != game.HeadlessSteps ||
                (firstMover.HasValue && firstMover != game.RedCoin[0]))
                throw new InvalidDataException($"Unsettled BO3 {wave}/{id}.");
            if (played != null) played[id] = game.HeadlessPlays;
            matches[id] = new { mode, id = gameId, table, seed = matchSeed, first = game.RedCoin[0], rounds = result.ValidCount,
#if ARENA_HOLDOUT
                rank = entry.Rank, pilot = rule?.Player.GetType().Name ?? "EntityNet",
                mirrorIdentity = a.Leader == b.Leader && a.Deck.SequenceEqual(b.Deck),
#endif
                deck = a.Name, opponent = rule?.Name ?? b.Name, frozen = opponents[id],
                score0 = game.RedCoin[0] == 0 ? result.RedScore : result.BlueScore,
                score1 = game.RedCoin[0] == 1 ? result.RedScore : result.BlueScore,
                starts = game.RedCoin, shortfalls = game.HeadlessShortfalls, trace, fallbacks = rule?.Fallbacks, reasons = rule?.FallbackReasons, local,
                risk, extra, bids, diagnostics, fixedOpponentBid = mix?.Bid(id, opponents[id]) ?? 0, strength = mix?.Strength(id) ?? 0, pressure = mix?.Pressure(id) ?? false, blockedR1, blockedR2, maskedForced,
                result0 = Math.Sign(game.PlayersWinCount[0] - game.PlayersWinCount[1]), step, forced = game.HeadlessForced };
        }
    }
    await Task.WhenAll(Enumerable.Range(0, Math.Min(games, tables)).Select(t => Task.Run(() => Table(t))));
    double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
    File.WriteAllText(Path.Combine(directory, "wave.json"), JsonSerializer.Serialize(new { wave, seconds, matches, exposure = mix?.Exposure(played!) }, json));
    await pipe.Barrier(wave, games);
}
