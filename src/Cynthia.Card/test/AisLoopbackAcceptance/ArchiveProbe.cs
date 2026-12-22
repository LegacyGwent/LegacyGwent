using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cynthia.Card;
using Cynthia.Card.AI.Neural;
using MongoDB.Bson;
using MongoDB.Driver;

internal static partial class Program
{
    private static string ValidateMongo(string? text)
    {
        var match = Regex.Match(text ?? "", @"\Amongodb://127\.0\.0\.1:([0-9]{1,5})\z");
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out int port) ||
            port < 1024 || port > 65535 || port is 5000 or 5005 or 5010 or 28020 or 28021 or 27017)
            throw new ProbeFailure("Use an explicit isolated MongoDB endpoint mongodb://127.0.0.1:PORT.");
        return text!;
    }

    private sealed record RosterEntry(string Id, string Name, string English, string Faction,
        int Rank, double Elo, string Leader, string Style, string[] Deck);
    private sealed record ArchiveEvidence(string Ai, int Bid, int GuardTurns, bool SeedDefeated, bool Surrendered);

    private sealed class ArchiveProbe
    {
        private const string V2Seed = "AIS-V2-SEED";
        private const string V1Seed = "AIS-V1-SEED";
        private readonly IMongoDatabase _db;
        private readonly IMongoCollection<BsonDocument> _matches;
        private readonly RosterEntry[] _active;
        private readonly RosterEntry[] _history;
        // Alternate within the ordered pool so each faction has seeded defeats.
        private readonly HashSet<string> _initiallyDefeated;
        private bool _hasSeed;

        internal ArchiveProbe(string mongo, string activePool, string historyPool)
        {
            _active = LoadRoster(activePool, "v2", 117);
            _history = LoadRoster(historyPool, "v1", 105);
            _initiallyDefeated = _active.Where((_, index) => index % 2 == 1).Select(d => d.Id).ToHashSet();
            var settings = MongoClientSettings.FromConnectionString(mongo);
            settings.DirectConnection = true;
            settings.ServerSelectionTimeout = TimeSpan.FromSeconds(5);
            _db = new MongoClient(settings).GetDatabase("gwentdiy");
            _matches = _db.GetCollection<BsonDocument>("ais_matches");
        }

        private static RosterEntry[] LoadRoster(string file, string version, int count)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            string Value(JsonElement e, string name) => e.GetProperty(name).GetString()!;
            Check(Value(doc.RootElement, "poolVersion") == version, "Manifest version is incorrect.");
            var entries = doc.RootElement.GetProperty("decks").EnumerateArray().Select(d => new RosterEntry(
                Value(d, "aiId"), Value(d, "displayName"), Value(d, "englishName"), Value(d, "faction"),
                d.GetProperty("rank").GetInt32(), d.GetProperty("elo").GetDouble(), Value(d, "leader"),
                Value(d, "style"), d.TryGetProperty("deck", out var deck)
                    ? deck.EnumerateArray().Select(c => c.GetString()!).ToArray() : Array.Empty<string>())).ToArray();
            Check(entries.Length == count && entries.Select(d => d.Id).Distinct().Count() == count &&
                  entries.Select(d => d.Name).Distinct().Count() == count &&
                  entries.Select(d => d.English).Distinct().Count() == count &&
                  entries.All(d => d.Id.StartsWith(version + "-") && d.Name.EndsWith(version) &&
                      d.English.EndsWith(version) && !string.IsNullOrWhiteSpace(d.Style)),
                "Manifest has unexpected roster size, names, identity or styles.");
            return entries;
        }

        internal async Task SeedAsync()
        {
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var collections = await _db.ListCollectionNamesAsync(cancellationToken: ct.Token);
            Check(!(await collections.ToListAsync(ct.Token)).Any(), "Seed requires an empty disposable gwentdiy database before service startup.");
            var docs = _active.Where(d => _initiallyDefeated.Contains(d.Id)).Select(d => SeedDocument("v2", d, V2Seed))
                .Concat(_history.Take(3).Select(d => SeedDocument("v1", d, V1Seed))).ToArray();
            await _matches.InsertManyAsync(docs, cancellationToken: ct.Token);
            Console.WriteLine($"SEED v2Defeated={_initiallyDefeated.Count}/{_active.Length} v1HistoricalWins=3");
        }

        private static BsonDocument SeedDocument(string version, RosterEntry d, string prefix)
        {
            string match = "ais-acceptance-seed-" + d.Id;
            string marker = prefix + "-" + d.Id;
            var timestamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(d.Rank);
            var document = new BsonDocument
            {
                { "_id", version + ":" + match }, { "poolVersion", version }, { "matchId", match },
                { "aiId", d.Id }, { "aiDisplayName", d.Name }, { "aiEnglishName", d.English },
                { "aiFaction", d.Faction }, { "aiRank", d.Rank }, { "aiElo", d.Elo }, { "aiStyle", d.Style },
                { "aiLeaderId", d.Leader }, { "aiDeck", new BsonArray(d.Deck) },
                { "playerUserName", marker.ToLowerInvariant() }, { "playerName", marker },
                { "playerDeckName", "AIS seed fixture" }, { "playerLeaderId", "" }, { "playerDeck", new BsonArray() },
                { "startedUtc", timestamp.AddMinutes(-5) }, { "finishedUtc", timestamp },
                { "firstSeat", 0 }, { "outcome", "PlayerWin" }, { "counted", true }, { "isSurrender", false },
                { "validCount", 2 }, { "redWinCount", 2 }, { "blueWinCount", 0 },
                { "redScore", new BsonArray { 10, 10 } }, { "blueScore", new BsonArray { 5, 5 } }, { "hasReplay", false }
            };
            if (version == "v1")
            {
                using var bytes = new MemoryStream();
                using (var zip = new GZipStream(bytes, CompressionMode.Compress, leaveOpen: true))
                    JsonSerializer.Serialize(zip, new { marker = "AIS-PRIVATE-ARCHIVE-ONLY" });
                document["replayGzip"] = new BsonBinaryData(bytes.ToArray());
                document["hasReplay"] = true;
            }
            return document;
        }

        private async Task<BsonDocument> WaitForArchive(CaseEvidence game, CancellationToken ct)
        {
            var filter = Builders<BsonDocument>.Filter.Eq("playerUserName", game.Login);
            while (true)
            {
                var result = await _matches.Find(filter).SingleOrDefaultAsync(ct);
                if (result != null && !result.Contains("legacyPending"))
                    return result;
                await Task.Delay(250, ct);
            }
        }

        internal async Task<ArchiveEvidence> VerifyMatchAsync(CaseEvidence game, Uri endpoint)
        {
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var d = await WaitForArchive(game, ct.Token);
            var opponent = _active.Single(r => r.Name == game.Ai);
            string match = d["matchId"].AsString;
            string outcome = game.Outcome switch
            {
                GameStatus.Win => "PlayerWin", GameStatus.Lose => "AiWin", GameStatus.Draw => "Draw",
                _ => throw new ProbeFailure("Unexpected terminal status.")
            };
            Check(d["_id"].AsString == "v2:" + match && d["poolVersion"].AsString == "v2" &&
                d["aiId"].AsString == opponent.Id && d["aiDisplayName"].AsString == game.Ai &&
                d["aiEnglishName"].AsString == opponent.English && d["aiStyle"].AsString == opponent.Style &&
                d["aiLeaderId"].AsString == opponent.Leader &&
                d["aiDeck"].AsBsonArray.Select(card => card.AsString).SequenceEqual(opponent.Deck),
                "Archived opponent differs from the active roster.");
            Check(d["playerName"].AsString == game.Player && d["outcome"].AsString == outcome &&
                d["counted"].AsBoolean == !game.Surrendered &&
                d["isSurrender"].AsBoolean == game.Surrendered && d["validCount"].AsInt32 == game.Rounds,
                "Archive outcome/counting disagrees with the live client.");
            Check(d["hasReplay"].AsBoolean && d.Contains("replayGzip"), "Missing private replay gzip.");
            // The live result's legacy summary is acknowledged before legacyPending disappears.
            var legacy = await _db.GetCollection<BsonDocument>("aigameresults")
                .Find(new BsonDocument("_id", match)).SingleOrDefaultAsync(ct.Token);
            Check(legacy != null, "Legacy AIS match summary was not persisted.");
            using var bytes = new MemoryStream(d["replayGzip"].AsBsonBinaryData.Bytes);
            using var gzip = new GZipStream(bytes, CompressionMode.Decompress);
            using var replay = await JsonDocument.ParseAsync(gzip, cancellationToken: ct.Token);
            var (bid, guardTurns) = VerifyReplay(replay.RootElement, opponent, game);
            await VerifyPrivateHttpAsync(endpoint, opponent, game, match, ct.Token);
            Console.WriteLine($"ARCHIVE player={game.Player} ai={game.Ai} counted={d["counted"].AsBoolean} bid={bid} matchPointTurns={guardTurns} privateReplay=true");
            return new ArchiveEvidence(opponent.Id, bid, guardTurns, _initiallyDefeated.Contains(opponent.Id), game.Surrendered);
        }

        private static (int Bid, int GuardTurns) VerifyReplay(JsonElement replay, RosterEntry ai, CaseEvidence game)
        {
            Check(replay.GetProperty("version").GetInt32() == 1 && !replay.GetProperty("truncated").GetBoolean(),
                "Replay format is unexpected or private recording is truncated.");
            var initial = replay.GetProperty("initial");
            var identity = initial.GetProperty("opponent");
            Check(identity.GetProperty("poolVersion").GetString() == "v2" &&
                identity.GetProperty("aiId").GetString() == ai.Id &&
                identity.GetProperty("displayName").GetString() == game.Ai, "Replay opponent is incorrect.");
            var decks = initial.GetProperty("decks");
            Check(decks.GetArrayLength() == 2 && decks[1].GetProperty("leader").GetString() == ai.Leader &&
                decks[1].GetProperty("deck").EnumerateArray().Select(c => c.GetString()).SequenceEqual(ai.Deck) &&
                decks[0].GetProperty("shuffled").GetArrayLength() > 0 && decks[1].GetProperty("shuffled").GetArrayLength() > 0,
                "Private replay does not contain the actual two decks.");
            var publicPart = replay.GetProperty("public");
            Check(!publicPart.GetProperty("truncated").GetBoolean() &&
                publicPart.GetProperty("started").GetBoolean() == !game.Surrendered &&
                publicPart.GetProperty("result").GetProperty("surrender").GetBoolean() == game.Surrendered,
                "Replay settlement disagrees with the live client.");

            var entries = replay.GetProperty("entries").EnumerateArray().ToArray();
            long lastSeq = 0;
            int? bid = null;
            int guardTurns = 0, humanCrowns = 0;
            MenuSelectCardInfo? opening = null;
            bool sawAiTurn = false;
            foreach (var entry in entries)
            {
                long sequence = entry.GetProperty("sequence").GetInt64();
                Check(sequence > lastSeq, "Private replay sequence did not increase.");
                lastSeq = sequence;
                string? kind = entry.GetProperty("kind").GetString();
                var data = entry.GetProperty("data");
                if (kind == "roundResult") humanCrowns = data.GetProperty("wins")[0].GetInt32();
                if (!entry.TryGetProperty("seat", out var seat) || seat.GetInt32() != 1) continue;
                if (kind == "operation" && data.GetProperty("type").GetString() == "SelectMenuCards")
                {
                    var menu = data.GetProperty("arguments")[0].GetString()!.ToType<MenuSelectCardInfo>();
                    opening = menu.Title == "请选择你认为后手价值的点数" ? menu : null;
                }
                if (kind != "decision") continue;
                var type = data.GetProperty("type").GetString();
                if (type == "SelectMenuCardsInfo" && opening != null)
                {
                    var input = data.GetProperty("arguments")[0].GetString()!.ToType<IList<int>>();
                    Check(bid == null && input.Count == 1 && input[0] >= 0 && input[0] < opening.SelectList.Count,
                        "Invalid consumed AI opening bid.");
                    bid = int.Parse(opening.SelectList[input[0]].Name);
                    Check(bid is >= NeuralActionPolicy.MinBid and <= NeuralActionPolicy.MaxBid, "AI bid violated the configured legal interval.");
                    opening = null;
                }
                if (type != "RoundOperate") continue;
                sawAiTurn = true;
                var state = data.GetProperty("state");
                var mine = state[1];
                bool canPlay = mine.GetProperty("hand").GetArrayLength() > 0 || mine.GetProperty("leaderAvailable").GetBoolean();
                if (humanCrowns != 1 || VisibleScore(mine) > VisibleScore(state[0]) || !canPlay) continue;
                guardTurns++;
                var turn = data.GetProperty("arguments")[0].GetString()!.ToType<RoundInfo>();
                Check(!turn.IsPass, "AI passed at an eligible match point with a playable card or leader.");
            }
            Check(bid.HasValue, "No consumed model opening bid was recorded.");
            Check(game.Surrendered || sawAiTurn, "No consumed AI turn in a completed game.");
            Check(entries.Last().GetProperty("kind").GetString() == "finish", "Replay lacks its terminal entry.");
            return (bid!.Value, guardTurns);
        }

        // The guard uses the public encoder's point totals, including neither player's concealed units.
        private static int VisibleScore(JsonElement state) =>
            state.GetProperty("rows").EnumerateArray().SelectMany(row => row.EnumerateArray())
                .Where(card => !card.GetProperty("conceal").GetBoolean())
                .Sum(card => card.GetProperty("strength").GetInt32() + card.GetProperty("healthStatus").GetInt32());

        internal void Report(IReadOnlyList<ArchiveEvidence> games)
        {
            var bids = games.GroupBy(g => g.Bid).OrderBy(g => g.Key).Select(g => $"{g.Key}:{g.Count()}");
            Console.WriteLine($"OBSERVED bidDistribution=[{string.Join(",", bids)}] guardTurns={games.Sum(g => g.GuardTurns)}");
            var trials = games.Where(g => g.Surrendered).ToArray();
            if (trials.Length != 0 && _hasSeed)
                Console.WriteLine($"SAMPLING earlySurrenders={trials.Length} preseededDefeated={trials.Count(g => g.SeedDefeated)} initiallyOther={trials.Count(g => !g.SeedDefeated)}");
            if (games.Select(g => g.Bid).Distinct().Count() < 2)
                Console.WriteLine("INCONCLUSIVE: sampled bids did not vary; run further matches for variation evidence.");
            if (games.Sum(g => g.GuardTurns) == 0)
                Console.WriteLine("INCONCLUSIVE: no eligible match point was observed; run further completed matches for guard evidence.");
        }

        private static HttpClient WebClient(Uri endpoint) => new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false })
        {
            BaseAddress = new Uri(endpoint.GetLeftPart(UriPartial.Authority)),
            Timeout = TimeSpan.FromSeconds(30)
        };

        internal async Task VerifyBoardsAsync(Uri endpoint)
        {
            using var client = WebClient(endpoint);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var ct = timeout.Token;
            var seeded = await _matches.Find(Builders<BsonDocument>.Filter.Regex("playerName", new BsonRegularExpression("^AIS-V[12]-SEED-")))
                .Project(Builders<BsonDocument>.Projection.Include("aiId").Include("poolVersion").Include("playerName"))
                .ToListAsync(ct);
            _hasSeed = seeded.Count != 0;
            if (_hasSeed)
            {
                var v2Ids = seeded.Where(d => d["poolVersion"].AsString == "v2").Select(d => d["aiId"].AsString).ToHashSet();
                var v1Ids = seeded.Where(d => d["poolVersion"].AsString == "v1").Select(d => d["aiId"].AsString).ToHashSet();
                Check(seeded.Count == _initiallyDefeated.Count + 3 && v2Ids.SetEquals(_initiallyDefeated) &&
                    v1Ids.SetEquals(_history.Take(3).Select(d => d.Id)), "Seed fixtures are incomplete.");
            }
            var wins = await _matches.Find(Builders<BsonDocument>.Filter.Eq("counted", true) &
                    Builders<BsonDocument>.Filter.Eq("outcome", "PlayerWin"))
                .Project(Builders<BsonDocument>.Projection.Include("aiId").Include("poolVersion")).ToListAsync(ct);
            foreach (var lang in new[] { "zh-CN", "en-US" })
            {
                bool en = lang == "en-US";
                client.DefaultRequestHeaders.AcceptLanguage.Clear();
                client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(lang);
                string active = await Page(client, "/ais", ct);
                string explicitV2 = await Page(client, "/ais/v2", ct);
                string history = await Page(client, "/ais/v1", ct);
                CheckBoard(active, _active, en);
                CheckBoard(explicitV2, _active, en);
                CheckBoard(history, _history, en);
                string activeNotice = en ? "Unconquered and conquered AI have matchmaking weights of 5:1."
                    : "未被玩家攻克的 AI 与已攻克的 AI 的匹配权重为 5:1。";
                string retiredNotice = en ? "This version is retired." : "此版本已退役";
                Check(active.Contains(activeNotice) && explicitV2.Contains(activeNotice) &&
                      history.Contains(retiredNotice) && !history.Contains(activeNotice), "Version-specific matchmaking notice is incorrect.");
                foreach (var (pool, roster, board) in new[] { ("v2", _active, active), ("v1", _history, history) })
                {
                    var defeated = wins.Where(d => d["poolVersion"].AsString == pool).Select(d => d["aiId"].AsString).ToHashSet();
                    foreach (var opponent in roster)
                        Check(Row(board, opponent.Id).Contains("is-conquered") == defeated.Contains(opponent.Id),
                            "Conquest status differs from counted wins in this pool.");
                }
                Check(!active.Contains(V1Seed) && !explicitV2.Contains(V1Seed) && !history.Contains(V2Seed),
                    "Seeded defeaters appeared in the wrong pool.");
                foreach (var item in seeded)
                {
                    string pool = item["poolVersion"].AsString, aiId = item["aiId"].AsString, name = item["playerName"].AsString;
                    string board = pool == "v2" ? active : history;
                    string row = Row(board, aiId);
                    Check(row.Contains(name) && row.Contains("is-conquered"), "Seeded counted defeat is missing from the proper board row.");
                }
                foreach (string pool in new[] { "v1", "v2" })
                {
                    var sample = seeded.FirstOrDefault(d => d["poolVersion"].AsString == pool);
                    var entry = (pool == "v2" ? _active : _history).First(d => sample == null || d.Id == sample["aiId"].AsString);
                    var detail = await Page(client, $"/ais/{pool}/{entry.Id}", ct);
                    Check(detail.Contains(en ? entry.English : entry.Name), "Versioned detail does not display its opponent name.");
                    if (sample != null)
                    {
                        Check(detail.Contains(sample["playerName"].AsString), "Historical challenge is missing from its detail.");
                        using var response = await client.GetAsync($"/api/ais/{pool}/matches/ais-acceptance-seed-{entry.Id}/replay?download=true", ct);
                        Check(response.StatusCode == HttpStatusCode.NotFound, "Historical AIS replay endpoint is available.");
                    }
                    Check(!detail.Contains(pool == "v2" ? V1Seed : V2Seed), "Wrong-pool participant in detail.");
                }
                Console.WriteLine($"HTTP lang={lang} activeRows=117 archiveRows=105 seedFixtures={seeded.Count}");
            }
        }

        private static async Task<string> Page(HttpClient client, string path, CancellationToken ct)
        {
            using var response = await client.GetAsync(path, ct);
            Check(response.StatusCode == HttpStatusCode.OK, $"Unexpected HTTP status for {path}.");
            string html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(ct));
            Check(!html.Contains("AIS-PRIVATE-ARCHIVE-ONLY") && !html.Contains("replayGzip"),
                "Public page contains private replay data.");
            return html;
        }

        private static void CheckBoard(string board, RosterEntry[] roster, bool english)
        {
            Check(board.Contains(english ? "AI Challenge Board" : "AI 挑战榜") &&
                board.Contains(english ? "lang=\"en-US\"" : "lang=\"zh-CN\""), "Incorrect board culture.");
            var ids = Regex.Matches(board, "data-ai-id=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToHashSet();
            Check(Regex.Matches(board, "data-ai-id=").Count == roster.Length &&
                  ids.SetEquals(roster.Select(d => d.Id)), "Board roster differs from the versioned manifest.");
            foreach (var d in roster)
                Check(Row(board, d.Id).Contains(english ? d.English : d.Name), "Board row has the wrong localized opponent name.");
        }

        private static string Row(string html, string aiId)
        {
            int start = html.IndexOf("data-ai-id=\"" + aiId + "\"", StringComparison.Ordinal);
            Check(start >= 0, "Opponent row was absent.");
            int end = html.IndexOf("</tr>", start, StringComparison.Ordinal);
            Check(end > start, "Opponent row is incomplete.");
            return html[start..end];
        }

        private static async Task VerifyPrivateHttpAsync(Uri endpoint, RosterEntry ai, CaseEvidence game, string match, CancellationToken ct)
        {
            using var client = WebClient(endpoint);
            string detail = await Page(client, "/ais/v2/" + ai.Id, ct);
            Check(detail.Contains(game.Player) && !detail.Contains(game.Login) && !detail.Contains("replayGzip"),
                "Public match history is missing the player or exposes private material.");
            foreach (string path in new[] { $"/api/ais/v2/matches/{match}/replay?download=true",
                $"/api/ais/v2/{match}", $"/api/ais/v2/{match}/replay",
                $"/api/ais/replay/v2/{match}", $"/api/ais/matches/v2/{match}" })
            {
                using var response = await client.GetAsync(path, ct);
                Check(response.StatusCode == HttpStatusCode.NotFound, "Private AIS archive is available by HTTP.");
            }
        }
    }
}
