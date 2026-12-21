using System.Text.Json;
using Cynthia.Card;
using Cynthia.Card.AI.Neural;

internal sealed record Prototype(string Name, string Faction, string Leader, string Style, string[] Deck)
{
    public DeckModel Create() => new() { Name = Name, Leader = Leader, Deck = Deck.ToList(), Id = Name };
}

internal sealed record StandardPool(string Ruleset, Prototype[] Decks)
{
    public static StandardPool Read(string file)
    {
        var pool = JsonSerializer.Deserialize<StandardPool>(File.ReadAllText(file), JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("Empty pool.");
        var rules = DeckRuleset.Standard;
        if (pool.Ruleset != rules.Id || pool.Decks.Length != 30 ||
            pool.Decks.Select(p => p.Name).Distinct().Count() != 30 ||
            pool.Decks.GroupBy(p => p.Faction).Any(g => g.Count() != 6) ||
            pool.Decks.Select(p => p.Leader + "/" + string.Join(",", p.Deck.Order())).Distinct().Count() != 30)
            throw new InvalidDataException("Expected 5 x 6 distinct standard decks.");
        foreach (var proto in pool.Decks)
        {
            var deck = proto.Create();
            if (string.IsNullOrWhiteSpace(proto.Style) || string.IsNullOrWhiteSpace(proto.Name) ||
                !deck.Deck.Append(deck.Leader).All(DiyAiCardPool.IsUserDeckCard) ||
                !rules.Accepts(deck) || !deck.IsBasicDeck() || GwentMap.CardMap[deck.Leader].Faction.ToString() != proto.Faction)
                throw new InvalidDataException($"Rejected prototype {proto.Name}.");
        }
        return pool;
    }
}
