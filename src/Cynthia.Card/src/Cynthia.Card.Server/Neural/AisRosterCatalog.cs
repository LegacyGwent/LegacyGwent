using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Cynthia.Card.Server
{
    // Public board identity, independent of a playable deck or inference model.
    public sealed record AisRosterEntry(string PoolVersion, string AiId, string DisplayName, string EnglishName,
        string Faction, int Rank, double Elo, string Leader, string Style)
    {
        internal static AisRosterEntry FromDeck(AisDeck deck) => new(deck.PoolVersion, deck.AiId,
            deck.DisplayName, deck.EnglishName, deck.Faction, deck.Rank, deck.Elo, deck.Leader, deck.Style);
    }

    public sealed class AisRosterCatalog
    {
        private sealed record Manifest(string PoolVersion, AisRosterEntry[] Decks);

        private readonly Dictionary<string, IReadOnlyList<AisRosterEntry>> _entriesByVersion = new(StringComparer.Ordinal);

        public string CurrentVersion { get; }
        public IReadOnlyList<string> Versions { get; }

        public AisRosterCatalog(AisPool pool) : this(pool, Directory.EnumerateFiles(AisPool.Asset("history"), "*.json")
            .Select(path => (Path.GetFileNameWithoutExtension(path), File.ReadAllText(path)))) { }

        internal AisRosterCatalog(AisPool pool, IEnumerable<(string Version, string Json)> historicalRosters)
        {
            CurrentVersion = pool.PoolVersion;
            _entriesByVersion.Add(CurrentVersion, Array.AsReadOnly(pool.Decks.Select(AisRosterEntry.FromDeck).ToArray()));

            var options = new JsonSerializerOptions(JsonSerializerOptions.Web)
            {
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
            };
            foreach (var (version, json) in historicalRosters)
            {
                var archive = JsonSerializer.Deserialize<Manifest>(json, options);
                if (!Regex.IsMatch(version, @"^v[1-9][0-9]*\z") || archive?.PoolVersion != version ||
                    version.Length > CurrentVersion.Length ||
                    (version.Length == CurrentVersion.Length && string.CompareOrdinal(version, CurrentVersion) >= 0) ||
                    _entriesByVersion.ContainsKey(version) || archive.Decks == null || archive.Decks.Length == 0 ||
                    archive.Decks.Any(entry =>
                        entry == null || entry.PoolVersion != version ||
                        string.IsNullOrWhiteSpace(entry.AiId) || !entry.AiId.StartsWith(version + "-", StringComparison.Ordinal) ||
                        string.IsNullOrWhiteSpace(entry.DisplayName) || string.IsNullOrWhiteSpace(entry.EnglishName) ||
                        string.IsNullOrWhiteSpace(entry.Faction) || entry.Rank < 1 || !double.IsFinite(entry.Elo) ||
                        string.IsNullOrWhiteSpace(entry.Leader) || string.IsNullOrWhiteSpace(entry.Style)) ||
                    archive.Decks.Select(entry => entry.AiId).Distinct(StringComparer.Ordinal).Count() != archive.Decks.Length)
                    throw new InvalidDataException($"Invalid historical AI roster ({version}).");

                _entriesByVersion.Add(version, Array.AsReadOnly(archive.Decks));
            }

            Versions = Array.AsReadOnly(_entriesByVersion.Keys.Where(version => version != CurrentVersion)
                .OrderByDescending(version => version.Length).ThenByDescending(version => version, StringComparer.Ordinal)
                .Prepend(CurrentVersion).ToArray());
        }

        public bool TryGetEntries(string poolVersion, out IReadOnlyList<AisRosterEntry> entries)
        {
            if (poolVersion != null && _entriesByVersion.TryGetValue(poolVersion, out entries)) return true;
            entries = Array.Empty<AisRosterEntry>();
            return false;
        }

        public AisRosterEntry Find(string poolVersion, string aiId) =>
            TryGetEntries(poolVersion, out var entries) ? entries.FirstOrDefault(entry => entry.AiId == aiId) : null;
    }
}
