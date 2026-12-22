using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Cynthia.Card.Server.Tests
{
    public class AisRecorderTests
    {
        private sealed class Seat : Player
        {
            public Seat(string leader, string name, params string[] cards)
            {
                PlayerName = name;
                Deck = new DeckModel { Leader = leader, Deck = cards.ToList(), Name = "private deck name" };
                _downstream.Receive += _ => Task.CompletedTask;
            }

            public Task Reply(Operation<UserOperationType> answer) => _downstream.SendAsync(answer);
        }

        private static GwentServerGame Table()
        {
            var first = new Seat(CardId.Dagon, "private human name", CardId.Foglet, CardId.GeraltOfRivia);
            var second = new Seat(CardId.Saskia, "private second name", CardId.Morenn, CardId.Braenn);
            var game = new GwentServerGame(first, second);
            game.AisRecorder = new AisRecorder(game);
            return game;
        }

        [Fact]
        public async Task MassBuffRecordsOnePrivateDeckViewBeforeTheUnchangedPlayCheckpoint()
        {
            var first = new Seat(CardId.KingFoltest, "first", CardId.GeraltOfRivia, CardId.Eskel);
            var second = new Seat(CardId.Dagon, "second", CardId.Foglet);
            var game = new GwentServerGame(first, second);
            var recorder = game.AisRecorder = new AisRecorder(game);
            await game.RoundPlayCard(0, new RoundInfo
            {
                HandCardIndex = -1, CardLocation = new CardLocation(RowPosition.MyRow1, 0)
            });
            await game.GameEnd(0, null, true);
            var replay = Inflate(recorder.Compress());
            Assert.Equal(1, (int)replay["version"]);
            Assert.Equal(1, (int)replay["public"]["version"]);
            var entries = replay["entries"].Children<JObject>().ToArray();
            var result = Assert.Single(entries, e => (string)e["kind"] == "playResult");
            var deck = result["data"]["state"][0]["deck"].ToArray();
            Assert.Equal(2, deck.Length);
            Assert.All(deck, c => Assert.Equal(1, (int)c["healthStatus"]));
            var ops = entries.Where(e => (string)e["kind"] == "operation" && (int)e["seat"] == 0).ToArray();
            var published = Assert.Single(ops, e => (string)e["data"]["type"] == "SetMyDeck");
            Assert.True((long)published["sequence"] < (long)result["sequence"]);
            var snapshot = JArray.Parse((string)published["data"]["arguments"][0]);
            Assert.Equal(2, snapshot.Count);
            Assert.Contains(CardId.Eskel, snapshot.ToString());
            Assert.DoesNotContain(CardId.Foglet, snapshot.ToString());
            Assert.DoesNotContain(CardId.Eskel, replay["public"].ToString());
            Assert.Equal(2, ops.Count(e => (string)e["data"]["type"] == "ShowCardNumberChange"));
        }

        [Fact]
        public void OnlyHumanTurnStartsACountedChallenge()
        {
            var game = Table();
            var recorder = game.AisRecorder;
            recorder.RecordPlay(1, game.PlayersDeck[1][0], new CardLocation(RowPosition.MyRow1, 0));
            recorder.RecordPassDecision(1);
            Assert.False(recorder.Started);
            recorder.RecordPassDecision(0);
            Assert.True(recorder.Started);
        }

        [Fact]
        public async Task BothSeatsAndHiddenInitialStateAreCapturedPrivatelyButNotPublished()
        {
            var game = Table();
            var recorder = game.AisRecorder;
            game.RedCoin[0] = 0;
            recorder.RecordFirstSeat(0, 2);

            // Use the real outbound and inbound game boundaries for both seat streams.
            await game.SetAllInfo();
            for (int seat = 0; seat < 2; seat++)
            {
                var pending = game.ReceiveAsync(seat);
                await ((Seat)game.Players[seat]).Reply(Operation.Create(UserOperationType.MulliganInfo, -1)).WaitAsync(TimeSpan.FromSeconds(5));
                await pending.WaitAsync(TimeSpan.FromSeconds(5));
            }
            Assert.False(recorder.Started);

            var played = game.PlayersDeck[0].Single(card => card.Status.CardId == CardId.GeraltOfRivia);
            var hidden = game.PlayersDeck[1].Single(card => card.Status.CardId == CardId.Morenn);
            await game.LogicCardMove(played, game.PlayersHandCard[0], 0, false, false);
            await game.LogicCardMove(hidden, game.PlayersHandCard[1], 0, false, false);

            recorder.RecordPlay(0, played, new CardLocation(RowPosition.MyRow1, 0));
            await game.LogicCardMove(played, game.PlayersPlace[0][0], 0, false, false);
            recorder.RecordPlayResult(0);
            Assert.True(recorder.Started);

            recorder.RecordPlay(1, hidden, new CardLocation(RowPosition.MyRow1, 0));
            hidden.Status.Conceal = true;
            hidden.Status.Countdown = 37;
            await game.LogicCardMove(hidden, game.PlayersPlace[1][0], 0, false, false);
            await game.SendEvent(new AfterCardBoost(hidden, 5, played));
            recorder.RecordPlayResult(1);

            // A private game message may contain any text. It must never survive the public projection.
            recorder.RecordOperation(0, Operation.Create(ServerOperationType.Debug, "private chat and account credential"));
            byte[] inCallback = null;
            game.GameResultEvent = _ => inCallback = recorder.Compress();
            await game.GameEnd(0, null, true);
            Assert.NotNull(inCallback);
            Assert.Equal(0, recorder.FirstSeat);

            var process = Inflate(inCallback);
            Assert.Equal(game._randomSeed, (int)process["initial"]["randomSeed"]);
            var initialDeck = process["initial"]["decks"][0]["deck"].Values<string>().ToArray();
            Assert.Contains(CardId.Foglet, initialDeck);
            var entries = process["entries"].Children<JObject>().ToArray();
            Assert.Equal(new[] { 0, 1 }, entries.Where(e => (string)e["kind"] == "decision").Select(e => (int)e["seat"]));
            Assert.Equal(entries.Select(e => (long)e["sequence"]).OrderBy(x => x).Distinct(), entries.Select(e => (long)e["sequence"]));
            Assert.Contains(entries, e => (string)e["kind"] == "operation" && (int)e["seat"] == 0);
            Assert.Contains(entries, e => (string)e["kind"] == "operation" && (int)e["seat"] == 1);
            Assert.Contains(entries, e => (string)e["kind"] == "move");
            Assert.Contains(entries, e => (string)e["kind"] == "event");

            string json = process["public"].ToString(Newtonsoft.Json.Formatting.None);
            var published = JObject.Parse(json);
            Assert.DoesNotContain("private", json);
            Assert.DoesNotContain("randomSeed", json);
            Assert.DoesNotContain("shuffled", json);
            Assert.DoesNotContain("arguments", json);
            Assert.DoesNotContain(CardId.Foglet, json);
            Assert.DoesNotContain(CardId.Morenn, json);
            Assert.Contains(CardId.GeraltOfRivia, json);
            Assert.Contains("\"faceDown\":true", json);
            Assert.DoesNotContain(published["entries"].Children<JObject>(), e => (string)e["kind"] == "Boost");
            Assert.Equal(0, (int)published["result"]["winner"]);
            Assert.True((bool)published["result"]["surrender"]);
            Assert.True((bool)published["started"]);
        }

        [Fact]
        public async Task EarlyForfeitRetainsFirstSeatAndResultWhenPrivateCapacityIsExceeded()
        {
            var game = Table();
            var recorder = game.AisRecorder;
            game.RedCoin[0] = 1;
            Assert.Throws<InvalidOperationException>(() => recorder.Compress());
            recorder.RecordInput(0, new Operation<UserOperationType>
            {
                OperationType = UserOperationType.MulliganInfo,
                Arguments = new[] { new string('x', 1024 * 1024 + 1) }
            });
            await game.GameEnd(1, null, true);
            var compressed = recorder.Compress();
            Assert.True((bool)Inflate(compressed)["truncated"]);
            var published = Inflate(compressed)["public"];
            Assert.Equal(1, recorder.FirstSeat);
            Assert.False(recorder.Started);
            Assert.Equal(1, (int)published["firstSeat"]);
            Assert.Equal(1, (int)published["result"]["winner"]);
            Assert.False((bool)published["started"]);
            Assert.InRange(recorder.RetainedBytes, 1, 24L * 1024 * 1024);
        }

        [Fact]
        public void WebsiteModelsOnlyContainSummaryFields()
        {
            // Explicit allowlist prevents accidentally handing the archive or account key to the website.
            Assert.Equal(new[] { "AiOutcome", "Counted", "EndedUtc", "MatchId", "PlayerName", "StartedUtc" },
                typeof(AisMatchSummary).GetProperties().Select(p => p.Name).OrderBy(name => name, StringComparer.Ordinal));
            Assert.DoesNotContain(typeof(AisArchive).GetMethods(), method =>
                method.Name.Contains("Replay", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task ConcealedIdentityAppearsOnlyAfterRevealInInternalBoardTimeline()
        {
            var human = new Seat(CardId.Dagon, "private account", CardId.Foglet);
            var ai = new NeuralAIPlayer(new AisDeck("v1", "v1-st-01", "松鼠一号v1", "Squirrels 1 v1",
                "ScoiaTael", 1, 0, CardId.Saskia, "", new[] { CardId.Morenn, CardId.Braenn }), null);
            var game = new GwentServerGame(human, ai);
            var recorder = game.AisRecorder = new AisRecorder(game);
            var ambush = game.PlayersDeck[1].Single(card => card.Status.CardId == CardId.Morenn);
            await game.LogicCardMove(ambush, game.PlayersHandCard[1], 0, false, false);
            recorder.RecordPlay(1, ambush, new CardLocation(RowPosition.MyRow1, 0));
            ambush.Status.Conceal = true;
            await game.LogicCardMove(ambush, game.PlayersPlace[1][0], 0, false, false);
            recorder.RecordPlayResult(1);
            ambush.Status.Conceal = false;
            recorder.RecordEvent(new AfterCardAmbush(ambush));
            await game.GameEnd(0, null, false);
            var view = Inflate(recorder.Compress())["public"];
            var entries = view["entries"].Children<JObject>().ToArray();
            int reveal = Array.FindIndex(entries, entry => (string)entry["kind"] == "Ambush");
            Assert.True(reveal >= 0);
            Assert.All(entries.Take(reveal), entry => Assert.DoesNotContain(CardId.Morenn, entry.ToString()));
            Assert.Contains(CardId.Morenn, entries[reveal].ToString());
            Assert.Equal("v1", (string)view["opponent"]["poolVersion"]);
            Assert.Equal("v1-st-01", (string)view["opponent"]["aiId"]);
            Assert.Equal("松鼠一号v1", (string)view["opponent"]["displayName"]);
            Assert.DoesNotContain("private account", view.ToString());
            Assert.DoesNotContain(CardId.Braenn, view.ToString());
        }

        private static JObject Inflate(byte[] bytes)
        {
            using var gzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
            using var reader = new StreamReader(gzip, Encoding.UTF8);
            return JObject.Parse(reader.ReadToEnd());
        }
    }
}
