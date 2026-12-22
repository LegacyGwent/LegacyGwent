using Cynthia.Card;
using Cynthia.Card.AI.Neural;

// Policy 0 learns, policy 1 is a PFSP snapshot, policy 2 uses current weights with a restricted Pass mask.
internal sealed class GeneralizationWave
{
    private readonly DeckModel[] _seats;
    private readonly int[] _excluded;
    private readonly bool[] _pressure;
    private readonly bool[] _random;

    private readonly bool[] _history;
    private readonly int[] _strength;
    private readonly int[] _bid;

    internal GeneralizationWave(Prototype[] prototypes, int n, int seed, Random rng, bool joint = false,
        Prototype[]? history = null, bool refined = false)
    {
        if (n % 8 != 0) throw new ArgumentException("Whole, seat-balanced cohorts required.");
        _seats = new DeckModel[2 * n];
        _random = new bool[_seats.Length];
        _history = new bool[_seats.Length];
        _strength = new int[n];
        _bid = new int[n];
        bool overnight = history != null;
        if (refined && !overnight) throw new ArgumentException("Refinement requires a history archive.");
        if (overnight && (!joint || history!.Length == 0))
            throw new ArgumentException("History requires a joint wave and an audited archive.");
        _excluded = Enumerable.Repeat(-1, n).ToArray();
        _pressure = new bool[n];
        var order = Enumerable.Range(0, n).ToArray();
        rng.Shuffle(order);
        if (joint && n != 1000) throw new ArgumentException("Expected 1000 joint games.");
        int normal = overnight ? 600 : joint ? n*65/100 : n/2;
        int pressureStart = normal + (overnight ? 300 : n/4);
        for (int j = normal; j < n; ++j)
        {
            _excluded[order[j]] = j % 2;
            _pressure[order[j]] = j >= pressureStart;
            if (j >= pressureStart)
                _strength[order[j]] = !overnight || j >= pressureStart + 66 ? 3 : j < pressureStart + 32 ? 1 : 2;
        }
        if (overnight)
        {
            // Override only excluded seats. Each 3..9 valuation occurs 50 times.
            int[] bids = Enumerable.Range(0, 350).Select(i => 3+i%7).ToArray();
            rng.Shuffle(bids);
            for (int i = 0; i < bids.Length; ++i)
                _bid[order[normal + 50 + i]] = bids[i];
        }
        // Balance random coverage separately among learner and excluded seats within each cohort.
        foreach (var group in Enumerable.Range(0, 2*n).GroupBy(i =>
                     (_excluded[i/2] < 0 ? 0 : _pressure[i/2] ? 2 : 1, _excluded[i/2] == i%2)))
        {
            int[] slots = group.ToArray();
            rng.Shuffle(slots);
            int k = overnight ? slots.Length*(refined ? 20 : 15)/100 : slots.Length/(joint ? 5 : 2);
            int h = overnight ? slots.Length*(refined ? 25 : 15)/100 : 0;
            for (int j = 0; j < k; ++j) _random[slots[j]] = true;
            for (int j = k; j < k+h; ++j) _history[slots[j]] = true;
        }
        int fresh = _random.Count(x => x);
        int archived = _history.Count(x => x);
        var oldIds = Array.Empty<int>();
        if (history != null)
        {
            var indices = Enumerable.Range(0, history.Length).ToArray();
            rng.Shuffle(indices);
            oldIds = Enumerable.Range(0, archived).Select(i => indices[i % indices.Length]).ToArray();
            rng.Shuffle(oldIds);
        }
        var generated = CoverageDecks.Generate(fresh, seed);
        var prototypeOrder = Enumerable.Range(0, prototypes.Length).ToArray();
        if (joint) rng.Shuffle(prototypeOrder);
        var fixedIds = Enumerable.Range(0, 2*n-fresh-archived).Select(i => prototypeOrder[i % prototypes.Length]).ToArray();
        rng.Shuffle(fixedIds);
        int a = 0, b = 0, c = 0;
        for (int i = 0; i < _seats.Length; ++i)
            _seats[i] = _random[i] ? generated[a++] : _history[i] ? history![oldIds[c++]].Create()
                : prototypes[fixedIds[b++]].Create();
        if (overnight)
        {
            // Keep the complete frequency-balanced random draw, then stratify a
            // subset by interaction family. Only random seats may be edited.
            int[] slots = Enumerable.Range(0, _seats.Length).Where(i => _random[i])
                .OrderBy(i => Policy(i/2, i%2) == 0).ThenBy(i => rng.Next()).ToArray();
            CoverageDecks.Interactions(_seats, slots, rng);
        }
        if (a != fresh || b != fixedIds.Length || c != archived)
            throw new InvalidDataException("Unbalanced deck assignment.");
    }

    internal DeckModel Deck(int table, int seat) => _seats[2*table + seat];
    internal int Excluded(int table) => _excluded[table];
    internal bool Pressure(int table) => _pressure[table];
    internal int Policy(int table, int seat) => seat != _excluded[table] ? 0 : _pressure[table] ? 2 : 1;

    internal int Bid(int table, int seat) => seat >= 0 && Excluded(table) == seat ? _bid[table] : 0;
    internal int Strength(int table) => _strength[table];

    internal static bool BlockPass(int round, int won, int lost, bool enemyPassed, int lead, int hand,
        int strength = 3)
    {
        if (enemyPassed || strength == 0) return false;
        var (r1, r2) = strength switch
        {
            1 => (0, 45), // normal R1, deep R2 after winning R1
            2 => (22, 28),
            3 => (35, 45),
            _ => throw new ArgumentOutOfRangeException(nameof(strength))
        };
        return round == 0 && strength != 1 && lead < r1 ||
            round == 1 && won == 1 && lost == 0 && (lead < r2 || strength != 2 && hand > 0);
    }

    internal static int Restrict(PublicObservation obs, Decision decision, ClientGameData view, int round, int strength = 3)
    {
        if (decision.Kind != DecisionKind.Turn || decision.Options.Length < 2 ||
            !BlockPass(round, view.MyWinCount, view.EnemyWinCount, view.IsEnemyPlayerPass,
                       view.MyPoint - view.EnemyPoint, view.MyHandCard.Count, strength))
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
        return new { appearances, historySeats = _history.Count(x => x),
            historyLearners = _history.Where((x,i) => x && Policy(i/2, i%2) == 0).Count(), randomSeats = _random.Count(x => x), randomLearners = _random.Where((x,i) =>
            x && Policy(i/2, i%2) == 0).Count(), counts };
    }
}
