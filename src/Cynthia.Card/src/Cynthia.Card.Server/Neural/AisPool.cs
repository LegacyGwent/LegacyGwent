using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cynthia.Card.AI.Neural;

namespace Cynthia.Card.Server
{
    public sealed record AisDeck(string PoolVersion, string AiId, string DisplayName, string EnglishName,
        string Faction, int Rank, double Elo, string Leader, string Style, IReadOnlyList<string> Deck)
    {
        public DeckModel Create() => new() { Id = AiId, Name = DisplayName, Leader = Leader, Deck = Deck.ToList() };
    }

    public sealed class AisPool
    {
        private sealed record Manifest(string PoolVersion, string Ruleset, string CheckpointSha256,
            string ModelSha256, AisDeck[] Decks);

        public string PoolVersion { get; }
        public IReadOnlyList<AisDeck> Decks { get; }
        internal string CheckpointSha256 { get; }
        internal string ModelSha256 { get; }
        internal static string Asset(string file) => Path.Combine(AppContext.BaseDirectory, "Neural", file);

        public AisPool() : this(File.ReadAllText(Asset("ai-deck-pool.json"))) { }

        internal AisPool(string json)
        {
            var pool = JsonSerializer.Deserialize<Manifest>(json, JsonSerializerOptions.Web);
            var rules = DeckRuleset.Standard;
            if (pool?.Ruleset != rules.Id || !Regex.IsMatch(pool.PoolVersion, @"^v[1-9][0-9]*\z") ||
                pool.Decks == null || pool.Decks.Length < 100 || pool.Decks.Length > 150 ||
                pool.Decks.Select(d => d.DisplayName).Distinct().Count() != pool.Decks.Length ||
                pool.Decks.Select(d => d.AiId).Distinct().Count() != pool.Decks.Length ||
                pool.Decks.Select(d => d.Leader + "/" + string.Join(",", d.Deck.Order())).Distinct().Count() != pool.Decks.Length)
                throw new InvalidDataException("Invalid versioned AI pool.");
            var factions = new Dictionary<string, (string Code, string Prefix, int Count)> {
                ["Monsters"] = ("mo", "怪兽", 21), ["Nilfgaard"] = ("ng", "帝国", 20),
                ["NorthernRealms"] = ("nr", "北方", 21), ["ScoiaTael"] = ("st", "松鼠", 21),
                ["Skellige"] = ("sk", "群岛", 22)
            };
            foreach (var (faction, spec) in factions)
            {
                var group = pool.Decks.Where(d => d.Faction == faction).ToArray();
                if (group.Length is < 20 or > 30 || (pool.PoolVersion == "v1" && group.Length != spec.Count))
                    throw new InvalidDataException("Incorrect faction count.");
                for (int i = 0; i < group.Length; ++i)
                {
                    var d = group[i];
                    var deck = d.Create();
                    if (d.PoolVersion != pool.PoolVersion || d.Rank != i+1 ||
                        d.AiId != $"{pool.PoolVersion}-{spec.Code}-{i+1:00}" ||
                        d.DisplayName != spec.Prefix + Number(i+1) + "号" + pool.PoolVersion ||
                        string.IsNullOrWhiteSpace(d.Style) || string.IsNullOrWhiteSpace(d.EnglishName) ||
                        !double.IsFinite(d.Elo) || (i > 0 && d.Elo > group[i-1].Elo) ||
                        !deck.Deck.Append(deck.Leader).All(DiyAiCardPool.IsUserDeckCard) ||
                        GwentMap.CardMap[deck.Leader].Faction.ToString() != faction ||
                        deck.Deck.Count(k => GwentMap.CardMap[k].Group == Group.Gold) != rules.Gold ||
                        deck.Deck.Count(k => GwentMap.CardMap[k].Group == Group.Silver) != rules.Silver ||
                        !rules.Accepts(deck) || !deck.IsBasicDeck())
                        throw new InvalidDataException($"Invalid AI entry {d.AiId}.");
                }
            }
            if (pool.Decks.Any(d => !factions.ContainsKey(d.Faction)))
                throw new InvalidDataException("Unknown AI faction.");
            PoolVersion = pool.PoolVersion;
            CheckpointSha256 = pool.CheckpointSha256;
            ModelSha256 = pool.ModelSha256;
            Decks = Array.AsReadOnly(pool.Decks.Select(d => d with { Deck = Array.AsReadOnly(d.Deck.ToArray()) }).ToArray());
        }

        private static string Number(int rank)
        {
            const string digits = "零一二三四五六七八九";
            string prefix = rank < 10 ? "" : rank < 20 ? "十" : digits[rank / 10] + "十";
            return rank % 10 == 0 ? prefix : prefix + digits[rank % 10];
        }

        public AisDeck Draw() => Decks[Random.Shared.Next(Decks.Count)];
    }
}
