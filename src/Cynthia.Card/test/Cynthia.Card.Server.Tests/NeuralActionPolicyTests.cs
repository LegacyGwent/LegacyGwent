using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Cynthia.Card.AI.Neural;
using Cynthia.Card.Common.GwentGame;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cynthia.Card.Server.Tests
{
    public class NeuralActionPolicyTests
    {
        private static bool Legal(PublicObservation obs, int option) =>
            obs.Actions[Enumerable.Range(0, obs.Choices).Single(i => obs.ToOption(i) == option)
                * PublicObservation.ActionWidth + PublicObservation.ActionMask] == 1;

        private static (Decision, PublicObservation) Turn(int score, int opponentScore, int opponentWins,
            bool card, bool leader, DecisionKind kind = DecisionKind.Turn)
        {
            var view = new ClientGameData
            {
                MyRow1Point = score,
                EnemyRow1Point = opponentScore,
                EnemyWinCount = opponentWins,
                IsMyLeader = leader
            };
            var options = new System.Collections.Generic.List<DecisionOption>();
            if (card)
            {
                view.MyHandCard.Add(new CardStatus(Balance.ShowCardId));
                options.Add(DecisionOption.At(new CardLocation(RowPosition.MyHand, 0)));
            }
            if (leader)
            {
                view.MyLeader.Add(new CardStatus(Balance.ShowCardId));
                options.Add(DecisionOption.At(new CardLocation(RowPosition.MyLeader, 0)));
            }
            options.Add(DecisionOption.Pass);
            var d = new Decision { Kind = kind, Options = options.ToArray() };
            return (d, PublicEncoder.Encode(view, 1, d));
        }

        [Theory]
        [InlineData(2, 5, 1, true, false, true, true)]
        [InlineData(5, 5, 1, true, false, true, true)]
        [InlineData(6, 5, 1, true, false, true, false)]
        [InlineData(2, 5, 0, true, false, true, false)]
        [InlineData(2, 5, 1, false, false, true, false)]
        [InlineData(2, 5, 1, false, true, true, true)]
        [InlineData(2, 5, 1, true, false, false, false)]
        public void MatchPointGuardUsesPublicScoreAndPlayableOptions(int score, int opponentScore,
            int opponentWins, bool card, bool leader, bool guard, bool expected)
        {
            var (d, obs) = Turn(score, opponentScore, opponentWins, card, leader);
            Assert.Equal(expected, NeuralActionPolicy.Apply(obs, d, guard));
            Assert.Equal(!expected, Legal(obs, d.Options.Length - 1));
            for (int i = 0; i < d.Options.Length - 1; i++) Assert.True(Legal(obs, i));
        }

        [Fact]
        public void GuardDoesNotRemoveOnlyUnmaskedActionOrAffectOtherDecisionKinds()
        {
            var (turn, obs) = Turn(5, 5, 1, true, false);
            obs.Actions[PublicObservation.ActionMask] = 0;
            Assert.False(NeuralActionPolicy.Apply(obs, turn, true));
            Assert.False(Legal(obs, 0));
            Assert.True(Legal(obs, 1));

            var (place, other) = Turn(5, 5, 1, true, false, DecisionKind.Place);
            Assert.False(NeuralActionPolicy.Apply(other, place, true));
            Assert.True(Legal(other, 1));
        }

        private static Decision BidMenu(bool isBid = true)
        {
            int[] values = { 29, 0, -5, 13, 12, 1, 8 };
            return new Decision
            {
                Kind = DecisionKind.Menu,
                IsBid = isBid,
                Menu = new MenuSelectCardInfo
                {
                    SelectList = values.Select(value => new CardStatus(Balance.ShowCardId)
                    {
                        Name = value.ToString(CultureInfo.InvariantCulture), Strength = value
                    }).ToArray()
                },
                Options = new[] { 4, 2, 3, 1, 5, 0, 6 }.Select(DecisionOption.Menu).ToArray()
            };
        }

        [Fact]
        public void BidMaskUsesNamedValuesAndOriginalOptionIndices()
        {
            var d = BidMenu();
            var obs = PublicEncoder.Encode(new ClientGameData(), 0, d);
            Assert.Equal(0, NeuralActionPolicy.BidOption(d, 12));
            Assert.Equal(3, NeuralActionPolicy.BidOption(d, 0));
            Assert.Equal(-1, NeuralActionPolicy.BidOption(d, 11));
            Assert.Equal(29, NeuralActionPolicy.Bid(d, 5));
            Assert.False(NeuralActionPolicy.Apply(obs, d, guardMatchPoint: false));
            Assert.Equal(new[] { true, false, false, true, true, false, true },
                Enumerable.Range(0, d.Options.Length).Select(i => Legal(obs, i)).ToArray());

            var ordinary = BidMenu(isBid: false);
            var ordinaryObs = PublicEncoder.Encode(new ClientGameData(), 0, ordinary);
            Assert.False(NeuralActionPolicy.Apply(ordinaryObs, ordinary, guardMatchPoint: true));
            Assert.All(Enumerable.Range(0, ordinary.Options.Length), i => Assert.True(Legal(ordinaryObs, i)));
        }

        [Fact]
        public void LaterPoolChoosesHighestLegalModelScoreAndBoundsFallback()
        {
            var json = File.ReadAllText(AisPool.Asset("ai-deck-pool.json"));
            using var cpu = new NeuralInferenceService(new AisPool(json.Replace("v1", "v2")),
                NullLogger<NeuralInferenceService>.Instance);
            var d = BidMenu();
            var obs = PublicEncoder.Encode(new ClientGameData(), 0, d);
            NeuralActionPolicy.Apply(obs, d, guardMatchPoint: true);
            var scores = cpu.Evaluate(obs).LogProbs;
            int expected = Enumerable.Range(0, obs.Choices)
                .Where(i => Legal(obs, obs.ToOption(i))).OrderByDescending(i => scores[i]).First();
            int choice = cpu.Choose(d, () => PublicEncoder.Encode(new ClientGameData(), 0, d));
            Assert.Equal(obs.ToOption(expected), choice);
            Assert.InRange(NeuralActionPolicy.Bid(d, choice), 0, 12);
            Assert.Equal(0, cpu.Fallbacks);

            for (int repeat = 0; repeat < 12; repeat++)
            {
                int fallback = cpu.Choose(d, () => throw new InvalidDataException());
                Assert.InRange(NeuralActionPolicy.Bid(d, fallback), 0, 12);
            }
            Assert.Equal(12, cpu.Fallbacks);
            var forcedFallback = new Decision { Kind = DecisionKind.Turn, Options = new[] {
                DecisionOption.Pass, DecisionOption.At(new CardLocation(RowPosition.MyLeader, 0)) } };
            Assert.Equal(1, cpu.Choose(forcedFallback, () => throw new InvalidDataException()));

            using var v1 = new NeuralInferenceService(new AisPool(json), NullLogger<NeuralInferenceService>.Instance);
            Assert.Equal(NeuralActionPolicy.BidOption(d, 1), v1.Choose(d, () => throw new InvalidDataException()));
            Assert.Equal(0, v1.Fallbacks);
        }
    }
}
