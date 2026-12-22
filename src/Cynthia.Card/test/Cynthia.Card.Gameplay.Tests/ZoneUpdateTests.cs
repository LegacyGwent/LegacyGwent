using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Xunit;
using Op = Cynthia.Card.ServerOperationType;

namespace Cynthia.Card.Gameplay.Tests
{
    public class ZoneUpdateTests
    {
        private static HeadlessGameFixture Empty()
        {
            var f = new HeadlessGameFixture();
            foreach (var deck in f.Game.PlayersDeck) deck.Clear();
            return f;
        }

        private static RoundInfo Play(int index = 0) => new RoundInfo
        {
            HandCardIndex = index, CardLocation = new CardLocation(RowPosition.MyRow1, 0)
        };

        private static async Task Ready(HeadlessGameFixture f)
        {
            await f.SynchronizeClientsAsync();
            f.FirstPlayer.ReceivedSnapshots.Clear();
            f.SecondPlayer.ReceivedSnapshots.Clear();
        }

        private static List<CardStatus> Only(DeterministicHeadlessPlayer p, Op type) =>
            JsonConvert.DeserializeObject<List<CardStatus>>(Assert.Single(p.ReceivedSnapshots, s => s.Type == type).Json);

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public async Task MassBuffAndDrainKeepEveryAnimationButOnlyPublishFinalDeck(int seat)
        {
            var f = Empty();
            f.Game.PlayersLeader[seat].Clear();
            f.AddCard(seat, CardId.KingFoltest, RowPosition.MyLeader);
            for (var i = 0; i < 12; ++i) f.AddCard(seat, CardId.GeraltOfRivia, RowPosition.MyDeck);
            f.AddCard(1 - seat, CardId.Eskel, RowPosition.MyDeck);
            var hubert = f.AddCard(seat, CardId.HubertRejk, RowPosition.MyHand);
            var mine = seat == 0 ? f.FirstPlayer : f.SecondPlayer;
            var other = seat == 0 ? f.SecondPlayer : f.FirstPlayer;
            await Ready(f);
            await f.Game.RoundPlayCard(seat, Play(-1));
            var deck = Only(mine, Op.SetMyDeck);
            Assert.Equal(12, deck.Count);
            Assert.All(deck, c => Assert.Equal(1, c.HealthStatus));
            Assert.Equal(13, mine.ReceivedSnapshots.Count(s => s.Type == Op.ShowCardNumberChange));
            Assert.Equal(CardId.Eskel, Assert.Single(Only(other, Op.SetMyDeck)).CardId);
            Assert.DoesNotContain(other.ReceivedSnapshots, s => s.Type == Op.SetEnemyDeck);

            Assert.Equal(1, hubert.Status.HealthStatus);
            mine.ReceivedSnapshots.Clear();
            await f.Game.RoundPlayCard(seat, Play());
            Assert.Equal(13, hubert.Status.HealthStatus);
            Assert.All(Only(mine, Op.SetMyDeck), c => Assert.Equal(0, c.HealthStatus));
            Assert.Equal(24, mine.ReceivedSnapshots.Count(s => s.Type == Op.ShowCardNumberChange));
        }

        [Fact]
        public async Task AnnaPublishesSortedDeckBeforePlacementAndRetainsEveryMove()
        {
            var f = Empty();
            f.Game.PlayersLeader[0].Clear();
            f.AddCard(0, CardId.AnnaHenrietta, RowPosition.MyLeader);
            for (var i = 0; i < 9; ++i) f.AddCard(0, CardId.GeraltOfRivia, RowPosition.MyDeck, 10 + i);
            var medic = f.AddCard(0, CardId.VicovaroMedic, RowPosition.MyDeck, 2);
            f.AddCard(1, CardId.Eskel, RowPosition.MyDeck);
            await Ready(f);
            await f.Game.RoundPlayCard(0, Play(-1));
            Assert.Contains(medic, f.Game.PlayersPlace[0].SelectMany(r => r));
            var ops = f.FirstPlayer.ReceivedSnapshots.ToList();
            var choice = ops.FindIndex(s => s.Type == Op.PlayCard);
            Assert.True(choice > 0);
            var before = Assert.Single(ops.Take(choice), o => o.Type == Op.SetMyDeck);
            Assert.DoesNotContain(CardId.VicovaroMedic, before.Json);
            Assert.Equal(9, JsonConvert.DeserializeObject<List<CardStatus>>(before.Json).Count);
            Assert.Single(ops.Skip(choice), s => s.Type == Op.SetMyDeck);
            foreach (var p in new[] { f.FirstPlayer, f.SecondPlayer })
                Assert.Equal(13, p.ReceivedSnapshots.Count(s => s.Type == Op.CardMove));
            var enemyViews = f.SecondPlayer.ReceivedSnapshots.Where(s => s.Type == Op.SetMyDeck).ToList();
            Assert.Equal(2, enemyViews.Count);
            Assert.All(enemyViews, s => Assert.DoesNotContain(CardId.GeraltOfRivia, s.Json));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public async Task MourntartPreservesBanishOrderAndPublishesTheSameCemeteryToBothSeats(int seat)
        {
            var f = Empty();
            var eater = f.AddCard(seat, CardId.Mourntart, RowPosition.MyHand);
            var seen = new Banished(eater);
            eater.Effects.Add(seen);
            var survivor = f.AddCard(seat, CardId.GeraltOfRivia, RowPosition.MyCemetery);
            var consumed = Enumerable.Range(0, 20).Select(_ =>
                f.AddCard(seat, CardId.VicovaroMedic, RowPosition.MyCemetery)).ToList();
            await Ready(f);
            await f.Game.RoundPlayCard(seat, Play());
            Assert.Equal(consumed, seen.Targets);
            Assert.Equal(20, eater.Status.HealthStatus);
            Assert.All(consumed, c => Assert.Equal(RowPosition.Banish, c.Status.CardRow));
            var mine = Only(seat == 0 ? f.FirstPlayer : f.SecondPlayer, Op.SetMyCemetery);
            var theirs = Only(seat == 0 ? f.SecondPlayer : f.FirstPlayer, Op.SetEnemyCemetery);
            Assert.Equal(survivor.Status.CardId, Assert.Single(mine).CardId);
            Assert.Equal(Assert.Single(mine).CardId, Assert.Single(theirs).CardId);
        }

        private sealed class Banished : CardEffect, IHandlesEvent<BeforeCardBanish>
        {
            public Banished(GameCard card) : base(card) { }
            public List<GameCard> Targets { get; } = new List<GameCard>();
            public Task HandleEvent(BeforeCardBanish e)
            {
                Targets.Add(e.Target);
                return Task.CompletedTask;
            }
        }

        private sealed class DuringPlay : CardEffect
        {
            private readonly Func<Task> _run;
            public DuringPlay(GameCard card, Func<Task> run) : base(card) => _run = run;
            public override async Task<int> CardPlayEffect(bool isSpying, bool isReveal)
            {
                await _run();
                return 0;
            }
        }

        private static void Script(HeadlessGameFixture f, Func<Task> run)
        {
            var card = f.AddCard(0, CardId.GeraltOfRivia, RowPosition.MyHand);
            HeadlessGameFixture.ReplaceMainEffect(card, new DuringPlay(card, run));
        }

        [Fact]
        public async Task OpponentChoiceSeesBothZonesAndLaterMutationsStillFlushWithoutFinalRefresh()
        {
            var f = Empty();
            var g = f.Game;
            var moved = f.AddCard(0, CardId.Eskel, RowPosition.MyDeck);
            var kept = f.AddCard(0, CardId.Dandelion, RowPosition.MyDeck, 4);
            var banished = f.AddCard(1, CardId.VicovaroMedic, RowPosition.MyDeck);
            var chose = false;
            f.SecondPlayer.MenuSelectionOverride = _ =>
            {
                Assert.Empty(Only(f.SecondPlayer, Op.SetMyDeck));
                Assert.Equal(CardId.Dandelion, Assert.Single(Only(f.FirstPlayer, Op.SetMyDeck)).CardId);
                Assert.Equal(CardId.Eskel, Assert.Single(Only(f.SecondPlayer, Op.SetEnemyCemetery)).CardId);
                chose = true;
                return new[] { 0 };
            };
            Script(f, async () =>
            {
                await g.LogicCardMove(moved, g.PlayersCemetery[0], 0);
                await banished.Effect.Banish();
                await g.GetSelectMenuCards(1, new[] { moved });
                kept.Status.Strength++;
                await g.ShowSetCard(kept);
                await moved.Effect.Banish();
            });
            await Ready(f);
            await g.RoundPlayCard(0, Play(), false, false);
            Assert.True(chose);
            var grave = f.SecondPlayer.ReceivedSnapshots.Where(s => s.Type == Op.SetEnemyCemetery).ToArray();
            Assert.Equal(2, grave.Length);
            Assert.Equal("[]", grave.Last().Json);
            var deck = f.FirstPlayer.ReceivedSnapshots.Last(s => s.Type == Op.SetMyDeck);
            Assert.Equal(5, JsonConvert.DeserializeObject<List<CardStatus>>(deck.Json).Single().Strength);
        }

        [Fact]
        public async Task FailedPlayFlushesChangesAndRestoresImmediatePublication()
        {
            var f = Empty();
            var card = f.AddCard(1, CardId.Eskel, RowPosition.MyDeck);
            Script(f, async () =>
            {
                await f.Game.LogicCardMove(card, f.Game.PlayersCemetery[1], 0);
                throw new InvalidOperationException("interrupted");
            });
            await Ready(f);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Game.RoundPlayCard(0, Play()));
            Assert.Equal("interrupted", error.Message);
            Assert.Empty(Only(f.SecondPlayer, Op.SetMyDeck));
            Assert.Equal(CardId.Eskel, Assert.Single(Only(f.FirstPlayer, Op.SetEnemyCemetery)).CardId);
            await f.Game.ShowSetCard(card);
            Assert.Equal(2, f.FirstPlayer.ReceivedSnapshots.Count(s => s.Type == Op.SetEnemyCemetery));
        }

        [Fact]
        public async Task PointDisplayExplicitRefreshAndPacketFlushAreBarriers()
        {
            var f = Empty();
            var g = f.Game;
            var land = f.AddCard(1, CardId.LandOfAThousandFables, RowPosition.MyDeck, 6);
            var card = f.AddCard(0, CardId.Eskel, RowPosition.MyDeck);
            Script(f, async () =>
            {
                await g.LogicCardMove(land, g.PlayersCemetery[1], 0);
                await g.SetPointInfo();
                Assert.Equal(6, Assert.Single(Only(f.FirstPlayer, Op.SetEnemyCemetery)).Strength);
                var ops = f.FirstPlayer.ReceivedSnapshots.ToList();
                Assert.True(ops.FindIndex(s => s.Type == Op.SetEnemyCemetery) < ops.FindLastIndex(s => s.Type == Op.SetPointInfo));
                await g.SetDeckInfo(0);
                Assert.Single(Only(f.FirstPlayer, Op.SetMyDeck));
                card.Status.Strength++;
                await g.ShowSetCard(card);
                await g.SendOperactionList();
                Assert.Equal(2, f.FirstPlayer.ReceivedSnapshots.Count(s => s.Type == Op.SetMyDeck));
            });
            await Ready(f);
            await g.RoundPlayCard(0, Play(), false, false);
            Assert.Equal(2, f.FirstPlayer.ReceivedSnapshots.Count(s => s.Type == Op.SetMyDeck));
        }
    }
}
