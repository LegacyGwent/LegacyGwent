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
        public void NeuralPasswordIsReservedExactly(string password, bool expected) =>
            Assert.Equal(expected, GwentMatchs.IsAis(password));

        [Fact]
        public void VersionedManifestBindsNamesRanksAndIndependentLegalDecks()
        {
            var pool = new AisPool();
            Assert.Equal(105, pool.Decks.Count);
            Assert.Equal("v1", pool.PoolVersion);
            Assert.Equal("群岛二十二号v1", pool.Decks.Single(x => x.AiId == "v1-sk-22").DisplayName);
            foreach (var deck in pool.Decks)
            {
                var player = new NeuralAIPlayer(deck, null);
                Assert.Equal(deck.DisplayName, player.PlayerName);
                Assert.EndsWith("号v1", player.PlayerName);
                Assert.Contains("v1", deck.EnglishName);
                Assert.StartsWith("v1-", deck.AiId);
                Assert.True(DeckRuleset.Standard.Accepts(player.Deck) && player.Deck.IsBasicDeck());
                Assert.True(player.Deck.Deck.Append(player.Deck.Leader).All(DiyAiCardPool.IsUserDeckCard));
                player.Deck.Deck.Clear();
                Assert.NotEmpty(deck.Deck);
            }
            string original = File.ReadAllText(AisPool.Asset("ai-deck-pool.json"));
            Assert.Throws<InvalidDataException>(() => new AisPool(original.Replace("v1-sk-01", "v2-sk-01")));
            Assert.Throws<InvalidDataException>(() => new AisPool(original.Replace("北方一号v1", "北方一号")));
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
