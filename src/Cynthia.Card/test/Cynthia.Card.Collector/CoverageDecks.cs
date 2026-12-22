using Cynthia.Card;
using Cynthia.Card.AI.Neural;

internal static class CoverageDecks
{
    private static readonly Faction[] Factions = Enum.GetValues<Faction>()
        .Where(faction => faction is not (Faction.All or Faction.Neutral)).ToArray();

    internal static string[] EligibleIds { get; } = GwentMap.CardMap
        .Where(entry => DiyAiCardPool.IsUserDeckCard(entry.Key))
        .Where(entry => Factions.Contains(entry.Value.Faction) ||
            (entry.Value.Faction == Faction.Neutral && entry.Value.Group != Group.Leader))
        .Select(entry => entry.Key).OrderBy(id => id, StringComparer.Ordinal).ToArray();

    internal static DeckModel[] Generate(int count, int seed)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        var rules = DeckRuleset.Standard;
        var random = new Random(seed);
        var exposure = EligibleIds.ToDictionary(id => id, _ => 0, StringComparer.Ordinal);
        var pools = Factions.ToDictionary(faction => faction, faction => new
        {
            Leaders = Pool(faction, Group.Leader),
            Gold = Pool(faction, Group.Gold),
            Silver = Pool(faction, Group.Silver),
            Copper = Pool(faction, Group.Copper)
        });
        var factions = Factions.ToArray();
        var decks = new DeckModel[count];
        for (int index = 0; index < count; index++)
        {
            // Each complete five-deck block contains exactly one deck per faction.
            if (index % factions.Length == 0)
                Shuffle(factions, random);
            var pool = pools[factions[index % factions.Length]];
            int leastUsed = pool.Leaders.Min(id => exposure[id]);
            var availableLeaders = pool.Leaders.Where(id => exposure[id] == leastUsed).ToArray();
            string leader = availableLeaders[random.Next(availableLeaders.Length)];
            exposure[leader]++;

            var cards = new List<string>(rules.MinSize);
            Fill(cards, pool.Gold, rules.Gold, rules.GoldCopies, exposure, random);
            Fill(cards, pool.Silver, rules.Silver, rules.SilverCopies, exposure, random);
            Fill(cards, pool.Copper, rules.MinSize - rules.Gold - rules.Silver,
                rules.CopperCopies, exposure, random);
            Shuffle(cards, random);
            var identity = new byte[16];
            random.NextBytes(identity);

            var deck = new DeckModel
            {
                Id = new Guid(identity).ToString(),
                Name = FormattableString.Invariant($"Coverage{unchecked((uint)seed):X8}{index:D6}"),
                Leader = leader,
                Deck = cards
            };
            if (!DiyAiCardPool.IsUserDeckCard(deck.Leader) ||
                !deck.Deck.All(DiyAiCardPool.IsUserDeckCard) ||
                !rules.Accepts(deck) || !GwentDeck.IsBasicDeck(deck))
                throw new InvalidOperationException($"Invalid generated standard deck {deck.Name}.");
            decks[index] = deck;
        }
        return decks;
    }

    internal static void Interactions(DeckModel[] seats, int[] slots, Random rng)
    {
        // Stratify 60% of random decks, including all excluded seats.
        // Preserve the last copy of every identity.
        var counts = slots.SelectMany(i => seats[i].Deck).CountBy(id => id).ToDictionary();
        var spies = new[] { "23001", "33004", "43001", "53001", "63002" };
        var tech = new[] { "12002", "13034", "12036", "14007", "13029", "12025", "14013", "13040" };
        var rules = DeckRuleset.Standard;
        for (int j = 0; j < slots.Length*3/5; ++j)
        {
            var d = seats[slots[j]];
            var faction = GwentMap.CardMap[d.Leader].Faction;
            var keep = new HashSet<string>();
            void Include(string id)
            {
                keep.Add(id);
                if (d.Deck.Contains(id)) return;
                var choices = Enumerable.Range(0, d.Deck.Count).Where(k =>
                    !keep.Contains(d.Deck[k]) && counts[d.Deck[k]] > 1 &&
                    GwentMap.CardMap[d.Deck[k]].Group == GwentMap.CardMap[id].Group).ToArray();
                if (choices.Length == 0) return;
                int pos = choices[rng.Next(choices.Length)];
                --counts[d.Deck[pos]];
                d.Deck[pos] = id;
                counts[id] = counts.GetValueOrDefault(id)+1;
            }
            Include(tech[j%8]);
            if (j%3 == 0) Include(spies.Single(id => GwentMap.CardMap[id].Faction == faction));
            if (!rules.Accepts(d) || !GwentDeck.IsBasicDeck(d) ||
                !d.Deck.Append(d.Leader).All(DiyAiCardPool.IsUserDeckCard))
                throw new InvalidDataException("Invalid interaction exploration deck");
        }
        if (counts.Count + slots.Select(i => seats[i].Leader).Distinct().Count() != EligibleIds.Length)
            throw new InvalidDataException("Random coverage must retain every active identity.");
    }

    private static string[] Pool(Faction faction, Group group) => EligibleIds.Where(id =>
    {
        var card = GwentMap.CardMap[id];
        return card.Group == group && (card.Faction == faction ||
            (group != Group.Leader && card.Faction == Faction.Neutral));
    }).ToArray();

    private static void Fill(List<string> deck, string[] pool, int count, int maxCopies,
        Dictionary<string, int> exposure, Random random)
    {
        if (pool.Length * maxCopies < count)
            throw new InvalidOperationException("The active faction pool cannot fill the standard deck quota.");

        var copies = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            var available = pool.Where(id => copies.GetValueOrDefault(id) < maxCopies).ToArray();
            var unseen = available.Where(id => exposure[id] == 0).ToArray();
            string chosen;
            if (unseen.Length != 0)
                chosen = unseen[random.Next(unseen.Length)];
            else
            {
                // Share exposure across factions so neutral cards are also balanced.
                // Inverse frequency preserves stochastic choices, including repeated copper cards.
                double total = available.Sum(id => 1.0 / (1 + exposure[id]));
                double draw = random.NextDouble() * total;
                chosen = available[^1];
                foreach (string id in available)
                {
                    draw -= 1.0 / (1 + exposure[id]);
                    if (draw >= 0)
                        continue;
                    chosen = id;
                    break;
                }
            }
            deck.Add(chosen);
            copies[chosen] = copies.GetValueOrDefault(chosen) + 1;
            exposure[chosen]++;
        }
    }

    private static void Shuffle<T>(IList<T> items, Random random)
    {
        for (int i = items.Count - 1; i > 0; i--)
        {
            int j = random.Next(i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
    }
}
