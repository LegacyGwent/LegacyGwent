#if ARENA_HOLDOUT
using System.Security.Cryptography;
using System.Text.Json;
using Cynthia.Card;
using Cynthia.Card.AI.Neural;

// This type exists only in the examination executable, which refuses training.
internal sealed record ArenaFixture(int Rank, Prototype Deck, Strategy Strategy)
{
    internal static ArenaFixture[] Load(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != "5816BB3FFFDDFE0032305168EA91BD4699E5B3E5C5C72D9C5F3EFBCA0C864234")
            throw new InvalidDataException("Unexpected arena snapshot.");
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        if (!root.GetProperty("read_only_holdout").GetBoolean() || !root.GetProperty("forbid_training").GetBoolean())
            throw new InvalidDataException("Expected a sealed holdout.");
        var entries = root.GetProperty("entries").EnumerateArray().Select(e =>
        {
            var strategy = e.GetProperty("strategy").Deserialize<Strategy>(JsonSerializerOptions.Web)!;
            strategy.Validate();
            // Match the arena worker's card expansion order, including repeated copies.
            var cards = e.GetProperty("cards").EnumerateArray().SelectMany(c =>
                Enumerable.Repeat(c.GetProperty("id").GetString()!, c.GetProperty("count").GetInt32())).ToArray();
            var deck = new Prototype(e.GetProperty("name").GetString()!, e.GetProperty("faction").GetString()!,
                e.GetProperty("leader_id").GetString()!, "external", cards);
            var model = deck.Create();
            if (cards.Length != 25 || !cards.Append(deck.Leader).All(DiyAiCardPool.IsUserDeckCard) ||
                !DeckRuleset.Standard.Accepts(model) || !model.IsBasicDeck() ||
                GwentMap.CardMap[deck.Leader].Faction.ToString() != deck.Faction)
                throw new InvalidDataException($"Invalid external deck {deck.Name}.");
            return new ArenaFixture(e.GetProperty("overall_rank").GetInt32(), deck, strategy);
        }).OrderBy(e => e.Rank).ToArray();
        if (!entries.Select(e => e.Rank).SequenceEqual(Enumerable.Range(1, 50)) ||
            entries.GroupBy(e => e.Deck.Faction).Any(g => g.Count() != 10))
            throw new InvalidDataException("Incomplete arena fixture.");
        return entries;
    }

    internal RuleSeat Create(int seed) =>
        new(BoardPlayer.Create(Deck.Create(), Deck.Name, Strategy, new List<object>()), Deck.Name, seed);
}
#endif
