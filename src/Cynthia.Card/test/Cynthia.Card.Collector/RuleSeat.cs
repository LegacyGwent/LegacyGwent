using Cynthia.Card;
using Cynthia.Card.AI;
using Cynthia.Card.AI.Neural;

// Translate the native AI's client operations into the collector's legal actions.
// The AI sees the same public view as the model, and retains its own strategy state.
internal sealed class RuleSeat
{
    public AIPlayer Player { get; }
    public string Name { get; }
    public int Fallbacks => _fallbackReasons.Count;
    public IReadOnlyList<string> FallbackReasons => _fallbackReasons;

    private CardLocation? _dragSource;
    private CardLocation? _dragDestination;
    private readonly Queue<DecisionOption> _pendingSelection = new();
    private readonly List<string> _fallbackReasons = new();

    private readonly Random _random;

#if ARENA_HOLDOUT
    private int _previousExchange = -1;
    private int _remaining;

    public RuleSeat(AIPlayer player, string name, int seed)
    {
        Player = player;
        Name = name;
        _random = new Random(seed);
    }
#endif

    public RuleSeat(int index, int seed)
    {
        _random = new Random(unchecked(seed ^ 0x521B7903));
        (AIPlayer Player, string Name) native = index switch
        {
            0 => (new SoldierTrainAI(), "ai1"),
            1 => (new MillAI(), "ai2"),
            2 => (new AuberonKingAI(), "ai3"),
            3 => (new IronFalconAI(), "ai4"),
            4 => (new ReaverHunterAI(), "ai5"),
            5 => (new GeraltNovaAI(), "GeraltNovaAI"),
            _ => throw new ArgumentOutOfRangeException(nameof(index))
        };
        Player = native.Player;
        Name = native.Name;
    }

    public int Choose(ClientGameData view, Decision d)
    {
#if ARENA_HOLDOUT
        if (d.Kind != DecisionKind.Mulligan) _previousExchange = -1;
        return ChooseNative(view, d);
#elif SEEDED_RULES
        return SeededShuffle.Choose(_random, () => ChooseNative(view, d));
#else
        throw new InvalidOperationException("Blind matches require the isolated SeededRules.targets build.");
#endif
    }

    private int ChooseNative(ClientGameData view, Decision d)
    {
        Player.Data = view;
        if (d.Options.Length == 0)
            throw new ArgumentException("The rule AI needs at least one legal action.", nameof(d));
        if (d.Kind != DecisionKind.Row)
        {
            _dragSource = null;
            _dragDestination = null;
        }
        if (d.Kind is not (DecisionKind.Menu or DecisionKind.Place))
            _pendingSelection.Clear();

        try
        {
            return d.Kind switch
            {
                DecisionKind.Mulligan => ChooseMulligan(d),
                DecisionKind.Turn => ChooseTurn(d),
                DecisionKind.Row => ChooseRow(d),
                DecisionKind.Menu or DecisionKind.Place => ChooseMany(d),
                _ => throw new NotSupportedException($"Unknown rule decision {d.Kind}.")
            };
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException
            or IndexOutOfRangeException or KeyNotFoundException)
        {
            // Native code can fail when a legal target is unavailable to its client
            // view (e.g. an unidentified card to place). Never fetch hidden state.
            return Fallback(d, $"{error.GetType().Name}: {error.Message}");
        }
    }

    private static T Read<T>(UserOperationType expected, Action<Action<Operation<UserOperationType>>> request)
    {
        Operation<UserOperationType>? answer = null;
        int responses = 0;
        request(op =>
        {
            answer = op;
            responses++;
        });
        if (responses != 1 || answer == null || answer.OperationType != expected)
            throw new InvalidOperationException($"Expected one native {expected} response.");
        return answer.Arguments.Single().ToType<T>();
    }

    private static bool SameLocation(CardLocation? a, CardLocation? b) =>
        a != null && b != null && a.RowPosition == b.RowPosition && a.CardIndex == b.CardIndex;

    private static int Find(Decision d, DecisionOption desired) =>
        Array.FindIndex(d.Options, option => option.Kind == desired.Kind &&
            (option.Kind switch
            {
                PointerKind.Card or PointerKind.Row => SameLocation(option.Location, desired.Location),
                PointerKind.Menu => option.Index == desired.Index,
                _ => true
            }));

    private static string Describe(DecisionOption option) =>
        option.Kind switch
        {
            PointerKind.Card or PointerKind.Row => $"{option.Kind} {option.Location?.RowPosition}[{option.Location?.CardIndex}]",
            PointerKind.Menu => $"Menu[{option.Index}]",
            _ => option.Kind.ToString()
        };

    private static int Require(Decision d, DecisionOption desired)
    {
        int index = Find(d, desired);
        if (index < 0)
            throw new InvalidOperationException($"Native selection {Describe(desired)} was not in the legal actions.");
        return index;
    }

    private int ChooseMulligan(Decision d)
    {
#if ARENA_HOLDOUT
        // Headless does not publish transport events. Reconstruct them from the
        // current public hand before consulting the strategy's local exchange state.
        if (_previousExchange < 0 || d.Remaining != _remaining - 1)
            Player.MulliganStart(Player.Data.MyHandCard.ToList(), d.Remaining);
        else
            Player.MulliganData(_previousExchange, Player.Data.MyHandCard[_previousExchange]);
#endif
        int handIndex = Read<int>(UserOperationType.MulliganInfo, Player.GetMulliganInfo);
#if ARENA_HOLDOUT
        _remaining = d.Remaining;
        _previousExchange = handIndex;
#endif
        return Require(d, handIndex == -1 ? DecisionOption.EndMulligan :
            DecisionOption.At(new CardLocation(RowPosition.MyHand, handIndex)));
    }

    private int ChooseTurn(Decision d)
    {
        RoundInfo turn = Read<RoundInfo>(UserOperationType.RoundOperate, Player.GetPlayerDrag);
        if (turn.IsPass) return Require(d, DecisionOption.Pass);
        var source = turn.HandCardIndex == -1 ? new CardLocation(RowPosition.MyLeader, 0) :
            new CardLocation(RowPosition.MyHand, turn.HandCardIndex);
        int index = Require(d, DecisionOption.At(source));
        var use = Player.Data.GetCard(source).CardId.CardInfo().CardUseInfo;
        if (Player.CardCanPlay(use).Count() > 1)
        {
            // A native turn responds with both card and destination. The collector
            // separates those actions, so retain the exact original placement.
            _dragSource = source;
            _dragDestination = turn.CardLocation;
        }
        return index;
    }

    private int ChooseRow(Decision d)
    {
        var dragSource = _dragSource;
        var dragDestination = _dragDestination;
        _dragSource = null;
        _dragDestination = null;

        if (d.Options[0].Index < 0)
        {
            var rows = d.Options.Select(o => o.Location.RowPosition).ToList();
            RowPosition row = Read<RowPosition>(UserOperationType.SelectRowInfo,
                send => Player.SelectRow(d.Source, rows, send));
            return Require(d, DecisionOption.Row(row));
        }

        // Some initial placements are forced by the collector and never ask for
        // a row. An unrelated later placement must use the native PlayCard method.
        if (SameLocation(d.Source, dragSource))
        {
            if (dragDestination == null) return Fallback(d, "Native drag supplied no destination.");
            var desired = DecisionOption.Row(dragDestination.RowPosition, dragDestination.CardIndex);
            int index = Find(d, desired);
            return index >= 0 ? index : Fallback(d, $"Native drag destination {Describe(desired)} was not legal.",
                dragDestination.RowPosition);
        }
        CardLocation location = Read<CardLocation>(UserOperationType.PlayCardInfo,
            send => Player.PlayCard(d.Source, send));
        if (location == null) throw new InvalidOperationException("Native PlayCard returned no location.");
        return Require(d, DecisionOption.Row(location.RowPosition, location.CardIndex));
    }

    private int ChooseMany(Decision d)
    {
        if (d.Selected.Length == 0)
        {
            // The native response is one ordered list. Keep its original indices
            // or absolute row locations as the collector removes chosen options.
            _pendingSelection.Clear();
            if (d.Kind == DecisionKind.Menu)
            {
                var picked = Read<IList<int>>(UserOperationType.SelectMenuCardsInfo,
                    send => Player.SelectMenuCards(d.Menu, send));
                foreach (int originalIndex in picked)
                    _pendingSelection.Enqueue(DecisionOption.Menu(originalIndex));
            }
            else
            {
                var picked = Read<IList<CardLocation>>(UserOperationType.SelectPlaceCardsInfo,
                    send => Player.SelectPlaceCards(d.PlaceInfo, send));
                foreach (var location in picked)
                    _pendingSelection.Enqueue(DecisionOption.At(location));
            }
        }
        if (_pendingSelection.TryDequeue(out var next))
            return Require(d, next);
        // A native answer may stop before SelectCount. Confirm only when offered.
        return Require(d, DecisionOption.Confirm);
    }

    private int Fallback(Decision d, string reason, RowPosition? preferredRow = null)
    {
#if ARENA_HOLDOUT
        throw new InvalidDataException($"External strategy sent an invalid action: {d.Kind}: {reason}");
#else
        _fallbackReasons.Add($"{d.Kind} (remaining {d.Remaining}): {reason}");
        if (d.IsBid)
        {
            // All six native AIs normally choose the card named "1".
            // Paired evaluation fixes this same negotiated bid for both seats.
            int index = Array.FindIndex(d.Options, option => option.Kind == PointerKind.Menu &&
                d.Menu.SelectList[option.Index].Name == "1");
            if (index < 0) throw new InvalidOperationException("Opening bid 1 is unavailable.");
            return index;
        }
        if (d.Kind == DecisionKind.Mulligan)
            return Require(d, DecisionOption.EndMulligan);

        // Native random play and target selection choose actual cards/slots.
        // Keep the requested row when possible; don't introduce a new strategic
        // pass or early confirmation just because an operation was invalid.
        var choices = Enumerable.Range(0, d.Options.Length)
            .Where(i => d.Options[i].Kind is not (PointerKind.Pass or PointerKind.Confirm)).ToArray();
        if (choices.Length == 0) return 0;
        if ((d.Kind is DecisionKind.Menu or DecisionKind.Place) && _pendingSelection.Count > 0)
        {
            // Preserve the remaining valid native selections if one requested
            // target was invalid, and spend the substitute on an unreserved one.
            var reserved = _pendingSelection.Select(option => Find(d, option)).ToHashSet();
            var unreserved = choices.Where(i => !reserved.Contains(i)).ToArray();
            if (unreserved.Length > 0) choices = unreserved;
            else
            {
                while (_pendingSelection.TryDequeue(out var next))
                {
                    int index = Find(d, next);
                    if (index >= 0) return index;
                }
            }
        }
        if (preferredRow.HasValue)
        {
            var sameRow = choices.Where(i => d.Options[i].Location.RowPosition == preferredRow.Value).ToArray();
            if (sameRow.Length > 0) choices = sameRow;
        }
        return choices[_random.Next(choices.Length)];
#endif
    }
}
