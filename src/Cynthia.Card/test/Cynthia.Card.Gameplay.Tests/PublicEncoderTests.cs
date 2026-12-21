using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Cynthia.Card.AI.Neural;
using Cynthia.Card.Server;
using Xunit;

namespace Cynthia.Card.Gameplay.Tests
{
    public class PublicEncoderTests
    {
        private static readonly GwentCardDataService Cards = new GwentCardDataService();

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public async Task HiddenChangesAndDrawOrderLeaveEveryByteUntouched(int seat)
        {
            var game = GwentServerGame.CreateHeadless(GwentDeck.CreateBasicDeck(0), GwentDeck.CreateBasicDeck(0),
                Cards, 7, (_, _, _) => 0);
            await game.LogicDrawCard(0, 7);
            await game.LogicDrawCard(1, 7);
            int enemy = 1 - seat;
            var row = game.PlayersPlace[enemy][0];
            var trap = new GameCard(game, enemy, new CardStatus("54012") { Conceal = true }, "54012");
            row.Add(trap);
            var requests = new[] {
                new Decision { Kind = DecisionKind.Mulligan, Options = new[] {
                    DecisionOption.At(new CardLocation(RowPosition.MyHand, 0)), DecisionOption.EndMulligan } },
                new Decision { Kind = DecisionKind.Turn, Options = new[] {
                    DecisionOption.At(new CardLocation(RowPosition.MyLeader, 0)), DecisionOption.Pass } },
                new Decision { Kind = DecisionKind.Row, Options = new[] {
                    DecisionOption.Row(RowPosition.EnemyRow1, 0), DecisionOption.Row(RowPosition.EnemyRow1, 1) } },
                new Decision { Kind = DecisionKind.Place, Options = new[] {
                    DecisionOption.At(new CardLocation(RowPosition.EnemyRow1, 0)),
                    DecisionOption.At(new CardLocation(RowPosition.EnemyHand, 0)) } },
                new Decision { Kind = DecisionKind.Menu, Menu = new MenuSelectCardInfo {
                    SelectList = new[] { new CardStatus(), new CardStatus("54021") } },
                    Selected = new[] { DecisionOption.Menu(1) },
                    Options = new[] { DecisionOption.Menu(0), DecisionOption.Confirm } }
            };
            foreach (var d in requests) d.Seat = seat;
            var reference = requests.Select(d => PublicEncoder.Encode(game, d).ToBytes()).ToArray();
            var random = new Random(750);
            var keys = GwentMap.CardMap.Keys.ToArray();
            for (int repeat = 0; repeat < 32; repeat++)
            {
                foreach (var c in game.PlayersHandCard[enemy].Concat(game.PlayersDeck[enemy]).Append(trap))
                {
                    var id = keys[random.Next(keys.Length)];
                    c.Status = new CardStatus(id) { Strength = random.Next(99), Armor = random.Next(99),
                        IsLock = random.Next(2) == 1, Conceal = c == trap, IsShield = random.Next(2) == 1 };
                }
                game.PlayersDeck[seat] = game.PlayersDeck[seat].OrderBy(_ => random.Next()).ToList();
                for (int i = 0; i < requests.Length; i++)
                    Assert.Equal(reference[i], PublicEncoder.Encode(game, requests[i]).ToBytes());
            }
            game.PlayersHandCard[enemy][0].Status.IsReveal = true;
            Assert.False(reference[1].SequenceEqual(PublicEncoder.Encode(game, requests[1]).ToBytes()));
        }

        [Fact]
        public void DeckMultiplicityIsDynamicAndSelectedCandidatesCannotBeReused()
        {
            var v = new ClientGameData { MyDeck = Enumerable.Repeat(new CardStatus("54012"), 79).ToList() };
            var d = new Decision { Kind = DecisionKind.Menu,
                Menu = new MenuSelectCardInfo { SelectList = new[] { new CardStatus("54021"), new CardStatus("54012") } },
                Selected = new[] { DecisionOption.Menu(0) },
                Options = new[] { DecisionOption.Menu(1), DecisionOption.Confirm } };
            var obs = PublicEncoder.Encode(v, 0, d);
            Assert.Contains(Enumerable.Range(1, obs.Count - 1), i =>
                obs.Entities[i * PublicObservation.EntityWidth + PublicObservation.CopyCount] == 79);
            Assert.Equal(1, Enumerable.Range(1, obs.Count - 1).Count(i =>
                obs.Entities[i * PublicObservation.EntityWidth + PublicObservation.Selected] != 0));
            d.Options[0] = DecisionOption.Menu(0);
            Assert.Throws<InvalidOperationException>(() => PublicEncoder.Encode(v, 0, d));
        }

        [Fact]
        public void MenuOrderIsPrivateButLabelsAndSelectionOrderAreVisible()
        {
            var v = new ClientGameData();
            var cards = new[] { new CardStatus("54021") { Name = "A" }, new CardStatus("54021") { Name = "B" },
                new CardStatus("54012"), new CardStatus() };
            var d = new Decision { Kind = DecisionKind.Menu, Menu = new MenuSelectCardInfo { SelectList = cards },
                Options = Enumerable.Range(0, cards.Length).Select(DecisionOption.Menu).ToArray() };
            var a = PublicEncoder.Encode(v, 0, d);
            Array.Reverse(cards);
            var b = PublicEncoder.Encode(v, 0, d);
            Assert.Equal(a.ToBytes(), b.ToBytes());
            for (int i = 0; i < cards.Length; ++i) Assert.Equal(3 - a.ToOption(i), b.ToOption(i));
            cards[2].Name = "A";
            Assert.False(b.ToBytes().SequenceEqual(PublicEncoder.Encode(v, 0, d).ToBytes()));
            cards[2].Name = "B";
            d.Selected = new[] { DecisionOption.Menu(2), DecisionOption.Menu(3) };
            d.Options = d.Options.Take(2).ToArray();
            var before = PublicEncoder.Encode(v, 0, d);
            Array.Reverse(d.Selected);
            Assert.False(before.ToBytes().SequenceEqual(PublicEncoder.Encode(v, 0, d).ToBytes()));
        }

        [Fact]
        public void OwnTrapIsVisibleAndEnemyAmbushInTransitIsPrivate()
        {
            var v = new ClientGameData();
            v.MyPlace[0].Add(new CardStatus("54012") { Conceal = true });
            v.EnemyStay.Add(new CardStatus("54012") { IsConcealCard = true });
            var d = new Decision();
            var a = PublicEncoder.Encode(v, 0, d).ToBytes();
            v.EnemyStay[0] = new CardStatus("54021") { IsConcealCard = true };
            Assert.Equal(a, PublicEncoder.Encode(v, 0, d).ToBytes());
            v.MyPlace[0][0] = new CardStatus("54021") { Conceal = true };
            Assert.False(a.SequenceEqual(PublicEncoder.Encode(v, 0, d).ToBytes()));
        }

        [Fact]
        public async Task AllRealAtomicRequestsMatchTheSharedClientViewAndFoldSingletons()
        {
            var seen = new HashSet<DecisionKind>();
            for (int seed = 40; seed < 44; seed++)
            {
                int calls = 0;
                var rng = new Random(seed);
                GwentServerGame game = null;
                game = GwentServerGame.CreateCollector(GwentDeck.CreateBasicDeck(0), GwentDeck.CreateBasicDeck(0),
                    Cards, seed, async d =>
                    {
                        await Task.Yield();
                        calls++;
                        seen.Add(d.Kind);
                        var fast = PublicEncoder.Encode(game, d);
                        // Independent production snapshot. Deck and row updates travel separately.
                        var client = new ClientGameData();
                        var side = d.Seat == 0 ? TwoPlayer.Player1 : TwoPlayer.Player2;
                        int me = d.Seat, them = 1 - me;
                        if (game.PlayersLeader.All(zone => zone.Count > 0))
                            client.SetAllInfo(game.GetAllInfo(side));
                        else
                        {
                            // During a nested leader effect the slot can be empty. GetAllInfo
                            // assumes both leaders exist. Reconstruct the incremental view here.
                            client.SetGameInfo(game.GetGameInfo(side));
                            IList<CardStatus> Status(IEnumerable<GameCard> zone) => zone.Select(c => c.Status).ToList();
                            client.MyHandCard = Status(game.PlayersHandCard[me]);
                            client.EnemyHandCard = Status(game.PlayersHandCard[them]);
                            client.MyPlace = game.PlayersPlace[me].Select(Status).ToArray();
                            client.EnemyPlace = game.PlayersPlace[them].Select(Status).ToArray();
                            client.MyStay = Status(game.PlayersStay[me]);
                            client.EnemyStay = Status(game.PlayersStay[them]);
                            client.MyCemetery = Status(game.PlayersCemetery[me]);
                            client.EnemyCemetery = Status(game.PlayersCemetery[them]);
                            client.MyLeader = Status(game.PlayersLeader[me]);
                            client.EnemyLeader = Status(game.PlayersLeader[them]);
                            client.IsMyLeader = game.IsPlayersLeader[me];
                            client.IsEnemyLeader = game.IsPlayersLeader[them];
                        }
                        client.SetMyDeckInfo(game.PlayersDeck[d.Seat].Select(c => c.Status)
                            .Concat(d.MulliganPool.Select(id => new CardStatus(id))).Reverse().ToList());
                        client.MyDeckCount += d.MulliganPool.Count;
                        for (int row = 0; row < 3; ++row)
                        {
                            client.MyRowStatus[row] = game.GameRowEffect[d.Seat][row].RowStatus;
                            client.EnemyRowStatus[row] = game.GameRowEffect[1 - d.Seat][row].RowStatus;
                        }
                        var other = PublicEncoder.Encode(client, game.CurrentRoundCount, d);
                        Assert.True(fast.ToBytes().SequenceEqual(other.ToBytes()), $"Parity failed at {d.Kind}/{calls}");
                        Assert.True(fast.Choices >= 2);
                        for (int i = 0; i < fast.Choices; i++)
                        {
                            int offset = i * PublicObservation.ActionWidth;
                            Assert.InRange(fast.Actions[offset], 1f, fast.Count - 1f);
                            Assert.Equal(1f, fast.Actions[offset + PublicObservation.ActionMask]);
                        }
                        int sample = rng.Next(fast.Choices);
                        int index = fast.ToOption(sample);
                        Assert.InRange(index, 0, d.Options.Length - 1);
                        if (d.Options[index].Kind == PointerKind.Menu)
                        {
                            var c = d.Menu.SelectList[d.Options[index].Index];
                            int ptr = (int)fast.Actions[sample * PublicObservation.ActionWidth];
                            if (!c.IsCardBack && !c.Conceal && c.CardId != null)
                                Assert.Equal(GwentMap.CardIdMap[c.CardId] + 1, fast.Entities[ptr * PublicObservation.EntityWidth]);
                        }
                        return index;
                    });
                var result = await game.Play().WaitAsync(TimeSpan.FromSeconds(10));
                Assert.InRange(result.ValidCount, 2, 3);
                Assert.Equal(calls, game.HeadlessSteps - game.HeadlessForced);
            }
            Assert.Equal(5, seen.Count);
        }
    }
}
