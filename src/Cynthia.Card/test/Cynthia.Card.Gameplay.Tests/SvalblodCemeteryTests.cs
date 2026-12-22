using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Cynthia.Card.Gameplay.Tests
{
    public class SvalblodCemeteryTests
    {
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public async Task CorsairIsBanishedAndBothFinalCemeteryViewsExcludeIt(int owner)
        {
            var f = Prepare(owner);
            var game = f.Game;
            var pirate = f.AddCard(owner, CardId.DimunCorsair, RowPosition.MyDeck);
            var ordinary = f.AddCard(owner, CardId.GeraltOfRivia, RowPosition.MyDeck, 1);
            var inHand = f.AddCard(owner, CardId.DimunCorsair, RowPosition.MyHand);
            var enemy = f.AddCard(1 - owner, CardId.DimunCorsair, RowPosition.MyDeck);
            Assert.True(pirate.Status.IsDoomed);
            Assert.Equal(1, pirate.Status.Strength);

            await PlayLeader(f, owner);

            Assert.Equal(RowPosition.Banish, pirate.Status.CardRow);
            Assert.DoesNotContain(pirate, game.PlayersDeck[owner]);
            Assert.Same(ordinary, Assert.Single(game.PlayersCemetery[owner]));
            Assert.Contains(inHand, game.PlayersHandCard[owner]);
            Assert.Contains(enemy, game.PlayersDeck[1 - owner]);
            var mine = owner == 0 ? f.FirstPlayer : f.SecondPlayer;
            var theirs = owner == 0 ? f.SecondPlayer : f.FirstPlayer;
            var ownView = mine.ReceivedSnapshots.Last(x => x.Type == ServerOperationType.SetMyCemetery).Json;
            Assert.Equal(ownView, theirs.ReceivedSnapshots.Last(x => x.Type == ServerOperationType.SetEnemyCemetery).Json);
            Assert.Contains(CardId.GeraltOfRivia, ownView);
            Assert.DoesNotContain(CardId.DimunCorsair, ownView);
        }

        [Fact]
        public async Task UsesCurrentDoomedStatusWithoutDiscardOrDuplicateCemeteryEntry()
        {
            var f = Prepare(0);
            var marked = f.AddCard(0, CardId.GeraltOfRivia, RowPosition.MyDeck, 1);
            marked.Status.IsDoomed = true;
            var cleared = f.AddCard(0, CardId.DimunCorsair, RowPosition.MyDeck);
            cleared.Status.IsDoomed = false;
            var lethal = f.AddCard(0, CardId.DimunCorsair, RowPosition.MyDeck, 2);
            var shielded = f.AddCard(0, CardId.DimunCorsair, RowPosition.MyDeck, 2);
            shielded.Status.IsShield = true;
            var spy = f.AddCard(0, CardId.DimunCorsair, RowPosition.MyDeck);
            spy.Status.IsSpying = true;
            var observer = f.AddCard(0, CardId.GeraltOfRivia, RowPosition.MyRow2);
            var events = new CemeteryEvents(observer);
            observer.Effects.Add(events);

            await PlayLeader(f, 0);

            Assert.Same(cleared, Assert.Single(f.Game.PlayersCemetery[0]));
            Assert.Same(spy, Assert.Single(f.Game.PlayersDeck[0]));
            Assert.Empty(events.Discards);
            Assert.Equal(4, events.Entries.Count);
            foreach (var card in new[] { marked, lethal, shielded })
            {
                Assert.Equal(RowPosition.Banish, card.Status.CardRow);
                Assert.Single(events.Entries, x => x == card);
                Assert.Single(events.Banishments, x => x == card);
            }
            Assert.Single(events.Entries, x => x == cleared);
        }

        [Fact]
        public async Task OrdinaryDeckEntriesAreRepairedOnceAndOnlyLethalDamageDestroys()
        {
            var f = Prepare(0);
            var boosted = f.AddCard(0, CardId.GeraltOfRivia, RowPosition.MyDeck, 1);
            boosted.Status.HealthStatus = 3;
            boosted.Status.Armor = 1;
            var lethal = f.AddCard(0, CardId.Eskel, RowPosition.MyDeck, 2);
            var shielded = f.AddCard(0, CardId.Lambert, RowPosition.MyDeck, 2);
            shielded.Status.IsShield = true;
            var observer = f.AddCard(0, CardId.GeraltOfRivia, RowPosition.MyRow2);
            var events = new CemeteryEvents(observer);
            observer.Effects.Add(events);

            await PlayLeader(f, 0);

            Assert.Empty(f.Game.PlayersDeck[0]);
            Assert.Equal(3, f.Game.PlayersCemetery[0].Count);
            Assert.Empty(events.Deaths);
            Assert.Empty(events.Discards);
            Assert.Empty(events.Banishments);
            Assert.Same(lethal, Assert.Single(events.Destroyed));
            foreach (var card in new[] { boosted, lethal, shielded })
            {
                Assert.Single(events.Entries, x => x == card);
                Assert.Single(events.Arrivals, x => x == card);
                Assert.Contains(card, f.Game.PlayersCemetery[0]);
                Assert.Equal(0, card.Status.Armor);
                Assert.Equal(0, card.Status.HealthStatus);
                Assert.False(card.Status.IsShield);
            }
            Assert.Equal(1, boosted.Status.Strength);
            Assert.Equal(2, lethal.Status.Strength);
            Assert.Equal(4, shielded.Status.Strength);
        }

        private static HeadlessGameFixture Prepare(int owner)
        {
            var f = new HeadlessGameFixture();
            f.Game.PlayersDeck[owner].Clear();
            f.Game.PlayersLeader[owner].Clear();
            f.AddCard(owner, CardId.Svalblod, RowPosition.MyLeader);
            return f;
        }

        private static async Task PlayLeader(HeadlessGameFixture f, int owner)
        {
            await f.SynchronizeClientsAsync();
            await f.Game.RoundPlayCard(owner, new RoundInfo
            {
                HandCardIndex = -1,
                CardLocation = new CardLocation(RowPosition.MyRow1, 0)
            });
        }

        private sealed class CemeteryEvents : CardEffect, IHandlesEvent<BeforeCardToCemetery>,
            IHandlesEvent<BeforeCardBanish>, IHandlesEvent<AfterCardDiscard>,
            IHandlesEvent<AfterCardToCemetery>, IHandlesEvent<AfterCardDestroyed>, IHandlesEvent<AfterCardDeath>
        {
            public CemeteryEvents(GameCard card) : base(card) { }
            public List<GameCard> Entries { get; } = new();
            public List<GameCard> Banishments { get; } = new();
            public List<GameCard> Discards { get; } = new();
            public List<GameCard> Arrivals { get; } = new();
            public List<GameCard> Destroyed { get; } = new();
            public List<GameCard> Deaths { get; } = new();
            public Task HandleEvent(BeforeCardToCemetery e) { Entries.Add(e.Target); return Task.CompletedTask; }
            public Task HandleEvent(BeforeCardBanish e) { Banishments.Add(e.Target); return Task.CompletedTask; }
            public Task HandleEvent(AfterCardDiscard e) { Discards.Add(e.Target); return Task.CompletedTask; }
            public Task HandleEvent(AfterCardToCemetery e) { Arrivals.Add(e.Target); return Task.CompletedTask; }
            public Task HandleEvent(AfterCardDestroyed e) { Destroyed.Add(e.Target); return Task.CompletedTask; }
            public Task HandleEvent(AfterCardDeath e) { Deaths.Add(e.Target); return Task.CompletedTask; }
        }
    }
}
