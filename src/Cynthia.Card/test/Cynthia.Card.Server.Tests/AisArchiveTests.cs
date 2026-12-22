using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using Xunit;

namespace Cynthia.Card.Server.Tests
{
    public sealed class AisArchiveTests
    {
        [Theory]
        [InlineData(GameStatus.Win, 0, "PlayerWin")]
        [InlineData(GameStatus.Win, 1, "AiWin")]
        [InlineData(GameStatus.Lose, 0, "AiWin")]
        [InlineData(GameStatus.Lose, 1, "PlayerWin")]
        [InlineData(GameStatus.Draw, 0, "Draw")]
        [InlineData(GameStatus.Draw, 1, "Draw")]
        [InlineData(GameStatus.None, 0, null)]
        [InlineData(GameStatus.Win, null, null)]
        public void SettlementUsesActualRedSeatAndNotNames(GameStatus redStatus, int? redSeat, string outcome)
        {
            Assert.Equal(outcome, AisArchive.GetAiOutcome(redStatus, redSeat));
        }

        [Fact]
        public void UnstartedSurrenderIsStoredButExcludedFromStats()
        {
            var ai = new AisDeck("v1", "v1-mo-01", "怪兽一号v1", "Monsters 1", "Monsters", 1, 1500,
                "ai-leader", "style", new[] { "ai-card" });
            var playerDeck = new DeckModel { Leader = "player-leader", Deck = new List<string> { "player-card" } };
            var result = new GameResult
            {
                Time = At(2), RedPlayerGameResultStatus = GameStatus.Win,
                RedScore = new[] { 0, 0, 0 }, BlueScore = new[] { 0, 0, 0 }, isSurrender = true
            };
            var document = AisArchive.CreateMatchDocument("match", At(1), ai, "private-account", "public-name",
                playerDeck, result, 1, false);

            Assert.Equal("v1:match", document["_id"].AsString);
            Assert.Equal("AiWin", document["outcome"].AsString);
            Assert.True(document["isSurrender"].AsBoolean);
            Assert.False(document["counted"].AsBoolean);
            Assert.Equal("private-account", document["playerUserName"].AsString);
            Assert.Equal("ai-leader", document["aiLeaderId"].AsString);
            Assert.Equal("player-card", document["playerDeck"].AsBsonArray[0].AsString);
            Assert.Equal(At(2), document["finishedUtc"].AsBsonDateTime.ToUniversalTime());

            var future = AisArchive.CreateMatchDocument("match", At(1),
                ai with { PoolVersion = "v2", AiId = "v2-mo-01" }, "private-account", "public-name",
                playerDeck, result, 1, false);
            Assert.NotEqual(document["_id"], future["_id"]);
        }

        [Fact]
        public void AllCountersAndFirstKillUseOnlyCountedMatchesInCurrentPool()
        {
            var pipeline = AisArchive.StatsPipeline("v1", new[] { "v1-mo-01", "v1-sk-01" });
            var scope = pipeline[0]["$match"].AsBsonDocument;
            Assert.Equal("v1", scope["poolVersion"].AsString);
            Assert.Equal(new[] { "v1-mo-01", "v1-sk-01" }, scope["aiId"]["$in"].AsBsonArray.Select(value => value.AsString));

            var projection = pipeline[1]["$project"].AsBsonDocument;
            Assert.Equal(new[] { "_id", "aiId", "playerUserName", "playerName", "outcome", "counted", "finishedUtc", "matchId" },
                projection.Names);
            var group = pipeline[3]["$group"];
            foreach (var field in new[] { "wins", "draws", "losses", "firstKillUtc" })
                Assert.Contains("$counted", group[field].ToJson());
        }

        [Fact]
        public void ParticipantsAreDeduplicatedByAccountAndLatestNicknameSpansPool()
        {
            var rows = new[]
            {
                Participant("v1-mo-01", "account-1", "old-name", 3, 1, 2, 2, 1),
                Participant("v1-sk-01", "account-1", "new-name", 5, 1, 0, 0, 0),
                Participant("v1-mo-01", "account-2", "new-name", 4, 2, 0, 1, 2),
                Participant("v1-mo-01", "account-3", "non-winner", 4, 1, 1, 0, 0)
            };
            var stats = AisArchive.SummarizeParticipants(rows);
            var monsters = Assert.Single(stats, item => item.AiId == "v1-mo-01");
            Assert.Equal(4L, monsters.Wins);
            Assert.Equal(3L, monsters.Draws);
            Assert.Equal(3L, monsters.Losses);
            Assert.Equal(new[] { "new-name", "new-name", "non-winner" }, monsters.PlayerNames);
            Assert.Equal(new[] { "new-name", "new-name" }, monsters.Defeaters.Select(winner => winner.PlayerName));
            Assert.Equal(new[] { 2L, 1L }, monsters.Defeaters.Select(winner => winner.Wins));
            Assert.Equal(new[] { At(1), At(2) }, monsters.Defeaters.Select(winner => winner.FirstKillUtc));
            var serialized = JsonSerializer.Serialize(stats);
            Assert.DoesNotContain("account-", serialized);
            Assert.DoesNotContain("PlayerUserName", serialized);
            Assert.DoesNotContain("replayGzip", serialized);
        }

        [Fact]
        public void AdmissionReservesAtLeastSixteenMatchesAndReleaseIsIdempotent()
        {
            using var archive = new AisArchive(null, null, NullLogger<AisArchive>.Instance, null);
            var slots = Enumerable.Range(0, 16).Select(_ => archive.TryReserveMatch()).ToArray();
            Assert.All(slots, slot => Assert.NotNull(slot));
            Assert.Null(archive.TryReserveMatch());

            Assert.True(slots[0].Transfer(archive));
            Assert.False(slots[0].Transfer(archive));
            slots[0].Dispose();
            Assert.Null(archive.TryReserveMatch());
            slots[0].ReleaseTransferred();
            slots[0].ReleaseTransferred();
            var newSlot = archive.TryReserveMatch();
            Assert.NotNull(newSlot);
            Assert.Null(archive.TryReserveMatch());
            newSlot.Dispose();
            foreach (var slot in slots) slot.Dispose();
        }

        private static DateTime At(int minute) => new DateTime(2026, 12, 21, 0, minute, 0, DateTimeKind.Utc);

        private static BsonDocument Participant(string aiId, string username, string nickname, int latestMinute,
            int wins, int draws, int losses, int firstKillMinute) => new BsonDocument
        {
            { "_id", new BsonDocument { { "aiId", aiId }, { "playerUserName", username } } },
            { "playerName", nickname }, { "latestEndedUtc", At(latestMinute) }, { "latestMatchId", username },
            { "wins", wins }, { "draws", draws }, { "losses", losses },
            { "firstKillUtc", firstKillMinute == 0 ? DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc) : At(firstKillMinute) }
        };
    }
}
