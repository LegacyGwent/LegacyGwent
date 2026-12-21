using Cynthia.Card;
using Cynthia.Card.AI.Neural;

// Stress fixtures only. Training loads only the fixed StandardPool.
internal static class StressDecks
{
    public static readonly string[] Active = GwentMap.CardMap.Keys
        .Where(DiyAiCardPool.IsUserDeckCard).Order(StringComparer.Ordinal).ToArray();
    private static readonly Faction[] Factions = Active.Select(k => GwentMap.CardMap[k])
        .Where(c => c.Group == Group.Leader).Select(c => c.Faction).Distinct().Order().ToArray();

    public static DeckModel Sample(this DeckRuleset rules, Random rng)
    {
        var faction = Factions[rng.Next(Factions.Length)];
        var deck = new DeckModel { Name = faction.ToString() };
        string[] Pool(Group group, int copies) => Active.Where(k =>
        {
            var card = GwentMap.CardMap[k];
            return card.Group == group && (card.Faction == faction ||
                (group != Group.Leader && (rules.CrossFaction || card.Faction == Faction.Neutral)));
        }).SelectMany(k => Enumerable.Repeat(k, copies)).ToArray();

        var leaders = Pool(Group.Leader, 1);
        deck.Leader = leaders[rng.Next(leaders.Length)];
        int size = rng.Next(rules.MinSize, rules.MaxSize + 1);
        void Take(Group group, int count, int copies)
        {
            var cards = Pool(group, copies);
            rng.Shuffle(cards);
            deck.Deck.AddRange(cards.Take(count));
        }
        Take(Group.Gold, rules.Gold, rules.GoldCopies);
        Take(Group.Silver, rules.Silver, rules.SilverCopies);
        Take(Group.Copper, size - rules.Gold - rules.Silver, rules.CopperCopies);
        if (deck.Deck.Count != size || !deck.IsBasicDeck())
            throw new InvalidOperationException($"Invalid {rules.Id} fixture for {faction}.");
        return deck;
    }
}
