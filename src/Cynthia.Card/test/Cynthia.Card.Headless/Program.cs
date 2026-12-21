using Cynthia.Card.AI.Neural;
using System.Diagnostics;
using System.Text.Json;
using Cynthia.Card;
using Cynthia.Card.Server;

var options = new Dictionary<string, string> {
    ["--games"] = "1000", ["--tables"] = "256", ["--seed"] = "20261221",
    ["--timeout-ms"] = "30000", ["--max-steps"] = "300",
    ["--out"] = Path.Combine("work", $"headless-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}")
};
for (int i = 0; i < args.Length; i += 2)
{
    if (!options.ContainsKey(args[i]) || i + 1 == args.Length)
        throw new ArgumentException("Expected option/value pairs for " + string.Join(", ", options.Keys));
    options[args[i]] = args[i + 1];
}
int Positive(string key) => int.TryParse(options[key], out int n) && n > 0
    ? n : throw new ArgumentException(key);
int games = Positive("--games"), tables = Math.Min(games, Positive("--tables"));
int seed = int.Parse(options["--seed"]), maxSteps = Positive("--max-steps");
int timeout = Positive("--timeout-ms");
string output = Path.GetFullPath(options["--out"]);
Directory.CreateDirectory(output);
using var failures = new StreamWriter(File.Open(Path.Combine(output, "failures.jsonl"), FileMode.CreateNew));
var rules = DeckRuleset.Standard;
var cards = new GwentCardDataService();
var completed = new Match?[games];
int next = -1, running = 0, peak = 0, errors = 0, timeouts = 0;
var process = Process.GetCurrentProcess();
var startCpu = process.TotalProcessorTime;
long memory = GC.GetTotalAllocatedBytes(true);
int[] collections = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
var clock = Stopwatch.StartNew();

async Task Table()
{
    while (Volatile.Read(ref timeouts) == 0)
    {
        int id = Interlocked.Increment(ref next);
        if (id >= games) return;
        int matchSeed = unchecked(seed + id);
        var rng = new Random(matchSeed);
        DeckModel? first = null, second = null;
        GwentServerGame? game = null;
        var choices = new int[Enum.GetValues<HeadlessChoice>().Length];
        var trace = new List<int>();
        var start = Stopwatch.GetTimestamp();
        try
        {
            first = rules.Sample(rng);
            second = rules.Sample(rng);
            var playerRng = new[] { new Random(rng.Next()), new Random(rng.Next()) };
            int Choose(int seat, HeadlessChoice kind, int count)
            {
                ++choices[(int)kind];
                int action = playerRng[seat].Next(count);
                trace.Add(action);
                return action;
            }
            using var deadline = new CancellationTokenSource();
            game = GwentServerGame.CreateHeadless(first, second, cards, matchSeed, Choose, maxSteps, deadline.Token);
            deadline.CancelAfter(timeout);
            var n = Interlocked.Increment(ref running);
            int seen;
            while ((seen = Volatile.Read(ref peak)) < n && Interlocked.CompareExchange(ref peak, n, seen) != seen) { }
            GameResult result;
            var play = game.Play();
            try { result = await play.WaitAsync(deadline.Token); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                // Stop admitting games, cancel at the next engine boundary, and observe
                // late faults even if a stalled effect ignores cancellation.
                Interlocked.Increment(ref timeouts);
                _ = play.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                throw new TimeoutException($"BO3 exceeded {timeout} ms.");
            }
            finally { Interlocked.Decrement(ref running); }
            Validate(game, result, trace.Count);
            completed[id] = new Match(matchSeed, first.Leader, second.Leader, first.Name, second.Name,
                game.RedCoin[0], result.ValidCount, result.RedScore, result.BlueScore,
                result.RedWinCount, result.BlueWinCount, choices, game.HeadlessForced,
                first.Deck.Concat(second.Deck).Append(first.Leader).Append(second.Leader).Distinct().ToArray(),
                game.HeadlessPlays.ToArray(),
                trace.ToArray(), game.HeadlessShortfalls, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        catch (Exception error)
        {
            Interlocked.Increment(ref errors);
            // Only immutable setup is safe to read after a timeout. Never retry or reuse the table.
            var json = JsonSerializer.Serialize(new {
                seed = matchSeed, ruleset = rules.Id, maxSteps, timeout,
                first = new { first?.Leader, first?.Deck }, second = new { second?.Leader, second?.Deck },
                steps = error is TimeoutException ? null : game?.HeadlessSteps,
                actions = error is TimeoutException ? null : trace,
                error = error.ToString()
            });
            lock (failures) { failures.WriteLine(json); failures.Flush(); }
        }
    }
}

await Task.WhenAll(Enumerable.Range(0, tables).Select(_ => Table()));
clock.Stop();
double seconds = clock.Elapsed.TotalSeconds;
long allocated = GC.GetTotalAllocatedBytes(true) - memory;
double cpuSeconds = (process.TotalProcessorTime - startCpu).TotalSeconds;
var good = completed.OfType<Match>().ToArray();
var decisions = Enum.GetValues<HeadlessChoice>().ToDictionary(k => k.ToString(), k => good.Sum(m => m.Choices[(int)k]));
int count = decisions.Values.Sum();
var played = good.SelectMany(m => m.Plays).ToHashSet();
var dealt = good.SelectMany(m => m.InDecks).ToHashSet();
var summary = new {
    ruleset = rules.Id, cardMapVersion = GwentMap.CardMapVersion.ToString(),
    runtime = Environment.Version.ToString(), logicalProcessors = Environment.ProcessorCount,
    serverGC = System.Runtime.GCSettings.IsServerGC, games, seed, tables, peakInFlight = peak, timeout, maxSteps,
    completed = good.Length, errors, timeouts, seconds, cpuSeconds, allocatedBytes = allocated,
    gc = collections.Select((n, i) => GC.CollectionCount(i) - n).ToArray(),
    twoRounds = good.Count(m => m.Rounds == 2), threeRounds = good.Count(m => m.Rounds == 3),
    draws = good.Count(m => m.RedWins == m.BlueWins), decisions, totalDecisions = count,
    forced = good.Sum(m => m.Forced), peakSteps = good.Select(m => m.Choices.Sum() + m.Forced).DefaultIfEmpty().Max(),
    decisionsPerSecond = count / seconds, bo3PerHour = good.Length * 3600.0 / seconds,
    factionSeats = good.SelectMany(m => new[] { m.FirstFaction, m.SecondFaction }).CountBy(x => x).ToDictionary(),
    shortfalls = good.SelectMany(m => m.Shortfalls).CountBy(k => k).ToDictionary(),
    mapKeys = GwentMap.CardMap.Count, eligible = StressDecks.Active.Length,
    inDecks = dealt.Count, activeInPlays = StressDecks.Active.Count(played.Contains),
    playedKeys = played.Count, absentFromPlays = StressDecks.Active.Where(k => !played.Contains(k)).ToArray(),
    gate = games >= 1000 && peak >= 256 && good.Length == games && count / seconds >= 3000
};
var report = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true });
File.WriteAllText(Path.Combine(output, "summary.json"), report);
File.WriteAllLines(Path.Combine(output, "matches.jsonl"), good.Select(m => JsonSerializer.Serialize(m)));
Console.WriteLine(report);
return errors > 0 ? 1 : games >= 1000 && tables >= 256 && !summary.gate ? 2 : 0;

static void Validate(GwentServerGame game, GameResult result, int decisions)
{
    if (!game.IsFinished || result.isSurrender || result.isSpecial || result.ValidCount is not (2 or 3) ||
        game.RoundCount != result.ValidCount || game.OperactionList.IsRunning ||
        game.PlayersStay.Any(zone => zone.Count != 0) || decisions + game.HeadlessForced != game.HeadlessSteps)
        throw new InvalidOperationException("Incomplete game, unresolved effects or inconsistent decision count.");
    int red = 0, blue = 0;
    for (int i = 0; i < result.ValidCount; i++)
    {
        if (Math.Max(red, blue) >= 2) throw new InvalidOperationException("Played beyond match point.");
        if (result.RedScore[i] >= result.BlueScore[i]) red++;
        if (result.RedScore[i] <= result.BlueScore[i]) blue++;
    }
    var status = red == blue ? GameStatus.Draw : red > blue ? GameStatus.Win : GameStatus.Lose;
    if (Math.Max(red, blue) != 2 || red != result.RedWinCount || blue != result.BlueWinCount ||
        status != result.RedPlayerGameResultStatus)
        throw new InvalidOperationException("BO3 scores and settlement disagree.");
}

internal sealed record Match(int Seed, string FirstLeader, string SecondLeader, string FirstFaction,
    string SecondFaction, int FirstMover, int Rounds, int[] RedScore, int[] BlueScore,
    int RedWins, int BlueWins, int[] Choices, int Forced, string[] InDecks, string[] Plays,
    int[] Actions, IReadOnlyList<string> Shortfalls, double Milliseconds);
