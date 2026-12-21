using Cynthia.Card;
using Cynthia.Card.AI.Neural;

// Policy 0 learns, policy 1 is a PFSP snapshot, policy 2 uses current weights with a restricted Pass mask.
internal sealed class GeneralizationWave
{
    private readonly DeckModel[] _seats;
    private readonly int[] _excluded;
    private readonly bool[] _pressure;
    private readonly bool[] _random;

    internal GeneralizationWave(Prototype[] prototypes, int n, int seed, Random rng, bool joint = false)
    {
        if (n % 8 != 0) throw new ArgumentException("Whole, seat-balanced cohorts required.");
        _seats = new DeckModel[2 * n];
        _random = new bool[_seats.Length];
        _excluded = Enumerable.Repeat(-1, n).ToArray();
        _pressure = new bool[n];
        var order = Enumerable.Range(0, n).ToArray();
        rng.Shuffle(order);
        if (joint && n != 1000) throw new ArgumentException("Expected 1000 joint games.");
        int normal = joint ? n*65/100 : n/2;
        int pressureStart = normal + n/4;
        for (int j = normal; j < n; ++j)
        {
            _excluded[order[j]] = j % 2;
            _pressure[order[j]] = j >= pressureStart;
        }
        // Balance random coverage separately among learner and excluded seats within each cohort.
        foreach (var group in Enumerable.Range(0, 2*n).GroupBy(i =>
                     (_excluded[i/2] < 0 ? 0 : _pressure[i/2] ? 2 : 1, _excluded[i/2] == i%2)))
        {
            int[] slots = group.ToArray();
            rng.Shuffle(slots);
            for (int j = 0; j < slots.Length/(joint ? 5 : 2); ++j) _random[slots[j]] = true;
        }
        int fresh = joint ? 2*n/5 : n;
        var generated = CoverageDecks.Generate(fresh, seed);
        var prototypeOrder = Enumerable.Range(0, prototypes.Length).ToArray();
        if (joint) rng.Shuffle(prototypeOrder);
        var fixedIds = Enumerable.Range(0, 2*n-fresh).Select(i => prototypeOrder[i % prototypes.Length]).ToArray();
        rng.Shuffle(fixedIds);
        int a = 0, b = 0;
        for (int i = 0; i < _seats.Length; ++i)
            _seats[i] = _random[i] ? generated[a++] : prototypes[fixedIds[b++]].Create();
        if (a != fresh || b != 2*n-fresh) throw new InvalidDataException("Unbalanced deck assignment.");
    }

    internal DeckModel Deck(int table, int seat) => _seats[2*table + seat];
    internal int Excluded(int table) => _excluded[table];
    internal bool Pressure(int table) => _pressure[table];
    internal int Policy(int table, int seat) => seat != _excluded[table] ? 0 : _pressure[table] ? 2 : 1;

    internal static bool BlockPass(int round, int won, int lost, bool enemyPassed, int lead, int hand) =>
        !enemyPassed && (round == 0 && lead < 35 ||
            round == 1 && won == 1 && lost == 0 && (lead < 45 || hand > 0));

    internal static int Restrict(PublicObservation obs, Decision decision, ClientGameData view, int round)
    {
        if (decision.Kind != DecisionKind.Turn || decision.Options.Length < 2 ||
            !BlockPass(round, view.MyWinCount, view.EnemyWinCount, view.IsEnemyPlayerPass,
                       view.MyPoint - view.EnemyPoint, view.MyHandCard.Count))
            return -1;
        for (int i = 0; i < obs.Choices; ++i)
        {
            if (decision.Options[obs.ToOption(i)].Kind != PointerKind.Pass) continue;
            obs.Actions[i * PublicObservation.ActionWidth + PublicObservation.ActionMask] = 0;
            return i;
        }
        throw new InvalidDataException("Turn missing Pass pointer.");
    }

    internal object Exposure(IReadOnlyList<string>[] played)
    {
        var counts = CoverageDecks.EligibleIds.ToDictionary(id => id, _ => new int[3]);
        for (int i = 0; i < _seats.Length; ++i)
        {
            var deck = _seats[i];
            foreach (var id in deck.Deck.Append(deck.Leader).Distinct())
            {
                var stats = counts[id];
                ++stats[0];
                if (_random[i]) ++stats[1];
                if (Policy(i/2, i%2) == 0) ++stats[2];
            }
        }
        // One hit per BO3 containing a real play event, even if a card was replayed or transformed.
        var appearances = counts.Keys.ToDictionary(id => id, _ => 0);
        foreach (var game in played)
            foreach (var id in game.Distinct())
                if (appearances.ContainsKey(id)) ++appearances[id];
        return new { appearances, randomSeats = _random.Count(x => x), randomLearners = _random.Where((x,i) =>
            x && Policy(i/2, i%2) == 0).Count(), counts };
    }
}
