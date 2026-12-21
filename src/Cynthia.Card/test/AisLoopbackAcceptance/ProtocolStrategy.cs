using Cynthia.Card;
using Cynthia.Card.AI;
using Cynthia.Card.AI.Neural;

// Translate actual game prompts to the same public-information greedy baseline used
// in training. The AI base consumes the server's normal incremental board updates.
internal sealed class ProtocolStrategy(string mode, int seed) : RandomAutoAIPlayer
{
    private readonly StandardBaseline _baseline = new(mode == "random" ? "random" : "greedy", seed);
    private int _remainingMulligans;
    private bool? _first;

    public override void SetDeckAndName() { }
    public override void SetCoinInfo(bool myTurn) => _first ??= myTurn;
    public override void BigRoundShowPoint(BigRoundInfomation data) => _first = null;
    public override void MulliganStart(IList<CardStatus> cards, int total)
    {
        Data.MyHandCard = cards.ToList();
        _remainingMulligans = total;
    }
    public override void MulliganData(int index, CardStatus card)
    {
        Data.MyHandCard[index] = card;
        _remainingMulligans--;
    }

    // The response methods are synchronous. Capture exactly one answer and await its
    // delivery by the hub client instead of using the AI's in-process duplex tube.
    public Operation<UserOperationType>? Answer(Operation<ServerOperationType> request)
    {
        var args = request.Arguments.ToArray();
        Operation<UserOperationType>? answer = null;
        int responses = 0;
        void Send(Operation<UserOperationType> operation) { answer = operation; responses++; }
        var expected = request.OperationType switch
        {
            ServerOperationType.GetMulliganInfo => UserOperationType.MulliganInfo,
            ServerOperationType.GetDragOrPass => UserOperationType.RoundOperate,
            ServerOperationType.SelectMenuCards => UserOperationType.SelectMenuCardsInfo,
            ServerOperationType.SelectPlaceCards => UserOperationType.SelectPlaceCardsInfo,
            ServerOperationType.SelectRow => UserOperationType.SelectRowInfo,
            ServerOperationType.PlayCard => UserOperationType.PlayCardInfo,
            _ => UserOperationType.None
        };
        switch (request.OperationType)
        {
            case ServerOperationType.GetMulliganInfo: GetMulliganInfo(Send); break;
            case ServerOperationType.GetDragOrPass: GetPlayerDrag(Send); break;
            case ServerOperationType.SelectMenuCards: SelectMenuCards(args[0].ToType<MenuSelectCardInfo>(), Send); break;
            case ServerOperationType.SelectPlaceCards: SelectPlaceCards(args[0].ToType<PlaceSelectCardsInfo>(), Send); break;
            case ServerOperationType.SelectRow: SelectRow(args[0].ToType<CardLocation>(), args[1].ToType<IList<RowPosition>>(), Send); break;
            case ServerOperationType.PlayCard: PlayCard(args[0].ToType<CardLocation>(), Send); break;
            default: return null;
        }
        if (responses != 1 || answer?.OperationType != expected)
            throw new InvalidOperationException($"Expected exactly one {expected} answer.");
        return answer;
    }

    private DecisionOption Choose(Decision decision)
    {
        decision.First = _first ?? false;
        return decision.Options[_baseline.Choose(Data, decision)];
    }

    public override void GetMulliganInfo(Action<Operation<UserOperationType>> send)
    {
        var option = mode == "pass" || mode == "surrender" ? DecisionOption.EndMulligan : Choose(new Decision
        {
            Kind = DecisionKind.Mulligan,
            Remaining = _remainingMulligans,
            Options = Enumerable.Range(0, Data.MyHandCard.Count)
                .Select(i => DecisionOption.At(new CardLocation(RowPosition.MyHand, i)))
                .Append(DecisionOption.EndMulligan).ToArray()
        });
        send(Operation.Create(UserOperationType.MulliganInfo, option.Location?.CardIndex ?? -1));
    }

    public override void GetPlayerDrag(Action<Operation<UserOperationType>> send)
    {
        var options = Enumerable.Range(0, Data.MyHandCard.Count)
            .Select(i => DecisionOption.At(new CardLocation(RowPosition.MyHand, i))).ToList();
        if (Data.IsMyLeader) options.Add(DecisionOption.At(new CardLocation(RowPosition.MyLeader, 0)));
        options.Add(DecisionOption.Pass);
        var choice = mode == "pass" || (mode == "tie" && Data.IsEnemyPlayerPass && Data.MyPoint == Data.EnemyPoint)
            ? DecisionOption.Pass : Choose(new Decision { Kind = DecisionKind.Turn, Options = options.ToArray() });
        // If a passed opponent leads, try a visible unit with exactly the point deficit
        // before using the normal greedy choice. Its actual effect may change the score.
        if (mode == "tie" && Data.IsEnemyPlayerPass && Data.MyPoint < Data.EnemyPoint)
        {
            var matching = options.Where(o => o.Kind == PointerKind.Card).FirstOrDefault(o =>
            {
                var card = Data.GetCard(o.Location);
                return card.CardId.CardInfo().CardUseInfo == CardUseInfo.MyRow &&
                       card.Strength + card.HealthStatus == Data.EnemyPoint - Data.MyPoint;
            });
            if (matching != null) choice = matching;
        }
        if (choice.Kind == PointerKind.Pass)
        {
            send(Operation.Create(UserOperationType.RoundOperate, GetPassPlay()));
            return;
        }
        var location = choice.Location;
        var placement = Placement(location);
        bool leader = location.RowPosition == RowPosition.MyLeader;
        if (leader) Data.IsMyLeader = false;
        send(Operation.Create(UserOperationType.RoundOperate, new RoundInfo
        {
            IsPass = false,
            HandCardIndex = leader ? -1 : location.CardIndex,
            CardLocation = placement
        }));
    }

    private CardLocation Placement(CardLocation source)
    {
        var use = Data.GetCard(source).CardId.CardInfo().CardUseInfo;
        var options = CardCanPlay(use).Select(l => DecisionOption.Row(l.RowPosition, l.CardIndex)).ToArray();
        return options.Length == 0 ? new CardLocation(RowPosition.MyCemetery, 0) : Choose(new Decision
        {
            Kind = DecisionKind.Row, Source = source, Options = options
        }).Location;
    }

    public override void PlayCard(CardLocation location, Action<Operation<UserOperationType>> send) =>
        send(Operation.Create(UserOperationType.PlayCardInfo, Placement(location)));

    public override void SelectRow(CardLocation card, IList<RowPosition> rows, Action<Operation<UserOperationType>> send)
    {
        var choice = Choose(new Decision { Kind = DecisionKind.Row, Source = card, Options = rows.Select(r => DecisionOption.Row(r)).ToArray() });
        send(Operation.Create(UserOperationType.SelectRowInfo, choice.Location.RowPosition));
    }

    public override void SelectMenuCards(MenuSelectCardInfo info, Action<Operation<UserOperationType>> send)
    {
        if (info.Title == "请选择你认为后手价值的点数")
        {
            // The built-in rule clients bid one point. Use the same opening convention.
            int bid = info.SelectList.ToList().FindIndex(c => c.Name == "1");
            if (bid < 0) throw new InvalidOperationException("Opening bid 1 is unavailable.");
            send(Operation.Create(UserOperationType.SelectMenuCardsInfo, new List<int> { bid }));
            return;
        }
        var pool = Enumerable.Range(0, info.SelectList.Count).Select(DecisionOption.Menu).ToList();
        var selected = PickMany(new Decision { Kind = DecisionKind.Menu, Menu = info }, pool, info.SelectCount, info.IsCanOver);
        send(Operation.Create(UserOperationType.SelectMenuCardsInfo, selected.Select(o => o.Index).ToList()));
    }

    public override void SelectPlaceCards(PlaceSelectCardsInfo info, Action<Operation<UserOperationType>> send)
    {
        var pool = info.CanSelect.CardsPartToLocation().Select(DecisionOption.At).ToList();
        var selected = PickMany(new Decision { Kind = DecisionKind.Place, Source = info.SelectCard, PlaceInfo = info }, pool, info.SelectCount, false);
        send(Operation.Create(UserOperationType.SelectPlaceCardsInfo, selected.Select(o => o.Location).ToList()));
    }

    private List<DecisionOption> PickMany(Decision decision, List<DecisionOption> pool, int count, bool canStop)
    {
        var chosen = new List<DecisionOption>();
        while (pool.Count > 0 && chosen.Count < count)
        {
            decision.Remaining = count - chosen.Count;
            decision.Selected = chosen.ToArray();
            decision.Options = (canStop ? pool.Append(DecisionOption.Confirm) : pool).ToArray();
            var next = Choose(decision);
            if (next.Kind == PointerKind.Confirm) break;
            chosen.Add(next);
            pool.Remove(next);
        }
        return chosen;
    }
}
