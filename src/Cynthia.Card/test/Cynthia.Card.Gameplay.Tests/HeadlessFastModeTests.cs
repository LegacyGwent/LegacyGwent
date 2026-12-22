using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cynthia.Card.Server;
using Xunit;

namespace Cynthia.Card.Gameplay.Tests
{
    public class HeadlessFastModeTests
    {
        private static readonly GwentCardDataService Cards = new GwentCardDataService();

        private static GwentServerGame Table(Func<int, HeadlessChoice, int, int> choose = null,
            int maxSteps = 300, CancellationToken stop = default) =>
            GwentServerGame.CreateHeadless(GwentDeck.CreateBasicDeck(0), GwentDeck.CreateBasicDeck(0),
                Cards, 311, choose ?? ((_, _, _) => 0), maxSteps, stop);

        private static GameCard Add(GwentServerGame game, string id, RowPosition row, int seat = 0)
        {
            var card = new GameCard(game, seat, new CardStatus(id, game.PlayersFaction[seat], row), id);
            game.RowToList(seat, row).Add(card);
            return card;
        }

        [Fact]
        public async Task HeadlessMassBuffAndBanishDoNotSendOrQueueZoneViews()
        {
            var game = Table();
            game.PlayersLeader[0].Clear();
            game.PlayersDeck[0].Clear();
            Add(game, CardId.KingFoltest, RowPosition.MyLeader);
            var buffed = Add(game, CardId.GeraltOfRivia, RowPosition.MyDeck);
            var eaten = Add(game, CardId.VicovaroMedic, RowPosition.MyCemetery);
            var eater = Add(game, CardId.Mourntart, RowPosition.MyHand);
            await game.RoundPlayCard(0, new RoundInfo
            {
                HandCardIndex = -1, CardLocation = new CardLocation(RowPosition.MyRow1, 0)
            });
            await game.RoundPlayCard(0, new RoundInfo
            {
                HandCardIndex = 0, CardLocation = new CardLocation(RowPosition.MyRow1, 1)
            });
            Assert.Equal(1, buffed.Status.HealthStatus);
            Assert.Equal(2, eater.Status.HealthStatus);
            Assert.Equal(RowPosition.Banish, eaten.Status.CardRow);
            Assert.Empty(game.PlayersCemetery[0]);
            Assert.All(game.PlayerToResendToViewerInfo, buffer => Assert.Empty(buffer));
            Assert.Equal(0, game.HeadlessSteps);
        }

        [Fact]
        public async Task OptInKeepsDefaultTransportAndRequiresStandardDecks()
        {
            var live = new HeadlessGameFixture();
            Assert.False(live.Game.HeadlessFastMode);
            await live.SynchronizeClientsAsync();
            Assert.Contains(live.FirstPlayer.ReceivedSnapshots, x => x.Type == ServerOperationType.SetAllInfo);
            var invalid = GwentDeck.CreateBasicDeck(0);
            invalid.Deck[0] = "70014";
            Assert.Throws<ArgumentException>(() => GwentServerGame.CreateHeadless(
                invalid, GwentDeck.CreateBasicDeck(0), Cards, 1, (_, _, _) => 0));
            var fast = Table();
            Assert.True(fast.HeadlessFastMode);
            await fast.SetAllInfo();
            await fast.ClientDelay(60000);
            var hand = await fast.PlayerDrawCard(0, 2);
            Assert.Equal(2, hand.Count);
            Assert.Equal(23, fast.PlayersDeck[0].Count);
            Assert.Equal(2, fast.PlayersHandCard[0].Count);
            Assert.All(fast.PlayerToResendToViewerInfo, buffer => Assert.Empty(buffer));
        }

        [Theory]
        [InlineData("52012", false)]
        [InlineData("52012", true)]
        [InlineData("33020", false)]
        [InlineData("33020", true)]
        public async Task TwoVisibleEnemiesDoNotGuaranteeTwoDuelTargets(string sourceId, bool bothImmune)
        {
            var game = Table();
            var source = Add(game, sourceId, RowPosition.MyHand);
            var a = Add(game, "54012", RowPosition.MyRow1, 1);
            var b = Add(game, "54012", RowPosition.MyRow1, 1);
            a.Status.IsImmue = bothImmune;
            b.Status.IsImmue = true;
            if (sourceId == "52012") await source.Effect.CardPlayEffect(false, false);
            else await source.Effect.CardUseEffect();
            Assert.Equal(new[] { sourceId }, game.HeadlessShortfalls);
            Assert.Equal(0, game.HeadlessSteps);
            Add(game, "54012", RowPosition.MyRow2, 1);
            Add(game, "54012", RowPosition.MyRow2, 1);
            Assert.True(DuelTargetRows.HasPair(game, 1, 1, sourceId));
        }

        [Fact]
        public async Task ForcedChoicesAreFoldedAndMultiSelectionDoesNotRepeat()
        {
            int calls = 0;
            var game = Table((seat, kind, count) =>
            {
                Assert.Equal(0, seat);
                Assert.Equal(HeadlessChoice.Menu, kind);
                Assert.True(count > 1);
                ++calls;
                return count - 1;
            });
            var cards = game.PlayersDeck[0].Take(3).Select(c => c.Status).ToList();
            Assert.Equal(new[] { 2, 1, 0 }, await game.GetSelectMenuCards(0, cards, 3));
            Assert.Empty(await game.GetSelectMenuCards(0, cards, 2, isCanOver: true));
            Assert.Equal(3, calls);
            Assert.Equal(4, game.HeadlessSteps);
            Assert.Equal(1, game.HeadlessForced);
        }

        [Fact]
        public async Task IllegalActionsStepLimitAndCancellationFailTheMatch()
        {
            var invalid = Table((_, _, count) => count);
            await Assert.ThrowsAsync<InvalidOperationException>(() => invalid.Play());
            Assert.False(invalid.IsFinished);
            var limited = Table(maxSteps: 1);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => limited.Play());
            Assert.Contains("step limit", error.Message);
            Assert.False(limited.IsFinished);
            var stopped = Table(stop: new CancellationToken(true));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopped.Play());
            Assert.False(stopped.IsFinished);
        }

        [Fact]
        public async Task SameSeedSettlesIdenticallyAcrossConcurrentTables()
        {
            GwentServerGame Create()
            {
                var rng = new Random(151);
                return Table((_, _, n) => rng.Next(n));
            }
            var a = Create();
            var b = Create();
            var results = await Task.WhenAll(a.Play(), b.Play()).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(a.IsFinished && b.IsFinished);
            Assert.InRange(results[0].ValidCount, 2, 3);
            Assert.Equal(2, Math.Max(results[0].RedWinCount, results[0].BlueWinCount));
            Assert.False(results[0].isSurrender);
            Assert.Equal(results[0].RedScore, results[1].RedScore);
            Assert.Equal(results[0].BlueScore, results[1].BlueScore);
            Assert.Equal(a.HeadlessPlays.ToArray(), b.HeadlessPlays.ToArray());
            Assert.False(a.OperactionList.IsRunning);
            Assert.All(a.PlayersStay, zone => Assert.Empty(zone));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task AlbastraOnlyArmorsCreatedWingsAndStillAppliesFrost(int free)
        {
            var game = Table();
            for (int i = 0; i < game.RowMaxCount - free - 1; i++)
                Add(game, "54012", RowPosition.MyRow2);
            var dragon = Add(game, "70180", RowPosition.MyHand);
            await dragon.Effect.Play(new CardLocation(RowPosition.MyRow2, 0));
            var wings = game.PlayersPlace[0][1].Where(c => c.Status.CardId is "70181" or "70182").ToList();
            Assert.Equal(free, wings.Count);
            Assert.All(wings, wing => Assert.Equal(3, wing.Status.Armor));
            Assert.Equal(2 - free, game.HeadlessShortfalls.Count);
            Assert.Equal(RowStatus.BitingFrost, game.GameRowEffect[1][1].RowStatus);
            Assert.Equal(2, dragon.Status.Countdown);
        }

        [Fact]
        public async Task RefusedResurrectionCannotSpendAnOuterPendingCard()
        {
            var game = Table();
            var outer = Add(game, "54012", RowPosition.MyStay);
            var immune = Add(game, "70014", RowPosition.MyCemetery);
            var renew = Add(game, "12035", RowPosition.MyHand);
            await renew.Effect.CardUse();
            Assert.Same(outer, Assert.Single(game.PlayersStay[0]));
            Assert.Contains(immune, game.PlayersCemetery[0]);
            Assert.Equal("12035", Assert.Single(game.HeadlessShortfalls));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public async Task FeignDeathPlaysOnlyTheSurvivingSoldierAfterQueuedDamage(int first)
        {
            var game = Table((_, kind, n) => kind == HeadlessChoice.Menu && n == 3 ? first : 0);
            var outer = Add(game, "54012", RowPosition.MyStay);
            var killed = Add(game, "54021", RowPosition.MyCemetery);
            var survivor = Add(game, "54012", RowPosition.MyCemetery);
            var spell = Add(game, "70054", RowPosition.MyHand);
            await spell.Effect.CardUse();
            Assert.Contains(killed, game.PlayersCemetery[0]);
            Assert.True(survivor.Status.CardRow.IsOnPlace());
            Assert.Same(outer, Assert.Single(game.PlayersStay[0]));
            Assert.Equal("70054", Assert.Single(game.HeadlessShortfalls));
        }

        [Fact]
        public async Task EnemyCemeteryResurrectionUsesTheActingSideAndLeavesOuterCardsAlone()
        {
            var game = Table();
            var outer = Add(game, "54012", RowPosition.MyStay);
            var target = Add(game, "54021", RowPosition.MyCemetery, 1);
            var medic = Add(game, "34030", RowPosition.MyHand);
            await medic.Effect.Play(new CardLocation(RowPosition.MyRow1, 0));
            Assert.Equal(0, target.PlayerIndex);
            Assert.True(target.Status.CardRow.IsOnPlace());
            Assert.Same(outer, Assert.Single(game.PlayersStay[0]));
            Assert.Empty(game.PlayersStay[1]);
            Assert.Empty(game.HeadlessShortfalls);
        }

        [Fact]
        public async Task SpyPlacementExcludesFullEnemyRowsAndFallsBackOnlyWhenAllAreFull()
        {
            var game = Table();
            var spy = Add(game, "33004", RowPosition.MyHand);
            for (int i = 0; i < game.RowMaxCount; i++)
                Add(game, "54012", RowPosition.MyRow1, 1);
            Assert.Equal(RowPosition.EnemyRow2, (await game.GetPlayCard(spy)).RowPosition);
            for (int i = 0; i < game.RowMaxCount; i++)
            {
                Add(game, "54012", RowPosition.MyRow2, 1);
                Add(game, "54012", RowPosition.MyRow3, 1);
            }
            Assert.Equal(RowPosition.MyCemetery, (await game.GetPlayCard(spy)).RowPosition);
            Assert.Equal(1, game.HeadlessSteps);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task MandatorySpyDrawAfterMillRespectsAvailableCards(int cards)
        {
            var game = Table();
            var spy = Add(game, "43001", RowPosition.MyRow1, 1);
            game.PlayersDeck[0].Clear();
            for (int i = 0; i < cards; ++i) Add(game, "54012", RowPosition.MyDeck);
            await spy.Effect.CardPlayEffect(true, false);
            Assert.Equal(Math.Min(1, cards), game.PlayersHandCard[0].Count);
            Assert.Equal(Math.Max(0, cards - 1), game.PlayersDeck[0].Count);
            Assert.Equal(cards == 1 ? 1 : 0, game.HeadlessForced);
            Assert.Equal(cards == 0 ? new[] { "43001" } : Array.Empty<string>(), game.HeadlessShortfalls);
        }

        [Fact]
        public async Task FullBoardSuppressesSpawnButStillSpendsCountdown()
        {
            var game = Table();
            var beast = Add(game, "24010", RowPosition.MyRow1);
            beast.Status.Countdown = 2;
            for (int row = 0; row < 3; row++)
                while (game.PlayersPlace[0][row].Count < game.RowMaxCount)
                    Add(game, "54012", (RowPosition)row);
            await game.SendEvent(new TriggerCountdown(beast));
            Assert.Equal(1, beast.Status.Countdown);
            Assert.Equal("24010", Assert.Single(game.HeadlessShortfalls));
            Assert.All(game.PlayersPlace[0], row => Assert.Equal(game.RowMaxCount, row.Count));
            game.PlayersPlace[0][2].RemoveAt(0);
            await game.SendEvent(new TriggerCountdown(beast));
            Assert.Equal(0, beast.Status.Countdown);
            Assert.Equal(CardId.ArachasHatchling, game.PlayersPlace[0][2].Last().Status.CardId);
            Assert.Single(game.HeadlessShortfalls);
        }

        [Fact]
        public async Task FailedRandomPlacementCannotMoveOrUnlockAnOffboardUnit()
        {
            var game = Table();
            var summon = game.PlayersDeck[0][0];
            var dead = Add(game, "54012", RowPosition.MyCemetery);
            dead.Status.IsLock = true;
            Assert.False(SimulationPlacement.NoSpace(game, 0, "source"));
            for (int row = 0; row < 3; row++)
                while (game.PlayersPlace[0][row].Count < game.RowMaxCount)
                    Add(game, "54012", (RowPosition)row);
            await summon.Effect.Summon(game.GetRandomCanPlayLocation(0), summon);
            await dead.Effect.Resurrect(game.GetRandomCanPlayLocation(0), dead);
            Assert.Contains(dead, game.PlayersCemetery[0]);
            Assert.Contains(summon, game.PlayersDeck[0]);
            Assert.True(dead.Status.IsLock);
            Assert.Equal(2, game.HeadlessShortfalls.Count);
        }

        [Fact]
        public async Task ImperialGolemDoesNotShareLastRevealAcrossTables()
        {
            var a = Table();
            var b = Table();
            var first = Add(a, "34025", RowPosition.MyDeck);
            var second = Add(a, "34025", RowPosition.MyDeck);
            var other = Add(b, "34025", RowPosition.MyDeck);
            var reveal = new AfterCardReveal(Add(a, "54012", RowPosition.MyHand, 1), a.PlayersLeader[0][0]);
            await first.Effects.RaiseEvent(reveal);
            await other.Effects.RaiseEvent(new AfterCardReveal(
                Add(b, "54012", RowPosition.MyHand, 1), b.PlayersLeader[0][0]));
            await second.Effects.RaiseEvent(reveal);
            Assert.True(first.Status.CardRow.IsOnPlace());
            Assert.True(other.Status.CardRow.IsOnPlace());
            Assert.Contains(second, a.PlayersDeck[0]);
        }

        [Fact]
        public async Task GameStartResolvesMagicLampWithoutPlayingIt()
        {
            var game = Table();
            var lamp = Add(game, CardId.MagicLamp, RowPosition.MyDeck);
            await game.SendEvent(new OnGameStart());
            Assert.Contains(lamp, game.PlayersCemetery[0]);
            Assert.Equal(3, game.PlayersDeck[0].Count(c => c.Status.CardId == CardId.TheLastWish));
            Assert.DoesNotContain(CardId.MagicLamp, game.HeadlessPlays);
        }
    }
}
