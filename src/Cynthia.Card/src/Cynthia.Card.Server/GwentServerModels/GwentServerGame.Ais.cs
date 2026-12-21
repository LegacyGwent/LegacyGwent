using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Cynthia.Card.AI.Neural;

namespace Cynthia.Card.Server
{
    public partial class GwentServerGame : IAisChoices
    {
        // Ais always seats the human first. Its opponent uses the existing option
        // builders, without enabling headless mode or a collector decision clock.
        private (int Remaining, IReadOnlyList<GameCard> Pool) _aisMulligan;
        private ClientGameData _aisOpponent;

        // Online PickDecision runs synchronously. Never wait on an IPC task or the
        // match executor from an AIPlayer protocol callback.
        private static T Answer<T>(Task<T> task) => task.IsCompleted
            ? task.GetAwaiter().GetResult()
            : throw new System.InvalidOperationException("Unexpected deferred AI response.");

        int IAisChoices.Mulligan()
        {
            int pick = Answer(PickCollectorMulligan(Player2Index, _aisMulligan.Remaining, _aisMulligan.Pool));
            return pick == PlayersHandCard[Player2Index].Count ? -1 : pick;
        }

        RoundInfo IAisChoices.Turn() => Answer(PickCollectorTurn(Player2Index));
        CardLocation IAisChoices.Play(CardLocation card) =>
            Answer(PickCollectorLocation(Player2Index, GetCard(Player2Index, card)));

        RowPosition IAisChoices.Row(CardLocation source, IList<RowPosition> rows) =>
            rows[Answer(PickDecision(Player2Index, DecisionKind.Row, rows.Select(r => DecisionOption.Row(r)).ToArray(), source: source))];

        IList<int> IAisChoices.Menu(MenuSelectCardInfo info) =>
            Answer(PickCollectorMany(Player2Index, DecisionKind.Menu, Enumerable.Range(0, info.SelectList.Count).ToList(),
                info.SelectCount, info.IsCanOver, DecisionOption.Menu, menu: info, isBid: info.Title == "请选择你认为后手价值的点数"));

        IList<CardLocation> IAisChoices.Place(PlaceSelectCardsInfo info) =>
            Answer(PickCollectorMany(Player2Index, DecisionKind.Place, info.CanSelect.CardsPartToLocation().ToList(),
                info.SelectCount, false, DecisionOption.At, placeInfo: info));
    }
}
