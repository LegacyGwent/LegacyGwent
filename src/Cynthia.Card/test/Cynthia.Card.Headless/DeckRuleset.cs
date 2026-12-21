using Cynthia.Card;

// Stress fixtures only. Sample the active map by dictionary key, never by art ID.
internal sealed record DeckRuleset(string Id, int MinSize, int MaxSize, int Gold, int Silver,
    int GoldCopies, int SilverCopies, int CopperCopies, bool CrossFaction)
{
    public static readonly DeckRuleset Standard = new("standard", 25, 40, 4, 6, 1, 1, 3, false);
    public static readonly string[] Active = GwentMap.CardMap.Keys
        .Where(DiyAiCardPool.IsUserDeckCard).Order(StringComparer.Ordinal).ToArray();
    private static readonly Faction[] Factions = Active.Select(k => GwentMap.CardMap[k])
        .Where(c => c.Group == Group.Leader).Select(c => c.Faction).Distinct().Order().ToArray();

    public DeckModel Sample(Random rng)
    {
        var faction = Factions[rng.Next(Factions.Length)];
        var deck = new DeckModel { Name = faction.ToString() };
        string[] Pool(Group group, int copies) => Active.Where(k =>
        {
            var card = GwentMap.CardMap[k];
            return card.Group == group && (card.Faction == faction ||
                (group != Group.Leader && (CrossFaction || card.Faction == Faction.Neutral)));
        }).SelectMany(k => Enumerable.Repeat(k, copies)).ToArray();

        var leaders = Pool(Group.Leader, 1);
        deck.Leader = leaders[rng.Next(leaders.Length)];
        int size = rng.Next(MinSize, MaxSize + 1);
        void Take(Group group, int count, int copies)
        {
            var cards = Pool(group, copies);
            rng.Shuffle(cards);
            deck.Deck.AddRange(cards.Take(count));
        }
        Take(Group.Gold, Gold, GoldCopies);
        Take(Group.Silver, Silver, SilverCopies);
        Take(Group.Copper, size - Gold - Silver, CopperCopies);
        if (deck.Deck.Count != size || !deck.IsBasicDeck())
            throw new InvalidOperationException($"Invalid {Id} fixture for {faction}.");
        return deck;
    }
}
