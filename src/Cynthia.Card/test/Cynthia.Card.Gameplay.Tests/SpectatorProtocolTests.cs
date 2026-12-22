using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Cynthia.Card.Server;
using Newtonsoft.Json;
using Xunit;

namespace Cynthia.Card.Gameplay.Tests
{
    public class SpectatorProtocolTests
    {
        [Fact]
        public void ExistingWireIdsRemainStable()
        {
            var existing = new[] {
                ServerOperationType.GameStart,
                ServerOperationType.GetDragOrPass,
                ServerOperationType.RoundEnd,
                ServerOperationType.GameEnd,
                ServerOperationType.EndOfBigRound,
                ServerOperationType.CardsToCemetery,
                ServerOperationType.Debug,
                ServerOperationType.MessageBox,
                ServerOperationType.ClientDelay,
                ServerOperationType.RemindYouRoundStart,
                ServerOperationType.BigRoundShowPoint,
                ServerOperationType.BigRoundSetMessage,
                ServerOperationType.BigRoundShowClose,
                ServerOperationType.MulliganStart,
                ServerOperationType.MulliganData,
                ServerOperationType.GetMulliganInfo,
                ServerOperationType.MulliganEnd,
                ServerOperationType.SelectMenuCards,
                ServerOperationType.SelectPlaceCards,
                ServerOperationType.SelectRow,
                ServerOperationType.PlayCard,
                ServerOperationType.CardMove,
                ServerOperationType.CardOn,
                ServerOperationType.CardDown,
                ServerOperationType.CreateCard,
                ServerOperationType.ShowWeatherApply,
                ServerOperationType.ShowCardIconEffect,
                ServerOperationType.ShowCardBreakEffect,
                ServerOperationType.ShowCardNumberChange,
                ServerOperationType.ShowBullet,
                ServerOperationType.SetCard,
                ServerOperationType.SetMulliganInfo,
                ServerOperationType.SetCoinInfo,
                ServerOperationType.SetAllInfo,
                ServerOperationType.SetGameInfo,
                ServerOperationType.SetCardsInfo,
                ServerOperationType.SetPointInfo,
                ServerOperationType.SetCountInfo,
                ServerOperationType.SetPassInfo,
                ServerOperationType.SetWinCountInfo,
                ServerOperationType.SetMyCemetery,
                ServerOperationType.SetEnemyCemetery,
                ServerOperationType.SetMyDeck,
                ServerOperationType.SetNameInfo
            };
            for (var id = 0; id < existing.Length; id++) Assert.Equal(id, (int)existing[id]);
            Assert.Equal(30, (int)ServerOperationType.SetCard);
            Assert.Equal(42, (int)ServerOperationType.SetMyDeck);
            Assert.Equal(43, (int)ServerOperationType.SetNameInfo);
            Assert.Equal(44, (int)ServerOperationType.SetEnemyDeck);
            Assert.Equal(45, (int)ServerOperationType.MessageBoxAutoClose);
            Assert.Equal(46, System.Enum.GetValues<ServerOperationType>().Distinct().Count());
        }

        private static HeadlessGameFixture CreateEmptyDeckFixture()
        {
            var fixture = new HeadlessGameFixture();
            fixture.Game.PlayersDeck[0].Clear();
            fixture.Game.PlayersDeck[1].Clear();
            return fixture;
        }

        private static Viewer Record(HeadlessGameFixture fixture, List<Operation<ServerOperationType>> operations, bool forwardPlayer = false)
        {
            var viewer = new Viewer(new User("protocol-viewer", "headless"), () => null);
            viewer.Receive -= viewer.AddOperation;
            viewer.Receive += args =>
            {
                // Capture serialized values immediately, just as the transport does.
                operations.Add(JsonConvert.DeserializeObject<Operation<ServerOperationType>>(
                    JsonConvert.SerializeObject(args.Result)));
                return Task.CompletedTask;
            };
            if (forwardPlayer)
                fixture.FirstPlayer.Receive += args =>
                {
                    operations.Add(JsonConvert.DeserializeObject<Operation<ServerOperationType>>(
                        JsonConvert.SerializeObject(args.Result)));
                    return Task.CompletedTask;
                };
            fixture.Game.ViewList.Add(viewer);
            return viewer;
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public async Task SnapshotAndSinglePlayerDeckRefreshUseTheSamePerspective(int owner)
        {
            var f = CreateEmptyDeckFixture();
            var first = f.AddCard(0, CardId.GeraltOfRivia, RowPosition.MyDeck);
            var second = f.AddCard(1, CardId.Dandelion, RowPosition.MyDeck);
            second.Status.IsPremium = true;
            var messages = new List<Operation<ServerOperationType>>();
            var viewer = Record(f, messages);
            await (Task)typeof(GwentServerGame).GetMethod("InitializeSpectator", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(f.Game, new object[] { viewer });
            AssertDeck(messages, ServerOperationType.SetMyDeck, first.Status.CardId, false);
            AssertDeck(messages, ServerOperationType.SetEnemyDeck, second.Status.CardId, true);
            messages.Clear();
            await f.Game.SetDeckInfo(owner);
            AssertDeck(messages, owner == 0 ? ServerOperationType.SetMyDeck : ServerOperationType.SetEnemyDeck,
                owner == 0 ? first.Status.CardId : second.Status.CardId, owner == 1);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public async Task SvalblodOnlyPublishesTheCompletedPowerBatchAndFinalDeck(int owner)
        {
            var f = CreateEmptyDeckFixture();
            f.Game.PlayersLeader[owner].Clear();
            f.AddCard(owner, CardId.Svalblod, RowPosition.MyLeader);
            for (int i = 0; i < 30; i++)
                f.AddCard(owner, CardId.GeraltOfRivia, RowPosition.MyDeck, 5);
            f.AddCard(1 - owner, CardId.Dandelion, RowPosition.MyDeck);
            await f.SynchronizeClientsAsync();
            var messages = new List<Operation<ServerOperationType>>();
            Record(f, messages);
            var mine = owner == 0 ? f.FirstPlayer : f.SecondPlayer;
            var other = owner == 0 ? f.SecondPlayer : f.FirstPlayer;
            mine.ReceivedSnapshots.Clear();
            other.ReceivedSnapshots.Clear();

            await f.Game.RoundPlayCard(owner, new RoundInfo
            {
                HandCardIndex = -1, CardLocation = new CardLocation(RowPosition.MyRow1, 0)
            });

            var decks = mine.ReceivedSnapshots.Where(x => x.Type == ServerOperationType.SetMyDeck)
                .Select(x => x.Json).ToArray();
            Assert.Equal(2, decks.Length);
            Assert.Equal(decks[0], decks[1]);
            var cards = JsonConvert.DeserializeObject<List<CardStatus>>(decks[0]);
            Assert.Equal(30, cards.Count);
            Assert.All(cards, c => { Assert.Equal(7, c.Strength); Assert.Equal(-2, c.HealthStatus); });
            Assert.Equal(60, mine.ReceivedSnapshots.Count(x => x.Type == ServerOperationType.ShowCardNumberChange));
            var viewerType = owner == 0 ? ServerOperationType.SetMyDeck : ServerOperationType.SetEnemyDeck;
            Assert.Equal(decks, messages.Where(x => x.OperationType == viewerType).Select(x => x.Arguments.Single()));
            var otherDeck = Assert.Single(other.ReceivedSnapshots, x => x.Type == ServerOperationType.SetMyDeck);
            Assert.Contains(CardId.Dandelion, otherDeck.Json);
            Assert.DoesNotContain(CardId.GeraltOfRivia, otherDeck.Json);
            Assert.DoesNotContain(other.ReceivedSnapshots, x => x.Type == ServerOperationType.SetEnemyDeck);
        }

        [Fact]
        public async Task DeckBatchFlushesBeforeDecisionsAndOnMovesWithoutDelayingTheOtherSeat()
        {
            var f = CreateEmptyDeckFixture();
            var mine = f.AddCard(0, CardId.GeraltOfRivia, RowPosition.MyDeck, 5);
            var remaining = f.AddCard(0, CardId.Eskel, RowPosition.MyDeck, 3);
            var other = f.AddCard(1, CardId.Dandelion, RowPosition.MyDeck, 4);
            await f.SynchronizeClientsAsync();
            f.FirstPlayer.ReceivedSnapshots.Clear();
            f.SecondPlayer.ReceivedSnapshots.Clear();
            var updates = f.FirstPlayer.ReceivedSnapshots;
            await f.Game.BatchDeckStatusUpdates(0, async () =>
            {
                mine.Status.Strength++;
                await f.Game.BatchDeckStatusUpdates(0, () => f.Game.ShowSetCard(mine));
                Assert.Empty(updates);
                await f.Game.ShowSetCard(other);
                Assert.Single(f.SecondPlayer.ReceivedSnapshots, x => x.Type == ServerOperationType.SetMyDeck);
                f.SecondPlayer.MenuSelectionOverride = _ =>
                {
                    var beforeChoice = Assert.Single(updates, x => x.Type == ServerOperationType.SetMyDeck);
                    var visible = JsonConvert.DeserializeObject<List<CardStatus>>(beforeChoice.Json);
                    Assert.Equal(6, visible.Single(c => c.CardId == CardId.GeraltOfRivia).Strength);
                    return new[] { 0 };
                };
                await f.Game.GetSelectMenuCards(1, new[] { other });
                mine.Status.Strength++;
                await f.Game.ShowSetCard(mine);
                await f.Game.LogicCardMove(mine, f.Game.PlayersHandCard[0], 0);
                var moved = updates.Last(x => x.Type == ServerOperationType.SetMyDeck);
                Assert.Equal(3, JsonConvert.DeserializeObject<List<CardStatus>>(moved.Json).Single().Strength);
                remaining.Status.Strength++;
                await f.Game.ShowSetCard(remaining);
                Assert.Equal(2, updates.Count(x => x.Type == ServerOperationType.SetMyDeck));
            });
            var final = updates.Where(x => x.Type == ServerOperationType.SetMyDeck).ToList();
            Assert.Equal(3, final.Count);
            Assert.Equal(4, JsonConvert.DeserializeObject<List<CardStatus>>(final.Last().Json).Single().Strength);
        }

        [Fact]
        public async Task FailedDeckBatchRestoresImmediateUpdates()
        {
            var f = CreateEmptyDeckFixture();
            var card = f.AddCard(0, CardId.GeraltOfRivia, RowPosition.MyDeck);
            await f.SynchronizeClientsAsync();
            f.FirstPlayer.ReceivedSnapshots.Clear();
            await Assert.ThrowsAsync<System.InvalidOperationException>(() =>
                f.Game.BatchDeckStatusUpdates(0, async () =>
                {
                    await f.Game.ShowSetCard(card);
                    throw new System.InvalidOperationException();
                }));
            await f.Game.ShowSetCard(card);
            Assert.Equal(2, f.FirstPlayer.ReceivedSnapshots.Count(x => x.Type == ServerOperationType.SetMyDeck));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public async Task DrawAndMulliganRestoreRealHandIdentityForEitherSide(int owner)
        {
            var f = CreateEmptyDeckFixture();
            var drawn = f.AddCard(owner, CardId.GeraltOfRivia, RowPosition.MyDeck);
            drawn.Status.IsPremium = true;
            var replacement = f.AddCard(owner, CardId.Dandelion, RowPosition.MyDeck);
            await f.SynchronizeClientsAsync();
            var messages = new List<Operation<ServerOperationType>>();
            Record(f, messages);
            await f.Game.DrawCard(owner == 0 ? 1 : 0, owner == 1 ? 1 : 0);
            AssertHandUpdate(messages, owner, drawn.Status.CardId, true);
            var opponent = owner == 0 ? f.SecondPlayer : f.FirstPlayer;
            Assert.True(opponent.Data.GetCard(new CardLocation(RowPosition.EnemyHand, 0)).IsCardBack);
            messages.Clear();
            (owner == 0 ? f.FirstPlayer : f.SecondPlayer).MulliganChoices.Enqueue(0);
            await f.Game.MulliganCard(owner, 1);
            AssertHandUpdate(messages, owner, replacement.Status.CardId, false);
            Assert.True(opponent.Data.GetCard(new CardLocation(RowPosition.EnemyHand, 0)).IsCardBack);
            AssertDeck(messages, owner == 0 ? ServerOperationType.SetMyDeck : ServerOperationType.SetEnemyDeck,
                drawn.Status.CardId, true);
        }

        [Fact]
        public async Task HiddenCardStatusUpdateUsesSpectatorPerspectiveAndSkipsUnindexedZones()
        {
            var f = CreateEmptyDeckFixture();
            var card = f.AddCard(1, CardId.GeraltOfRivia, RowPosition.MyHand);
            await f.SynchronizeClientsAsync();
            var messages = new List<Operation<ServerOperationType>>();
            Record(f, messages);
            await f.Game.ShowSetCard(card);
            AssertHandUpdate(messages, 1, card.Status.CardId, false);
            messages.Clear();
            await f.Game.LogicCardMove(card, f.Game.PlayersDeck[1], 0);
            messages.Clear();
            await f.Game.ShowSetCard(card);
            Assert.DoesNotContain(messages, op => op.OperationType == ServerOperationType.SetCard);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public async Task SpectatorStatusDoesNotRevealConcealedCardsToPlayersOrChangeConceal(int owner)
        {
            var f = CreateEmptyDeckFixture();
            var card = f.AddCard(owner, CardId.GeraltOfRivia, RowPosition.MyRow1);
            card.Status.Conceal = true;
            await f.SynchronizeClientsAsync();
            var messages = new List<Operation<ServerOperationType>>();
            Record(f, messages);
            await f.Game.ShowSetCard(card);
            var actual = JsonConvert.DeserializeObject<CardStatus>(messages.Last().Arguments.Last());
            Assert.Equal(card.Status.CardId, actual.CardId);
            Assert.True(actual.Conceal);
            Assert.True(card.Status.Conceal);
            var opponent = owner == 0 ? f.SecondPlayer : f.FirstPlayer;
            Assert.True(opponent.Data.GetCard(new CardLocation(RowPosition.EnemyRow1, 0)).IsCardBack);
            var own = owner == 0 ? f.FirstPlayer : f.SecondPlayer;
            Assert.True(own.Data.GetCard(new CardLocation(RowPosition.MyRow1, 0)).IsCardBack);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public async Task ReturnAndCreateHandCardsReplaceForwardedHiddenPayloadForBothOwners(int owner)
        {
            var f = CreateEmptyDeckFixture();
            var card = f.AddCard(owner, CardId.GeraltOfRivia, RowPosition.MyRow1);
            card.Status.IsPremium = true;
            await f.SynchronizeClientsAsync();
            var messages = new List<Operation<ServerOperationType>>();
            Record(f, messages, forwardPlayer: true);
            var opponent = owner == 0 ? f.SecondPlayer : f.FirstPlayer;
            var privateMessages = new List<Operation<ServerOperationType>>();
            opponent.Receive += args =>
            {
                privateMessages.Add(JsonConvert.DeserializeObject<Operation<ServerOperationType>>(
                    JsonConvert.SerializeObject(args.Result)));
                return Task.CompletedTask;
            };
            await f.Game.ShowCardMove(new CardLocation(RowPosition.MyHand, 0), card);
            AssertHandUpdate(messages, owner, card.Status.CardId, true);
            Assert.True(messages.FindLastIndex(op => op.OperationType == ServerOperationType.CardMove)
                < messages.FindLastIndex(op => op.OperationType == ServerOperationType.SetCard));
            var forwarded = JsonConvert.DeserializeObject<MoveCardInfo>(messages.First(op => op.OperationType == ServerOperationType.CardMove).Arguments.First());
            Assert.Equal(owner == 1, forwarded.Card.IsCardBack);
            var privateMove = JsonConvert.DeserializeObject<MoveCardInfo>(privateMessages.Last(op => op.OperationType == ServerOperationType.CardMove).Arguments.First());
            Assert.True(privateMove.Card.IsCardBack);
            messages.Clear();
            var created = await f.Game.CreateCard(CardId.Dandelion, owner,
                new CardLocation(RowPosition.MyHand, 0), sendEvent: false, source: card);
            AssertHandUpdate(messages, owner, created.Status.CardId, true);
            Assert.True(messages.FindLastIndex(op => op.OperationType == ServerOperationType.CreateCard)
                < messages.FindLastIndex(op => op.OperationType == ServerOperationType.SetCard));
            Assert.True(opponent.Data.GetCard(new CardLocation(RowPosition.EnemyHand, 0)).IsCardBack);
        }

        private static void AssertDeck(List<Operation<ServerOperationType>> messages, ServerOperationType operation, string cardId, bool premium)
        {
            var cards = JsonConvert.DeserializeObject<List<CardStatus>>(messages.Last(op => op.OperationType == operation).Arguments.First());
            var card = Assert.Single(cards);
            Assert.Equal(cardId, card.CardId);
            Assert.Equal(premium, card.IsPremium == true);
        }

        private static void AssertHandUpdate(List<Operation<ServerOperationType>> messages, int owner, string cardId, bool premium)
        {
            var op = messages.Last(message => message.OperationType == ServerOperationType.SetCard);
            var location = JsonConvert.DeserializeObject<CardLocation>(op.Arguments.First());
            var card = JsonConvert.DeserializeObject<CardStatus>(op.Arguments.Last());
            Assert.Equal(owner == 0 ? RowPosition.MyHand : RowPosition.EnemyHand, location.RowPosition);
            Assert.Equal(0, location.CardIndex);
            Assert.Equal(cardId, card.CardId);
            Assert.False(card.IsCardBack);
            Assert.Equal(premium, card.IsPremium == true);
        }
    }
}
