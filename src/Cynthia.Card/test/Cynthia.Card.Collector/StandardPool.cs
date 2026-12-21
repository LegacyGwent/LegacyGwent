using System.Text.Json;
using Cynthia.Card;
using Cynthia.Card.AI.Neural;

internal sealed record Prototype(string Name, string Faction, string Leader, string Style, string[] Deck)
{
    public DeckModel Create() => new() { Name = Name, Leader = Leader, Deck = Deck.ToList(), Id = Name };
}

internal sealed record StandardPool(string Ruleset, Prototype[] Decks)
{
    public static StandardPool Read(string file, bool fixedPool = true)
    {
        var pool = JsonSerializer.Deserialize<StandardPool>(File.ReadAllText(file), JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("Empty pool.");
        var rules = DeckRuleset.Standard;
        int n = pool.Decks.Length;
        if (pool.Ruleset != rules.Id || n == 0 || pool.Decks.Select(p => p.Name).Distinct().Count() != n ||
            pool.Decks.Select(p => p.Leader + "/" + string.Join(",", p.Deck.Order())).Distinct().Count() != n ||
            (fixedPool && (n != 30 || pool.Decks.GroupBy(p => p.Faction).Any(g => g.Count() != 6))))
            throw new InvalidDataException("Invalid standard pool composition.");
        foreach (var proto in pool.Decks)
        {
            var deck = proto.Create();
            if (string.IsNullOrWhiteSpace(proto.Style) || string.IsNullOrWhiteSpace(proto.Name) ||
                !deck.Deck.Append(deck.Leader).All(DiyAiCardPool.IsUserDeckCard) ||
                deck.Deck.Count(id => GwentMap.CardMap[id].Group == Group.Gold) != rules.Gold ||
                deck.Deck.Count(id => GwentMap.CardMap[id].Group == Group.Silver) != rules.Silver ||
                !rules.Accepts(deck) || !deck.IsBasicDeck() || GwentMap.CardMap[deck.Leader].Faction.ToString() != proto.Faction)
                throw new InvalidDataException($"Rejected prototype {proto.Name}.");
        }
        return pool;
    }
}
