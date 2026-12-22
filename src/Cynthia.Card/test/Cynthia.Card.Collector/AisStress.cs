using System.Diagnostics;
using System.Text.Json;
using Cynthia.Card;
using Cynthia.Card.AI.Neural;
using Cynthia.Card.Server;
using Microsoft.Extensions.Logging.Abstractions;

internal static class AisStress
{
    public static async Task Run(string directory, int total, int tables, string? package = null)
    {
        if (total < 1 || tables < 1) throw new ArgumentOutOfRangeException();
        Directory.CreateDirectory(directory);
        using var sample = new StreamWriter(new FileStream(Path.Combine(directory, "samples.jsonl"), FileMode.CreateNew));
        var pool = package == null ? new AisPool() :
            new AisPool(File.ReadAllText(Path.Combine(package, "ai-deck-pool.json")));
        using var cpu = new NeuralInferenceService(pool, NullLogger<NeuralInferenceService>.Instance,
            package == null ? AisPool.Asset("model.onnx") : Path.Combine(package, "model.onnx"));
        var cards = new GwentCardDataService();
        var clock = Stopwatch.StartNew();
        var times = new List<long>();
        var kinds = new long[5];
        var sampleCounts = new int[5];
        int finished = 0, thirds = 0, traces = 0;
        using var process = Process.GetCurrentProcess();
        var windows = new List<object>();
        for (int start = 0; start < total; start += 100)
        {
            var ids = Enumerable.Range(start, Math.Min(100, total - start));
            await Parallel.ForEachAsync(ids, new ParallelOptions { MaxDegreeOfParallelism = tables }, async (id, ct) =>
            {
                int seed = 715000001 + id;
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromMinutes(2));
                var left = pool.Decks[id % pool.Decks.Count];
                var right = pool.Decks[new Random(seed).Next(pool.Decks.Count)];
                GwentServerGame game = null!;
                game = GwentServerGame.CreateCollector(left.Create(), right.Create(), cards, seed, d =>
                {
                    if (pool.PoolVersion == "v1" && d.IsBid) return Task.FromResult(Array.FindIndex(d.Options, o => d.Menu.SelectList[o.Index].Name == "1"));
                    long tick = Stopwatch.GetTimestamp();
                    var obs = PublicEncoder.Encode(game, d);
                    if (pool.PoolVersion != "v1") NeuralActionPolicy.Apply(obs, d, true);
                    var (action, logProbs, value) = cpu.Evaluate(obs);
                    int option = obs.ToOption(action);
                    long elapsed = Stopwatch.GetTimestamp() - tick;
                    if (obs.Actions[action * PublicObservation.ActionWidth + PublicObservation.ActionMask] != 1 ||
                        (uint)option >= d.Options.Length) throw new InvalidDataException("Illegal ONNX response");
                    lock (times)
                    {
                        times.Add(elapsed);
                        ++kinds[(int)d.Kind];
                        if (traces < 2400 && sampleCounts[(int)d.Kind] < 600)
                        {
                            sample.WriteLine(JsonSerializer.Serialize(new { seed, kind = d.Kind.ToString(),
                                entities = obs.Entities, actions = obs.Actions, log_probs = logProbs, value, action },
                                new JsonSerializerOptions { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals }));
                            ++sampleCounts[(int)d.Kind];
                            if (++traces == 2400) sample.Flush();
                        }
                    }
                    return Task.FromResult(option);
                }, firstMover: pool.PoolVersion == "v1" ? id % 2 : null, cancellationToken: limit.Token);
                var result = await game.Play().WaitAsync(limit.Token);
                if (result.ValidCount is not (2 or 3) || result.isSurrender ||
                    Math.Max(result.RedWinCount, result.BlueWinCount) != 2 || !game.IsFinished)
                    throw new InvalidDataException($"Incomplete BO3 at {seed}");
                Interlocked.Increment(ref finished);
                if (result.ValidCount == 3) Interlocked.Increment(ref thirds);
            });
            sample.Flush();
            long live = GC.GetTotalMemory(true);
            process.Refresh();
            var stats = new { finished, decisions = times.Count, samples = traces, live, rss = process.WorkingSet64,
                privateBytes = process.PrivateMemorySize64, seconds = clock.Elapsed.TotalSeconds };
            Console.WriteLine(JsonSerializer.Serialize(stats));
            windows.Add(stats);
        }
        times.Sort();
        double Percentile(double f) => times[(int)Math.Ceiling(f * times.Count)-1] * 1000.0 / Stopwatch.Frequency;
        var report = new { total, tables, finished, thirds, decisions = times.Count, samples = traces,
            sampleCounts, kinds, p50 = Percentile(.5), p95 = Percentile(.95), p99 = Percentile(.99),
            seconds = clock.Elapsed.TotalSeconds, cpu.Fallbacks, windows,
            runtime = Environment.Version.ToString(), processors = Environment.ProcessorCount,
            tieredPgo = Environment.GetEnvironmentVariable("DOTNET_TieredPGO") ?? "runtime default" };
        File.WriteAllText(Path.Combine(directory, "stress.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        if (finished != total || cpu.Fallbacks != 0 || (total >= 1000 && traces < 2000))
            throw new InvalidDataException("Incomplete CPU validation.");
    }
}
