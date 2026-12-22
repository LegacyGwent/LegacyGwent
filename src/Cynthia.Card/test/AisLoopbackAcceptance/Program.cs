using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Cynthia.Card;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;

internal static partial class Program
{
    private static readonly string[] DefaultCases = { "ais:greedy", "AiS:pass", "ais#:tie", "ais#f:surrender" };
    private static readonly Regex AiName = new("^(怪兽|帝国|北方|松鼠|群岛)[一二三四五六七八九十]+号v2$", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions OutputJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private sealed record Scenario(string Password, string Strategy);
    private sealed record Options(Uri Endpoint, DeckModel Deck, IReadOnlyList<Scenario> Cases, TimeSpan Timeout,
        ArchiveProbe Archive, int SamplingTrials);
    private sealed record CaseEvidence(string Player, string Login, string Ai, GameStatus Outcome, bool Surrendered, int Rounds);
    private sealed record RoundEvidence(string Outcome, int PlayerPoints, int AiPoints, int PlayerCrowns, int AiCrowns);
    private sealed class ProbeFailure(string message) : Exception(message);

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.Length == 0 || args.Contains("--help"))
        {
            Console.WriteLine("AisLoopbackAcceptance --url http://127.0.0.1:PORT/hub/gwent --mongo mongodb://127.0.0.1:PORT --pool V2_FILE --history-pool V1_FILE [--faction Monsters --rank 1 --sampling-trials 12] [--case ais:greedy --case AiS:pass ...] [--timeout-seconds 180]");
            Console.WriteLine("Before startup, optional local seed: --seed --mongo mongodb://127.0.0.1:PORT --pool V2_FILE --history-pool V1_FILE");
            Console.WriteLine("Modes: greedy, random, pass, tie, surrender. Uses the selected valid v2 pool deck. Default cases: " + string.Join(", ", DefaultCases));
            return args.Length == 0 ? 2 : 0;
        }
        try
        {
            if (args is ["--self-test"])
            {
                SelfTest();
                Console.WriteLine("PASS: local guards, variant parser and prompt decisions (no network)");
                return 0;
            }
            if (args.Contains("--seed"))
            {
                var seedOptions = Parse(args, seed: true);
                await seedOptions.Archive.SeedAsync();
                return 0;
            }
            var options = Parse(args);
            await options.Archive.VerifyBoardsAsync(options.Endpoint);
            var cases = options.Cases.Concat(Enumerable.Range(0, options.SamplingTrials)
                .Select(i => new Scenario("ais", "surrender"))).ToArray();
            var evidence = new List<ArchiveEvidence>();
            var run = Guid.NewGuid().ToString("N")[..10];
            Console.WriteLine($"START run={run} cases={cases.Length} deck={options.Deck.Name} leader={options.Deck.Leader}");
            int failures = 0;
            for (int i = 0; i < cases.Length; ++i)
            {
                var scenario = cases[i];
                string nickname = $"AIS验收-{run}-{i + 1:00}";
                try
                {
                    var result = await RunCase(options, scenario, nickname, Random.Shared.Next());
                    evidence.Add(await options.Archive.VerifyMatchAsync(result, options.Endpoint));
                }
                catch (Exception error)
                {
                    // Server errors can contain request data. Report a private-probe failure
                    // or a public exception type, never arbitrary exception strings.
                    Console.WriteLine($"FAIL player={nickname} roomWord={scenario.Password} strategy={scenario.Strategy}: " + SafeFailure(error));
                    failures++;
                }
            }
            options.Archive.Report(evidence);
            await options.Archive.VerifyBoardsAsync(options.Endpoint);
            Console.WriteLine($"COMPLETE run={run} completed={cases.Length - failures} failed={failures}");
            return failures == 0 ? 0 : 1;
        }
        catch (Exception error)
        {
            Console.WriteLine("FAIL: " + SafeFailure(error));
            return 2;
        }
    }

    private static string SafeFailure(Exception error) => error is ProbeFailure ? error.Message : error.GetType().Name;

    private static Options Parse(string[] args, bool seed = false)
    {
        string? url = null, pool = null, historyPool = null, mongo = null;
        string faction = "Monsters";
        int rank = 1, timeout = 180, samplingTrials = 0;
        var cases = new List<Scenario>();
        for (int i = 0; i < args.Length; ++i)
        {
            string key = args[i];
            if (key == "--seed" && seed) continue;
            if (++i == args.Length) throw new ProbeFailure("Every option requires a value.");
            string value = args[i];
            switch (key)
            {
                case "--url": url = value; break;
                case "--pool": pool = value; break;
                case "--history-pool": historyPool = value; break;
                case "--mongo": mongo = value; break;
                case "--sampling-trials": samplingTrials = int.Parse(value); break;
                case "--faction": faction = value; break;
                case "--rank": rank = int.Parse(value); break;
                case "--timeout-seconds": timeout = int.Parse(value); break;
                case "--case": cases.Add(ParseScenario(value)); break;
                default: throw new ProbeFailure("Unknown option.");
            }
        }
        if (timeout < 5 || rank < 1) throw new ProbeFailure("Timeout must be at least five seconds and rank must be positive.");
        if (cases.Count == 0) cases.AddRange(DefaultCases.Select(ParseScenario));
        Check(pool != null && historyPool != null && samplingTrials >= 0, "Explicit v2 and v1 manifest files and a nonnegative sampling count are required.");
        var archive = new ArchiveProbe(ValidateMongo(mongo), pool!, historyPool!);
        return new Options(seed ? new Uri("http://127.0.0.1:1024/hub/gwent") : ValidateEndpoint(url),
            LoadDeck(pool, faction, rank), cases, TimeSpan.FromSeconds(timeout), archive, samplingTrials);
    }

    private static Uri ValidateEndpoint(string? text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Scheme != "http" ||
            !(url.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
              (IPAddress.TryParse(url.IdnHost, out var ip) && IPAddress.IsLoopback(ip))) ||
            url.Port < 1024 || url.Port is 5005 or 5010 or 28020 or 28021 ||
            url.AbsolutePath != "/hub/gwent" || url.Query.Length > 0 || url.Fragment.Length > 0 || url.UserInfo.Length > 0)
            throw new ProbeFailure("An explicit isolated HTTP loopback URL with a non-reserved port and /hub/gwent path is required.");
        return url;
    }

    private static Scenario ParseScenario(string text)
    {
        string[] parts = text.Split(':');
        if (parts.Length != 2 || parts[0].ToLowerInvariant() is not ("ais" or "ais#" or "ais#f") ||
            parts[1] is not ("greedy" or "random" or "pass" or "tie" or "surrender"))
            throw new ProbeFailure("Case must use ais, ais# or ais#f (case-insensitive) and a listed strategy.");
        return new Scenario(parts[0], parts[1]);
    }

    private static DeckModel LoadDeck(string? pool, string faction, int rank)
    {
        if (pool == null) return GwentDeck.CreateBasicDeck(0);
        using var document = JsonDocument.Parse(File.ReadAllText(pool));
        var entry = document.RootElement.GetProperty("decks").EnumerateArray().SingleOrDefault(d =>
            string.Equals(d.GetProperty("faction").GetString(), faction, StringComparison.OrdinalIgnoreCase) && d.GetProperty("rank").GetInt32() == rank);
        if (entry.ValueKind == JsonValueKind.Undefined) throw new ProbeFailure("Requested faction/rank is absent from the deck pool.");
        var deck = new DeckModel
        {
            Id = Guid.NewGuid().ToString(), Name = $"AIS验收-{faction}-{rank}",
            Leader = entry.GetProperty("leader").GetString(),
            Deck = entry.GetProperty("deck").EnumerateArray().Select(c => c.GetString()).ToList()!
        };
        if (!deck.IsBasicDeck()) throw new ProbeFailure("Pool deck failed the production standard deck validator.");
        return deck;
    }

    private static async Task<CaseEvidence> RunCase(Options options, Scenario scenario, string nickname, int seed)
    {
        using var timeout = new CancellationTokenSource(options.Timeout);
        var ct = timeout.Token;
        var clock = Stopwatch.StartNew();
        // Direct WebSockets, no negotiation redirect, automatic reconnect or retries.
        await using var hub = new HubConnectionBuilder().WithUrl(options.Endpoint, o =>
        {
            o.Transports = HttpTransportType.WebSockets;
            o.SkipNegotiation = true;
        }).Build();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var batches = Channel.CreateUnbounded<IList<Operation<int>>>(new UnboundedChannelOptions { SingleReader = true });
        using var matchSubscription = hub.On<bool>("MatchResult", ok => started.TrySetResult(ok));
        using var gameSubscription = hub.On<IList<Operation<int>>>("GameOperation", batch => { batches.Writer.TryWrite(batch); });
        hub.Closed += _ =>
        {
            started.TrySetException(new ProbeFailure("Connection closed before MatchResult."));
            batches.Writer.TryComplete();
            return Task.CompletedTask;
        };
        var strategy = new ProtocolStrategy(scenario.Strategy, seed);
        string login = "ais-probe-" + Guid.NewGuid().ToString("N");
        string password = Guid.NewGuid().ToString("N");
        string stage = "connect";
        Console.WriteLine($"CASE player={nickname} roomWord={scenario.Password} strategy={scenario.Strategy}");
        try
        {
            await hub.StartAsync(ct);
            stage = "registration";
            Check(await hub.InvokeAsync<bool>("Register", login, password, nickname, ct), "Register refused the new isolated user.");
            stage = "login";
            var user = await hub.InvokeAsync<UserInfo>("Login", login, password, ct);
            Check(user != null && user.PlayerName == nickname, "Login did not return the registered public identity.");
            stage = "save deck";
            var deck = new DeckModel { Id = Guid.NewGuid().ToString(), Name = options.Deck.Name, Leader = options.Deck.Leader, Deck = options.Deck.Deck.ToList() };
            Check(deck.IsBasicDeck(), "Deck failed the production standard deck validator.");
            Check(await hub.InvokeAsync<bool>("AddDeck", deck, ct), "AddDeck refused a valid standard deck.");
            stage = "match request";
            Check(await hub.InvokeAsync<bool>("MatchOfPassword", deck.Id, scenario.Password, ct), "MatchOfPassword returned false.");
            Check(await started.Task.WaitAsync(ct), "MatchResult returned false.");
            stage = "AI room discovery";
            var (enemy, roomId) = FindRoom(await hub.InvokeAsync<JsonElement>("GetUsers", ct), nickname);
            Check(AiName.IsMatch(enemy), "Matched an unexpected AI display name: " + enemy);
            Console.WriteLine($"MATCH player={nickname} ai={enemy} room={roomId}");
            var rounds = new List<RoundEvidence>();
            int decisions = 0, playedTurns = 0;
            bool gameStarted = false, surrendered = false;
            stage = "game operations";
            while (true)
            {
                var batch = await batches.Reader.ReadAsync(ct);
                foreach (var wire in batch)
                {
                    var op = new Operation<ServerOperationType> { OperationType = (ServerOperationType)wire.OperationType, Arguments = wire.Arguments };
                    if (op.OperationType == ServerOperationType.GameStart) gameStarted = true;
                    if (op.OperationType == ServerOperationType.BigRoundShowPoint)
                    {
                        var round = op.Arguments.Single().ToType<BigRoundInfomation>();
                        rounds.Add(new(round.GameStatus.ToString(), round.MyPoint, round.EnemyPoint, round.MyWinCount, round.EnemyWinCount));
                        Console.WriteLine($"ROUND player={nickname} round={rounds.Count} score={round.MyPoint}:{round.EnemyPoint} crowns={round.MyWinCount}:{round.EnemyWinCount} result={round.GameStatus}");
                    }
                    if (op.OperationType == ServerOperationType.GameEnd)
                    {
                        var result = op.Arguments.Single().ToType<GameResultInfomation>();
                        Check(gameStarted && decisions > 0, "GameEnd arrived before a real game and response.");
                        Check(result.MyName == nickname && result.EnemyName == enemy, "GameEnd identities differ from actual room.");
                        Check(result.GameStatu is GameStatus.Win or GameStatus.Lose or GameStatus.Draw, "GameEnd returned no terminal status.");
                        var scores = new[] { new[] { result.MyR1Point, result.EnemyR1Point }, new[] { result.MyR2Point, result.EnemyR2Point }, new[] { result.MyR3Point, result.EnemyR3Point } };
                        if (surrendered) Check(result.GameStatu == GameStatus.Lose, "Surrender did not produce a player loss.");
                        else
                        {
                            Check(scenario.Strategy != "surrender", "Surrender case ended naturally before surrender was accepted.");
                            Check(result.RoundCount is >= 2 and <= 3 && result.RoundCount == rounds.Count, "Natural GameEnd lacks complete BO3 round evidence.");
                            Check(rounds.Select((r, i) => r.PlayerPoints == scores[i][0] && r.AiPoints == scores[i][1]).All(x => x), "Terminal score disagrees with round outcomes.");
                            var last = rounds.Last();
                            var expected = last.PlayerCrowns > last.AiCrowns ? GameStatus.Win : last.PlayerCrowns < last.AiCrowns ? GameStatus.Lose : GameStatus.Draw;
                            Check(result.GameStatu == expected, "GameEnd outcome disagrees with settled crown counts.");
                        }
                        Console.WriteLine("RESULT " + JsonSerializer.Serialize(new
                        {
                            player = nickname, ai = enemy, roomId, roomWord = scenario.Password, strategy = scenario.Strategy,
                            outcome = result.GameStatu.ToString(), surrendered, roundCount = result.RoundCount,
                            rounds, scores, decisions, playedTurns, elapsedSeconds = Math.Round(clock.Elapsed.TotalSeconds, 2)
                        }, OutputJson));
                        return new CaseEvidence(nickname, login, enemy, result.GameStatu, surrendered, result.RoundCount);
                    }
                    stage = "operation " + op.OperationType;
                    if (surrendered) continue;
                    if (scenario.Strategy == "surrender" && op.OperationType == ServerOperationType.GetDragOrPass)
                    {
                        // A real turn prompt guarantees CurrentGame exists. Submit one explicit surrender.
                        Check(await hub.InvokeAsync<bool>("Surrender", ct), "Surrender was refused.");
                        surrendered = true;
                        Console.WriteLine($"SURRENDER player={nickname} accepted=true");
                        continue;
                    }
                    var answer = strategy.Answer(op);
                    if (answer != null)
                    {
                        decisions++;
                        if (answer.OperationType == UserOperationType.RoundOperate && !answer.Arguments.Single().ToType<RoundInfo>().IsPass) playedTurns++;
                        await hub.InvokeAsync("GameOperation", answer, ct);
                    }
                    else await strategy.HandleServerOperation(op);
                }
            }
        }
        catch (Exception error)
        {
            throw new ProbeFailure(stage + ": " + SafeFailure(error));
        }
    }

    private static (string Enemy, string RoomId) FindRoom(JsonElement users, string nickname)
    {
        var aiRooms = TupleItem(users, 3).EnumerateArray().ToArray();
        var room = aiRooms.SingleOrDefault(r => TupleItem(r, 1).GetString() == nickname || TupleItem(r, 2).GetString() == nickname);
        Check(room.ValueKind != JsonValueKind.Undefined, "Matched player was absent from live AI room list.");
        var first = TupleItem(room, 1).GetString()!;
        var second = TupleItem(room, 2).GetString()!;
        string id = TupleItem(room, 3).GetString()!;
        Check(string.IsNullOrEmpty(id), "An AIS spectator room was exposed.");
        return (first == nickname ? second : first, id);
    }

    private static JsonElement TupleItem(JsonElement tuple, int index) => tuple.EnumerateObject()
        .Single(p => string.Equals(p.Name, "item" + index, StringComparison.OrdinalIgnoreCase)).Value;

    private static void Check(bool value, string message)
    {
        if (!value) throw new ProbeFailure(message);
    }

    private static void SelfTest()
    {
        ValidateEndpoint("http://127.0.0.1:5123/hub/gwent");
        ValidateEndpoint("http://localhost:5123/hub/gwent");
        foreach (string endpoint in new[] { "https://127.0.0.1:5123/hub/gwent", "http://example.org:5123/hub/gwent", "http://localhost:5005/hub/gwent", "http://localhost:5010/hub/gwent", "http://localhost:28020/hub/gwent", "http://localhost:28021/hub/gwent" })
        {
            try { ValidateEndpoint(endpoint); }
            catch (ProbeFailure) { continue; }
            throw new ProbeFailure("Guard accepted an unsafe URL.");
        }
        ValidateMongo("mongodb://127.0.0.1:28167");
        foreach (var unsafeMongo in new[] { "mongodb://localhost:28167", "mongodb://127.0.0.1:28020", "mongodb://127.0.0.1:28021",
            "mongodb://127.0.0.1:28167/?replicaSet=foo", "mongodb://127.0.0.1:28167,another-host:28167" })
        {
            try { ValidateMongo(unsafeMongo); }
            catch (ProbeFailure) { continue; }
            throw new ProbeFailure("Guard accepted an unsafe MongoDB endpoint.");
        }
        Check(DefaultCases.Select(ParseScenario).Count() == 4, "Default variants failed parsing.");
        Check(AiName.IsMatch("怪兽二十一号v2") && AiName.IsMatch("群岛一号v2"), "Versioned AI name failed parsing.");
        using var users = JsonDocument.Parse("""{"item1":[],"item2":[],"item3":[{"item1":"验收","item2":"群岛一号v2","item3":""}]}""");
        Check(FindRoom(users.RootElement, "验收") == ("群岛一号v2", ""), "AI room tuple decoding failed.");
        var reducer = new ProtocolStrategy("pass", 1);
        Check(reducer.Answer(Operation.Create(ServerOperationType.GetMulliganInfo))!.Arguments.Single().ToType<int>() == -1, "Mulligan end did not round-trip.");
        Check(reducer.Answer(Operation.Create(ServerOperationType.GetDragOrPass))!.Arguments.Single().ToType<RoundInfo>().IsPass, "Pass did not round-trip.");
        Check(reducer.Answer(Operation.Create(ServerOperationType.GameStart)) == null, "State update produced an unexpected reply.");
        Check(GwentDeck.CreateBasicDeck(0).IsBasicDeck(), "Registration starter is invalid.");
    }
}
