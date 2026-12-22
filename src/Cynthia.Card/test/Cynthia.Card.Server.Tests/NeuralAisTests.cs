using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Cynthia.Card.AI.Neural;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cynthia.Card.Server.Tests
{
    public class NeuralAisTests
    {
        [Theory]
        [InlineData("ais", true)]
        [InlineData("AIS", true)]
        [InlineData("aIs#", true)]
        [InlineData("Ais#F", true)]
        [InlineData("ai", false)]
        [InlineData("ai1#", false)]
        [InlineData("ai5#f", false)]
        [InlineData("ais#w", false)]
        [InlineData("ais2", false)]
        [InlineData("ld", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void NeuralPasswordIsReservedExactly(string password, bool expected)
        {
            Assert.Equal(expected, GwentMatchs.IsAis(password));
            if (expected) Assert.True(GwentMatchs.ParseAis(password).IsRandom);
        }

        [Fact]
        public void NeuralPasswordSelectsExactActiveRankForBothAliases()
        {
            var pool = new AisPool();
            foreach (var (code, alias) in new[] { ("mo", "g"), ("ng", "d"), ("nr", "b"), ("st", "s"), ("sk", "q") })
            {
                var group = pool.Decks.Where(d => d.AiId.StartsWith($"{pool.PoolVersion}-{code}-", StringComparison.Ordinal)).ToArray();
                Assert.NotEmpty(group);
                foreach (var deck in group)
                foreach (var prefix in new[] { alias, code })
                foreach (var suffix in new[] { "", "#", "#F" })
                {
                    var password = $"AiS{prefix.ToUpperInvariant()}0{deck.Rank}{suffix}";
                    Assert.True(GwentMatchs.IsAis(password));
                    Assert.Same(deck, GwentMatchs.ParseAis(password).Find(pool));
                }
            }
            Assert.Equal("群岛二号v2", GwentMatchs.ParseAis("aisq2").Find(pool).DisplayName);
            Assert.Same(GwentMatchs.ParseAis("aisq2").Find(pool), GwentMatchs.ParseAis("aisq02#f").Find(pool));
        }

        [Fact]
        public void NeuralPasswordInvalidTargetsNeverEnterLegacyRooms()
        {
            var pool = new AisPool();
            var matches = new GwentMatchs(null, null, null, pool);
            foreach (var password in new[] { "aisq0", "aisq99", "aiss22", "aissk26#f", "aismo", "aisb#",
                "AISD-1", "aisg+1", "aisst1#f#", "aisnr1 ", "aisng2147483648", "aisq2x", "aisq2\0" })
            {
                Assert.True(GwentMatchs.IsAis(password));
                var target = GwentMatchs.ParseAis(password);
                Assert.False(target.IsRandom);
                Assert.Null(target.Find(pool));
                Assert.False(matches.PlayerJoin(null, password));
            }
            Assert.Empty(matches.GwentRooms);
        }

        [Fact]
        public void VersionedManifestBindsNamesRanksAndIndependentLegalDecks()
        {
            var pool = new AisPool();
            Assert.Equal(117, pool.Decks.Count);
            Assert.Equal("v2", pool.PoolVersion);
            Assert.Equal("59bb1d4bc8af5f97dfc6b3230ec6a562319f29aa7c44a8f11996b11b6e664648", pool.CheckpointSha256);
            foreach (var (code, count, name) in new[] {
                ("mo", 24, "怪兽二十四号v2"), ("ng", 24, "帝国二十四号v2"),
                ("nr", 23, "北方二十三号v2"), ("st", 21, "松鼠二十一号v2"), ("sk", 25, "群岛二十五号v2") })
            {
                var faction = pool.Decks.Where(x => x.AiId.StartsWith($"v2-{code}-", StringComparison.Ordinal)).ToArray();
                Assert.Equal(count, faction.Length);
                Assert.Equal(name, faction.Last().DisplayName);
                Assert.Equal(Enumerable.Range(1, count), faction.Select(x => x.Rank));
                Assert.Equal(faction.OrderByDescending(x => x.Elo), faction);
            }
            foreach (var deck in pool.Decks)
            {
                var player = new NeuralAIPlayer(deck, null);
                Assert.Equal(deck.DisplayName, player.PlayerName);
                Assert.EndsWith("号v2", player.PlayerName);
                Assert.Contains("v2", deck.EnglishName);
                Assert.StartsWith("v2-", deck.AiId);
                Assert.True(DeckRuleset.Standard.Accepts(player.Deck) && player.Deck.IsBasicDeck());
                Assert.True(player.Deck.Deck.Append(player.Deck.Leader).All(DiyAiCardPool.IsUserDeckCard));
                player.Deck.Deck.Clear();
                Assert.NotEmpty(deck.Deck);
            }
            string original = File.ReadAllText(AisPool.Asset("ai-deck-pool.json"));
            Assert.Throws<InvalidDataException>(() => new AisPool(original.Replace("v2-sk-01", "v1-sk-01")));
            Assert.Throws<InvalidDataException>(() => new AisPool(original.Replace("北方一号v2", "北方一号")));
        }

        private sealed class Human : Player
        {
            public Human(AisDeck deck)
            {
                PlayerName = "challenger";
                Deck = deck.Create();
            }
        }

        [Fact]
        public async Task SharedCpuSessionHonorsMaskAndMulliganSnapshot()
        {
            var pool = new AisPool();
            using var cpu = new NeuralInferenceService(pool, NullLogger<NeuralInferenceService>.Instance);
            var game = new GwentServerGame(new Human(pool.Decks[0]), new NeuralAIPlayer(pool.Decks[1], cpu));
            Assert.False(game.HeadlessFastMode);
            Assert.False(game.JoinViewList(null));
            var d = new Decision { Seat = 1, Kind = DecisionKind.Row, Options = new[] {
                DecisionOption.Row(RowPosition.MyRow1), DecisionOption.Row(RowPosition.MyRow2) } };
            var snapshot = PublicEncoder.View(game, d);
            var obs = PublicEncoder.Encode(snapshot, 0, d);
            var bytes = obs.ToBytes();
            game.PlayersHandCard[0].Add(game.PlayersDeck[0][0]);
            game.PlayersDeck[0].RemoveAt(0);
            Assert.Equal(bytes, PublicEncoder.Encode(PublicEncoder.View(game, d, snapshot), 0, d).ToBytes());
            Assert.NotEqual(bytes, PublicEncoder.Encode(PublicEncoder.View(game, d), 0, d).ToBytes());

            obs.Actions[PublicObservation.ActionMask] = 0;
            var picks = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ =>
                Task.Run(() => cpu.Choose(d, () => obs))));
            Assert.All(picks, pick => Assert.Equal(obs.ToOption(1), pick));
            Assert.Equal(0, cpu.Fallbacks);
            Assert.InRange(cpu.Choose(d, () => throw new InvalidDataException()), 0, 1);
            Assert.Equal(1, cpu.Fallbacks);
            d.Options = new[] { DecisionOption.Pass };
            Assert.Equal(0, cpu.Choose(d, () => throw new InvalidOperationException()));
            Assert.Equal(1, cpu.Fallbacks);
        }
    }
}
