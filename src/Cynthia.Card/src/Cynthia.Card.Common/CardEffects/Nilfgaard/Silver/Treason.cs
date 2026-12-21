using System.Linq;
using System.Threading.Tasks;
using Alsein.Extensions;

namespace Cynthia.Card
{
    [CardEffectId("33020")]//通敌
    public class Treason : CardEffect
    {//迫使同排2个敌军单位互相对决。
        public Treason(GameCard card) : base(card) { }
        public override async Task<int> CardUseEffect()
        {
            bool row1 = DuelTargetRows.HasPair(Game, AnotherPlayer, 0, Card.Status.CardId);
            bool row2 = DuelTargetRows.HasPair(Game, AnotherPlayer, 1, Card.Status.CardId);
            bool row3 = DuelTargetRows.HasPair(Game, AnotherPlayer, 2, Card.Status.CardId);

            if (!(row1 || row2 || row3))
            {
                return 0;
            }

            var first = (await Game.GetSelectPlaceCards(Card, filter: x => (
                (row1 && x.Status.CardRow == RowPosition.MyRow1) ||
                (row2 && x.Status.CardRow == RowPosition.MyRow2) ||
                (row3 && x.Status.CardRow == RowPosition.MyRow3)
            ), selectMode: SelectModeType.EnemyRow)).Single();

            var second = await Game.GetSelectPlaceCards(
                Card,
                filter: x => x.PlayerIndex == first.PlayerIndex &&
                             x.Status.CardRow == first.Status.CardRow &&
                             x != first);
            if (second.Count() == 0)
            {
                return 0;
            }
            await first.Effect.Duel(second.First(), Card);

            return 0;
        }
    }
}
