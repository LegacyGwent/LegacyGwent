using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Cynthia.Card.Gameplay.Tests
{
    public class AmnestyTests
    {
        [Theory]
        [InlineData(false, CardId.DimunPirate, false)]
        [InlineData(true, CardId.DimunPirate, false)]
        [InlineData(false, CardId.Roach, true)]
        [InlineData(true, CardId.Roach, true)]
        public async Task ReturnsUnitAtOnePowerToItsControllerAndTogglesLock(
            bool swapSeats, string cardId, bool locked)
        {
            var f = new HeadlessGameFixture();
            var game = f.Game;
            int caster = swapSeats ? game.Player2Index : game.Player1Index;
            int opponent = game.AnotherPlayer(caster);
            var spell = f.AddCard(caster, CardId.Amnesty, RowPosition.MyHand);
            var target = f.AddCard(opponent, cardId, RowPosition.MyRow1);
            target.Status.IsLock = locked;
            int beforeCaster = game.PlayersHandCard[caster].Count;
            int beforeOpponent = game.PlayersHandCard[opponent].Count;

            await Cast(f, spell);

            // Both players' hand cards have the same normalized MyHand row.
            Assert.Equal(opponent, target.PlayerIndex);
            Assert.Contains(target, game.PlayersHandCard[opponent]);
            Assert.DoesNotContain(target, game.PlayersHandCard[caster]);
            Assert.DoesNotContain(target, game.PlayersPlace[opponent].SelectMany(row => row));
            Assert.Equal(beforeCaster - 1, game.PlayersHandCard[caster].Count);
            Assert.Equal(beforeOpponent + 1, game.PlayersHandCard[opponent].Count);
            Assert.Equal(1, target.CardPoint());
            Assert.Equal(!locked, target.Status.IsLock);
        }

        [Fact]
        public async Task CannotReturnSpyingGoldOrFriendlyUnits()
        {
            var f = new HeadlessGameFixture();
            var game = f.Game;
            int caster = game.Player1Index, opponent = game.Player2Index;
            var spell = f.AddCard(caster, CardId.Amnesty, RowPosition.MyHand);
            var spy = f.AddCard(opponent, CardId.DimunPirate, RowPosition.MyRow1);
            spy.Status.IsSpying = true;
            var gold = f.AddCard(opponent, CardId.Ciri, RowPosition.MyRow1);
            var friendly = f.AddCard(caster, CardId.Roach, RowPosition.MyRow1);

            await Cast(f, spell);

            Assert.Contains(spy, game.PlayersPlace[opponent][0]);
            Assert.Contains(gold, game.PlayersPlace[opponent][0]);
            Assert.Contains(friendly, game.PlayersPlace[caster][0]);
            Assert.All(new[] { spy, gold, friendly }, unit => Assert.False(unit.Status.IsLock));
        }

        private static async Task Cast(HeadlessGameFixture f, GameCard spell)
        {
            var game = f.Game;
            int caster = spell.PlayerIndex;
            await f.SynchronizeClientsAsync();
            await game.RoundPlayCard(caster, new RoundInfo
            {
                HandCardIndex = game.PlayersHandCard[caster].IndexOf(spell),
                CardLocation = new CardLocation(RowPosition.SpecialPlace, 0)
            });
            Assert.Contains(spell, game.PlayersCemetery[caster]);
        }
    }
}
