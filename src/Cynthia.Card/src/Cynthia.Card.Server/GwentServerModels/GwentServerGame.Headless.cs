using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Cynthia.Card.Server
{
    public enum HeadlessChoice { Mulligan, Turn, Row, Place, Menu }

    public partial class GwentServerGame
    {
        // An offline table has no clients, viewers, clocks or live settlement callbacks.
        // The sampler sees only a seat, choice kind and legal count, never a game reference.
        private sealed class OfflineSeat : Player { }
        private readonly Func<int, HeadlessChoice, int, int> _choose;
        private readonly int _maxSteps;
        private int _operations;
        private CancellationToken _stop;
        private List<string> _plays;
        public IReadOnlyList<string> HeadlessPlays => _plays ?? (IReadOnlyList<string>)Array.Empty<string>();

        public bool HeadlessFastMode => _choose != null || _collectorChoose != null;
        public int HeadlessSteps { get; private set; }
        public int HeadlessForced { get; private set; }
        private List<string> _shortfalls;
        public IReadOnlyList<string> HeadlessShortfalls => _shortfalls ?? (IReadOnlyList<string>)Array.Empty<string>();
        void IGameExecutionOptions.RecordUnfulfilledEffect(string sourceId) =>
            (_shortfalls ??= new List<string>()).Add(sourceId);

        public static GwentServerGame CreateHeadless(DeckModel first, DeckModel second,
            GwentCardDataService cards, int seed, Func<int, HeadlessChoice, int, int> choose,
            int maxSteps = 300, CancellationToken cancellationToken = default)
        {
            if (!first.IsBasicDeck() || !second.IsBasicDeck())
                throw new ArgumentException("Headless tables require two standard DIY-AI decks.");
            if (maxSteps < 1) throw new ArgumentOutOfRangeException(nameof(maxSteps));
            return new GwentServerGame(
                new OfflineSeat { PlayerName = "A", Deck = first },
                new OfflineSeat { PlayerName = "B", Deck = second },
                cards ?? throw new ArgumentNullException(nameof(cards)), null, false, null,
                seed, choose ?? throw new ArgumentNullException(nameof(choose)), maxSteps)
            {
                _stop = cancellationToken
            };
        }

        private async Task<GameResult> PlayHeadless()
        {
            // Observe every fault, including any thrown after settlement began.
            _stop.ThrowIfCancellationRequested();
            await PlayGame();
            _stop.ThrowIfCancellationRequested();
            if (!_setGameEnd.Task.IsCompletedSuccessfully || await _setGameEnd.Task != -1)
                throw new InvalidOperationException("Missing natural BO3 settlement.");
            return TempGameResult;
        }

        private void ObserveHeadlessEvent(Event item)
        {
            CheckHeadlessBudget();
            // Keep the ID at the moment of play. HistoryList holds mutable cards and
            // includes summons, while some concealed plays never enter that list.
            if (item is BeforeUnitPlay unit) (_plays ??= new List<string>()).Add(unit.PlayedCard.Status.CardId);
            if (item is BeforeSpecialPlay special) (_plays ??= new List<string>()).Add(special.Target.Status.CardId);
        }

        private void CheckHeadlessBudget()
        {
            // An effect can keep dispatching events or queuing work without another input.
            _stop.ThrowIfCancellationRequested();
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
            if (++_operations > 60000)
                throw new InvalidOperationException("Headless operation limit exceeded.");
        }

        private int Pick(int seat, HeadlessChoice kind, int count)
        {
            if (FoldHeadlessChoice(kind, count)) return 0;
            return ValidateHeadlessChoice(kind, count, _choose(seat, kind, count));
        }

        private bool FoldHeadlessChoice<TKind>(TKind kind, int count)
        {
            _stop.ThrowIfCancellationRequested();
            if (++HeadlessSteps > _maxSteps)
                throw new InvalidOperationException($"Headless step limit {_maxSteps} exceeded at {kind}.");
            if (count == 1)
            {
                HeadlessForced++;
                return true;
            }
            if (count < 1) throw new InvalidOperationException($"Empty {kind} choice.");
            return false;
        }

        private static int ValidateHeadlessChoice<TKind>(TKind kind, int count, int index)
        {
            if ((uint)index >= (uint)count)
                throw new InvalidOperationException($"Illegal {kind} choice {index} of {count}.");
            return index;
        }

        private List<T> PickMany<T>(int seat, HeadlessChoice kind, List<T> pool, int count, bool canStop)
        {
            var result = new List<T>();
            while (pool.Count > 0 && result.Count < count)
            {
                int index = Pick(seat, kind, pool.Count + (canStop ? 1 : 0));
                if (index == pool.Count) break;
                result.Add(pool[index]);
                pool.RemoveAt(index);
            }
            return result;
        }

        private RoundInfo PickTurn(int seat)
        {
            int hand = PlayersHandCard[seat].Count;
            int pass = hand + (IsPlayersLeader[seat] ? 1 : 0);
            int index = Pick(seat, HeadlessChoice.Turn, pass + 1);
            if (index == pass) return new RoundInfo { IsPass = true };
            var card = index == hand ? PlayersLeader[seat][0] : PlayersHandCard[seat][index];
            return new RoundInfo
            {
                HandCardIndex = index == hand ? -1 : index,
                CardLocation = PickLocation(seat, card)
            };
        }

        // Same insertion positions and full-board fallback as AIPlayer.CardCanPlay.
        private CardLocation PickLocation(int seat, GameCard card)
        {
            var use = card.CardInfo().CardUseInfo;
            if (use is CardUseInfo.MyPlace or CardUseInfo.EnemyPlace or CardUseInfo.AnyPlace)
                return new CardLocation(RowPosition.SpecialPlace, 0);
            var slots = HeadlessLocations(seat, use);
            return slots.Count == 0 ? new CardLocation(RowPosition.MyCemetery, 0)
                : slots[Pick(seat, HeadlessChoice.Row, slots.Count)];
        }

        private List<CardLocation> HeadlessLocations(int seat, CardUseInfo use)
        {
            var slots = new List<CardLocation>();
            void AddSide(int side)
            {
                for (int i = 0; i < PlayersPlace[side].Length; ++i)
                {
                    int count = PlayersPlace[side][i].Count;
                    if (count >= RowMaxCount) continue;
                    var row = i.IndexToMyRow();
                    if (side != seat) row = row.Mirror();
                    for (int j = 0; j <= count; ++j) slots.Add(new CardLocation(row, j));
                }
            }
            if (use is CardUseInfo.MyRow or CardUseInfo.AnyRow) AddSide(seat);
            if (use is CardUseInfo.EnemyRow or CardUseInfo.AnyRow) AddSide(AnotherPlayer(seat));
            return slots;
        }
    }
}
