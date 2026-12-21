using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cynthia.Card.AI;
using Cynthia.Card.AI.Neural;

namespace Cynthia.Card.Server
{
    public partial class GwentServerGame : IObservationGame
    {
        private readonly Func<Decision, Task<int>> _collectorChoose;
        private readonly int? _collectorFirstMover;
        private bool _decisionPending;

        public static GwentServerGame CreateCollector(DeckModel first, DeckModel second,
            GwentCardDataService cards, int seed, Func<Decision, Task<int>> choose,
            int? firstMover = null, AIPlayer ruleOpponent = null, int maxSteps = 300,
            CancellationToken cancellationToken = default)
        {
            if (first == null || !first.IsBasicDeck() ||
                (ruleOpponent == null && (second == null || !second.IsBasicDeck())))
                throw new ArgumentException("Collector model seats require standard DIY-AI decks.");
            if (ruleOpponent != null && ruleOpponent.Deck == null)
                throw new ArgumentException("The evaluation opponent must supply its own deck.", nameof(ruleOpponent));
            if (firstMover != null && firstMover != 0 && firstMover != 1)
                throw new ArgumentOutOfRangeException(nameof(firstMover));
            if (maxSteps < 1) throw new ArgumentOutOfRangeException(nameof(maxSteps));

            // A native evaluation opponent uses its real built-in deck and identity.
            Player opponent = ruleOpponent;
            opponent ??= new OfflineSeat { PlayerName = "B", Deck = second };
            return new GwentServerGame(
                new OfflineSeat { PlayerName = "A", Deck = first }, opponent,
                cards ?? throw new ArgumentNullException(nameof(cards)), null, false, null,
                seed, null, maxSteps, choose ?? throw new ArgumentNullException(nameof(choose)), firstMover)
            {
                _stop = cancellationToken
            };
        }

        private async Task<int> PickDecision(int seat, DecisionKind kind, DecisionOption[] options,
            int remaining = 1, DecisionOption[] selected = null, MenuSelectCardInfo menu = null,
            CardLocation source = null, PlaceSelectCardsInfo placeInfo = null, bool isBid = false,
            IReadOnlyList<GameCard> mulliganPool = null)
        {
            if (_decisionPending)
                throw new InvalidOperationException("A collector table already has a pending decision.");
            if (_collectorChoose != null && FoldHeadlessChoice(kind, options.Length)) return 0;

            var decision = new Decision
            {
                Seat = seat,
                Kind = kind,
                First = !isBid && CurrentRoundCount < RedCoin.Length && RedCoin[CurrentRoundCount] == seat,
                Remaining = remaining,
                Options = options,
                Selected = selected ?? Array.Empty<DecisionOption>(),
                Menu = menu,
                Source = source,
                IsBid = isBid,
                PlaceInfo = placeInfo,
                MulliganPool = mulliganPool?.Select(c => c.Status.CardId).ToArray() ?? Array.Empty<string>()
            };
            if (_collectorChoose == null)
            {
                var ai = (NeuralAIPlayer)Players[seat];
                return ai.Inference.Choose(decision, () => PublicEncoder.Encode(
                    PublicEncoder.View(this, decision, _aisOpponent), CurrentRoundCount, decision));
            }
            _decisionPending = true;
            try
            {
                int index = await _collectorChoose(decision).WaitAsync(_stop);
                _stop.ThrowIfCancellationRequested();
                return ValidateHeadlessChoice(kind, options.Length, index);
            }
            finally
            {
                _decisionPending = false;
            }
        }

        private Task<int> PickCollectorMulligan(int seat, int remaining, IReadOnlyList<GameCard> mulliganPool)
        {
            var options = Enumerable.Range(0, PlayersHandCard[seat].Count)
                .Select(index => DecisionOption.At(new CardLocation(RowPosition.MyHand, index)))
                .Append(DecisionOption.EndMulligan).ToArray();
            return PickDecision(seat, DecisionKind.Mulligan, options, remaining, mulliganPool: mulliganPool);
        }

        private async Task<RoundInfo> PickCollectorTurn(int seat)
        {
            int hand = PlayersHandCard[seat].Count;
            var options = Enumerable.Range(0, hand)
                .Select(index => DecisionOption.At(new CardLocation(RowPosition.MyHand, index))).ToList();
            if (IsPlayersLeader[seat])
                options.Add(DecisionOption.At(new CardLocation(RowPosition.MyLeader, 0)));
            options.Add(DecisionOption.Pass);
            int index = await PickDecision(seat, DecisionKind.Turn, options.ToArray());
            if (index == options.Count - 1) return new RoundInfo { IsPass = true };
            var card = index == hand ? PlayersLeader[seat][0] : PlayersHandCard[seat][index];
            return new RoundInfo
            {
                HandCardIndex = index == hand ? -1 : index,
                CardLocation = await PickCollectorLocation(seat, card)
            };
        }

        private async Task<CardLocation> PickCollectorLocation(int seat, GameCard card)
        {
            var use = card.CardInfo().CardUseInfo;
            if (use is CardUseInfo.MyPlace or CardUseInfo.EnemyPlace or CardUseInfo.AnyPlace)
                return new CardLocation(RowPosition.SpecialPlace, 0);
            var slots = HeadlessLocations(seat, use);
            if (slots.Count == 0) return new CardLocation(RowPosition.MyCemetery, 0);
            var options = slots.Select(slot => DecisionOption.Row(slot.RowPosition, slot.CardIndex)).ToArray();
            int index = await PickDecision(seat, DecisionKind.Row, options, source: GetCardLocation(seat, card));
            return slots[index];
        }

        private async Task<List<T>> PickCollectorMany<T>(int seat, DecisionKind kind, List<T> pool,
            int count, bool canStop, Func<T, DecisionOption> toOption, MenuSelectCardInfo menu = null,
            PlaceSelectCardsInfo placeInfo = null, bool isBid = false)
        {
            var result = new List<T>();
            var selected = new List<DecisionOption>();
            while (pool.Count > 0 && result.Count < count)
            {
                var options = pool.Select(toOption).ToList();
                if (canStop) options.Add(DecisionOption.Confirm);
                int index = await PickDecision(seat, kind, options.ToArray(), count - result.Count,
                    selected.ToArray(), menu, placeInfo?.SelectCard, placeInfo, isBid);
                if (index == pool.Count) break;
                result.Add(pool[index]);
                selected.Add(options[index]);
                pool.RemoveAt(index);
            }
            return result;
        }
    }
}
